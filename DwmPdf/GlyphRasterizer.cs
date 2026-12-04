using System.Diagnostics;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.UI;
using Windows.Foundation;
using PigDocument = UglyToad.PdfPig.PdfDocument;

namespace DwmPdf;

// Preserved Slug-style GPU glyph rasterizer (currently unreferenced).
// Kept intact as a foundation for a future drop-in replacement behind the same API as PdfRasterizer.
internal sealed class GlyphRasterizer : IDisposable
{
    private readonly PigDocument _pig;
    private readonly Dictionary<int, GlyphPage> _pages = [];
    private readonly Queue<int> _pageOrder = [];
    private readonly Dictionary<GlyphOutline, PixelShaderEffect> _effects = [];
    private static readonly Lazy<byte[]> Shader = new(() =>
    {
        using var source = typeof(GlyphRasterizer).Assembly.GetManifestResourceStream("DwmPdf.Glyph.cso")
            ?? throw new InvalidOperationException("Missing glyph shader.");
        using var buffer = new MemoryStream();
        source.CopyTo(buffer);
        return buffer.ToArray();
    });

    private GlyphRasterizer(PigDocument pig) => _pig = pig;

    public static GlyphRasterizer? TryOpen(string path)
    {
        PigDocument? pig = null;
        try
        {
            pig = PigDocument.Open(path, new() { UseLenientParsing = false, SkipMissingFonts = false });
            pig.AddPageFactory<GlyphPage, GlyphPageFactory>();
            return new(pig);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Debug.WriteLine(ex);
            pig?.Dispose();
            return null;
        }
    }

    public GlyphPage GetGlyphPage(int number)
    {
        if (_pages.TryGetValue(number, out var page)) return page;
        if (_pages.Count >= 4)
        {
            int oldest = _pageOrder.Dequeue();
            foreach (var g in _pages[oldest].Glyphs)
                if (_effects.Remove(g.Outline, out var effect)) effect.Dispose();
            _pages.Remove(oldest);
        }
        try { page = _pig.GetPage<GlyphPage>(number + 1); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Debug.WriteLine(ex);
            page = GlyphPage.Fallback;
        }
        _pageOrder.Enqueue(number);
        return _pages[number] = page;
    }

    public CanvasBitmap DrawGlyphs(CanvasRenderTarget scratch, Tile tile, GlyphPage page, CancellationToken cancel)
    {
        using var ds = scratch.CreateDrawingSession();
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
        return scratch;
    }

    public void Dispose()
    {
        foreach (var effect in _effects.Values) effect.Dispose();
        _pig.Dispose();
    }
}
