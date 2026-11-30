using System.Diagnostics;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
#if DXGI_SWAP_CHAIN
using RasterSurface = Microsoft.Graphics.Canvas.CanvasRenderTarget;
using Windows.Graphics.DirectX;
#else
using Microsoft.Graphics.Canvas.UI.Composition;
using Microsoft.Graphics.DirectX;
using Microsoft.UI.Composition;
using RasterSurface = Microsoft.UI.Composition.CompositionDrawingSurface;
#endif
using Microsoft.UI;
using Windows.Data.Pdf;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;
using PigDocument = UglyToad.PdfPig.PdfDocument;

namespace DwmPdf;

internal sealed record RasterTile(RasterSurface Surface, string Backend);

// Only one tile is rendered at a time per document. All PDF access and Win2D
// tile draw sessions run on the worker.
internal sealed class PdfRasterizer : IDisposable
{
    private readonly PdfDocument _pdf;
    private readonly PigDocument? _pig;
    private readonly CanvasDevice _device;
#if DXGI_SWAP_CHAIN
    public CanvasDevice Device => _device;
#else
    private readonly CompositionGraphicsDevice _graphics;
#endif
    private readonly Dictionary<int, GlyphPage> _pages = [];
    private readonly Queue<int> _pageOrder = [];
    private readonly Dictionary<GlyphOutline, PixelShaderEffect> _effects = [];
    private CanvasRenderTarget? _scratch;
    private static readonly Lazy<byte[]> Shader = new(() =>
    {
        using var source = typeof(PdfRasterizer).Assembly.GetManifestResourceStream("DwmPdf.Glyph.cso")
            ?? throw new InvalidOperationException("Missing glyph shader.");
        using var buffer = new MemoryStream();
        source.CopyTo(buffer);
        return buffer.ToArray();
    });

    public DocumentLayout Layout { get; }

    private PdfRasterizer(PdfDocument pdf, PigDocument? pig, DocumentLayout layout, CanvasDevice device
#if !DXGI_SWAP_CHAIN
        , CompositionGraphicsDevice graphics
#endif
        )
    {
        (_pdf, _pig, Layout, _device) = (pdf, pig, layout, device);
#if !DXGI_SWAP_CHAIN
        _graphics = graphics;
#endif
    }

    public static async Task<PdfRasterizer> OpenAsync(StorageFile file, CanvasDevice device, CancellationToken cancel
#if !DXGI_SWAP_CHAIN
        , CompositionGraphicsDevice graphics
#endif
        )
    {
        var pdf = await PdfDocument.LoadFromFileAsync(file).AsTask(cancel);
        if (pdf.PageCount == 0) throw new InvalidDataException("ページがありません。");
        var sizes = new Size[pdf.PageCount];
        for (uint i = 0; i < pdf.PageCount; i++)
        {
            cancel.ThrowIfCancellationRequested();
            using var page = pdf.GetPage(i);
            sizes[i] = page.Size;
        }
        var layout = new DocumentLayout(sizes);
        PigDocument? pig = null;
        try
        {
            pig = PigDocument.Open(file.Path, new() { UseLenientParsing = false, SkipMissingFonts = false });
            pig.AddPageFactory<GlyphPage, GlyphPageFactory>();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Debug.WriteLine(ex);
            pig?.Dispose();
            pig = null;
        }
        return new(pdf, pig, layout, device
#if !DXGI_SWAP_CHAIN
            , graphics
#endif
            );
    }

    public async Task<RasterTile> RenderAsync(Tile tile, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        CanvasBitmap bitmap;
        bool owned = false;
        var page = tile.Preview ? GlyphPage.Fallback : GetGlyphPage(tile.Key.Page);
        bool glyphs = page.Glyphs.Count != 0;
        if (glyphs)
            bitmap = DrawGlyphs(tile, page, cancel);
        else
        {
            bitmap = await RenderSystemPdf(tile, cancel);
            owned = true;
        }
        try
        {
            cancel.ThrowIfCancellationRequested();
#if DXGI_SWAP_CHAIN
            RasterSurface surface = new(_device, tile.Width, tile.Height, 96,
                DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Premultiplied);
#else
            var surface = _graphics.CreateDrawingSurface(new(tile.Width, tile.Height),
                DirectXPixelFormat.B8G8R8A8UIntNormalized, DirectXAlphaMode.Premultiplied);
#endif
            try
            {
#if DXGI_SWAP_CHAIN
                using var ds = surface.CreateDrawingSession();
#else
                using var ds = CanvasComposition.CreateDrawingSession(surface);
#endif
                ds.Units = CanvasUnits.Pixels;
                ds.Clear(Colors.White);
                Rect dest = new(0, 0, tile.Width, tile.Height);
                Rect source;
                if (glyphs) source = new(0, 0, tile.Width * 2, tile.Height * 2);
                else
                {
                    var clipped = PageIntersection(tile);
                    dest = new((clipped.X - tile.Area.X) * tile.Width / tile.Area.Width,
                        (clipped.Y - tile.Area.Y) * tile.Height / tile.Area.Height,
                        clipped.Width * tile.Width / tile.Area.Width, clipped.Height * tile.Height / tile.Area.Height);
                    source = new(0, 0, bitmap.SizeInPixels.Width, bitmap.SizeInPixels.Height);
                }
                // The texel centre lies halfway between each pair in the 2x source.
                ds.DrawImage(bitmap, dest, source, 1, CanvasImageInterpolation.Linear);
                return new(surface, glyphs ? "GPU 輪郭" : "Windows PDF");
            }
            catch { surface.Dispose(); throw; }
        }
        finally { if (owned) bitmap.Dispose(); }
    }

