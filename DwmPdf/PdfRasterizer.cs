using System.Numerics;
using Microsoft.Graphics.Canvas;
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
using DwmPdf.SlugPdf;
using Windows.Foundation;
using Windows.Storage;

namespace DwmPdf;

internal sealed record RasterTile(RasterSurface Surface, string Backend);

// Only one tile is rendered at a time per document. All PDF access and Win2D
// tile draw sessions run on the worker.
internal sealed class PdfRasterizer : IDisposable
{
    private readonly PdfDocument _pdf;
    private readonly PdfRenderer _pdfRenderer;
    private readonly CanvasDevice _device;
#if DXGI_SWAP_CHAIN
    public CanvasDevice Device => _device;
#else
    private readonly CompositionGraphicsDevice _graphics;
#endif
    private CanvasRenderTarget? _scratch;

    public DocumentLayout Layout { get; }

    private PdfRasterizer(PdfDocument pdf, PdfRenderer pdfRenderer, DocumentLayout layout, CanvasDevice device
#if !DXGI_SWAP_CHAIN
        , CompositionGraphicsDevice graphics
#endif
        )
    {
        (_pdf, _pdfRenderer, Layout, _device) = (pdf, pdfRenderer, layout, device);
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
        var pdf = await PdfDocument.LoadFromFileAsync(file, cancel);
        try
        {
            if (pdf.PageCount == 0) throw new InvalidDataException("ページがありません。");
            var sizes = new Size[pdf.PageCount];
            for (uint i = 0; i < pdf.PageCount; i++)
            {
                cancel.ThrowIfCancellationRequested();
                using var page = pdf.GetPage(i);
                sizes[i] = page.Size;
            }
            var layout = new DocumentLayout(sizes);
            var pdfRenderer = new PdfRenderer(device);
            return new(pdf, pdfRenderer, layout, device
#if !DXGI_SWAP_CHAIN
                , graphics
#endif
                );
        }
        catch { pdf.Dispose(); throw; }
    }

    public RasterTile Render(Tile tile, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        int samples = tile.Preview ? 1 : 2;
        var source = EnsureScratch();
        string backend;
        // The shader samples in scene coordinates. Render on a zero-origin target
        // for previews as well, independent of the Composition surface atlas.
        using (var scratchSession = source.CreateDrawingSession())
        {
            scratchSession.Units = CanvasUnits.Pixels;
            scratchSession.Clear(Colors.White);
            backend = RenderPage(scratchSession, tile, samples, cancel);
        }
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
            ds.DrawImage(source, new Rect(0, 0, tile.Width, tile.Height),
                new Rect(0, 0, tile.Width * samples, tile.Height * samples), 1, CanvasImageInterpolation.Linear);
            return new(surface, backend);
        }
        catch { surface.Dispose(); throw; }
    }

    private CanvasRenderTarget EnsureScratch()
    {
        const int side = (DocumentLayout.TilePixels + 2) * 2;
        return _scratch ??= new(_device, side, side, 96);
    }

    private Rect PageIntersection(Tile tile)
    {
        var size = Layout.Pages[tile.Key.Page];
        var r = tile.Area;
        r.Intersect(new Rect(0, 0, size.Width, size.Height));
        return r;
    }

    private string RenderPage(CanvasDrawingSession ds, Tile tile, int samples, CancellationToken cancel)
    {
        var clipped = PageIntersection(tile);
        if (clipped.Width <= 0 || clipped.Height <= 0) return "";
        double scaleX = tile.Width * samples / tile.Area.Width;
        double scaleY = tile.Height * samples / tile.Area.Height;
        double destX = (clipped.X - tile.Area.X) * scaleX;
        double destY = (clipped.Y - tile.Area.Y) * scaleY;
        double destW = clipped.Width * scaleX;
        double destH = clipped.Height * scaleY;
        uint width = (uint)Math.Max(1, Math.Round(destW));
        uint height = (uint)Math.Max(1, Math.Round(destH));
        ds.Transform = new Matrix3x2(
            (float)(destW / width), 0,
            0, (float)(destH / height),
            (float)destX, (float)destY);
        try
        {
            using var page = _pdf.GetPage((uint)tile.Key.Page);
            return _pdfRenderer.RenderPageToDeviceContext(page, ds, clipped, width, height, cancel, samples);
        }
        finally { ds.Transform = Matrix3x2.Identity; }
    }

    public void Dispose()
    {
        _scratch?.Dispose();
        _pdfRenderer.Dispose();
        _pdf.Dispose();
    }
}