    private GlyphPage GetGlyphPage(int number)
    {
        if (_pages.TryGetValue(number, out var page)) return page;
        if (_pages.Count >= 4)
        {
            int oldest = _pageOrder.Dequeue();
            foreach (var g in _pages[oldest].Glyphs)
                if (_effects.Remove(g.Outline, out var effect)) effect.Dispose();
            _pages.Remove(oldest);
        }
        try { page = _pig?.GetPage<GlyphPage>(number + 1) ?? GlyphPage.Fallback; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Debug.WriteLine(ex);
            page = GlyphPage.Fallback;
        }
        _pageOrder.Enqueue(number);
        return _pages[number] = page;
    }

    private CanvasBitmap DrawGlyphs(Tile tile, GlyphPage page, CancellationToken cancel)
    {
        const int side = (DocumentLayout.TilePixels + 2) * 2;
        _scratch ??= new(_device, side, side, 96);
        using var ds = _scratch.CreateDrawingSession();
        ds.Units = CanvasUnits.Pixels;
        ds.Clear(Colors.White);
        var density = new Vector2((float)(tile.Width * 2 / tile.Area.Width), (float)(tile.Height * 2 / tile.Area.Height));
        var corner = new Vector2((float)tile.Area.X, (float)tile.Area.Y);
        foreach (var glyph in page.Glyphs)
        {
            cancel.ThrowIfCancellationRequested();
            var o = glyph.Outline;
            var origin = (glyph.Origin - corner) * density;
            var scale = glyph.Scale * density;
            var a = origin + o.Min * scale;
            var b = origin + o.Max * scale;
            float l = Math.Max(0, MathF.Floor(a.X)), t = Math.Max(0, MathF.Floor(b.Y));
            float r = Math.Min(tile.Width * 2, MathF.Ceiling(b.X)), bottom = Math.Min(tile.Height * 2, MathF.Ceiling(a.Y));
            if (l >= r || t >= bottom) continue;
            if (!_effects.TryGetValue(o, out var e))
            {
                _effects[o] = e = new(Shader.Value);
                e.Properties["startControl"] = o.StartControl;
                e.Properties["endDirection"] = o.EndDirection;
                e.Properties["bandEnds"] = o.BandEnds;
                e.Properties["bandMap"] = new Vector2(o.Min.Y, 4 / (o.Max.Y - o.Min.Y));
            }
            e.Properties["origin"] = origin;
            e.Properties["inverseScale"] = Vector2.One / scale;
            e.Properties["ink"] = glyph.Ink;
            ds.DrawImage(e, new Vector2(l, t), new Rect(l, t, r - l, bottom - t));
        }
        return _scratch;
    }

    private Rect PageIntersection(Tile tile)
    {
        var size = Layout.Pages[tile.Key.Page];
        var r = tile.Area;
        r.Intersect(new Rect(0, 0, size.Width, size.Height));
        return r;
    }

    private async Task<CanvasBitmap> RenderSystemPdf(Tile tile, CancellationToken cancel)
    {
        using var page = _pdf.GetPage((uint)tile.Key.Page);
        using var stream = new InMemoryRandomAccessStream();
        var source = PageIntersection(tile);
        int samples = tile.Preview ? 1 : 2;
        var options = new PdfPageRenderOptions {
            SourceRect = source,
            DestinationWidth = (uint)Math.Max(1, Math.Round(tile.Width * samples * source.Width / tile.Area.Width)),
            DestinationHeight = (uint)Math.Max(1, Math.Round(tile.Height * samples * source.Height / tile.Area.Height)),
            BitmapEncoderId = BitmapEncoder.BmpEncoderId, BackgroundColor = Colors.White, IsIgnoringHighContrast = true
        };
        await page.RenderToStreamAsync(stream, options).AsTask(cancel);
        stream.Seek(0);
        return await CanvasBitmap.LoadAsync(_device, stream, 96).AsTask(cancel);
    }

    public void Dispose()
    {
        foreach (var effect in _effects.Values) effect.Dispose();
        _scratch?.Dispose();
        _pig?.Dispose();
    }
}
