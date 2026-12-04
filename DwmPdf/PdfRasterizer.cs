using System.Numerics;
using System.Runtime.InteropServices;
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
using Windows.Data.Pdf;
using Windows.Foundation;
using Windows.Storage;
using WinRT;

namespace DwmPdf;

internal sealed record RasterTile(RasterSurface Surface, string Backend);

// Only one tile is rendered at a time per document. All PDF access and Win2D
// tile draw sessions run on the worker.
internal sealed class PdfRasterizer : IDisposable
{
    private static readonly Guid IidDxgiDevice = new("54EC77FA-1377-44E6-8C32-88FD5F44C84C");
    private static readonly Guid IidD2D1DeviceContext = new("E8F7FE7A-191C-466D-AD95-975678BDA998");

    private readonly PdfDocument _pdf;
    private readonly IPdfRendererNative _pdfRenderer;
    private readonly CanvasDevice _device;
#if DXGI_SWAP_CHAIN
    public CanvasDevice Device => _device;
#else
    private readonly CompositionGraphicsDevice _graphics;
#endif
    private CanvasRenderTarget? _scratch;

    public DocumentLayout Layout { get; }

    private PdfRasterizer(PdfDocument pdf, IPdfRendererNative pdfRenderer, DocumentLayout layout, CanvasDevice device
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
        var pdfRenderer = CreatePdfRenderer(device);
        return new(pdf, pdfRenderer, layout, device
#if !DXGI_SWAP_CHAIN
            , graphics
#endif
            );
    }

    public RasterTile Render(Tile tile, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        CanvasBitmap? source = tile.Preview ? null : DrawSystemPdfScratch(tile);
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
            if (source is null)
            {
                ds.Clear(Colors.White);
                RenderSystemPdf(ds, tile, 1);
            }
            else
            {
                ds.Units = CanvasUnits.Pixels;
                ds.Clear(Colors.White);
                // The texel centre lies halfway between each pair in the 2x source.
                ds.DrawImage(source, new Rect(0, 0, tile.Width, tile.Height),
                    new Rect(0, 0, tile.Width * 2, tile.Height * 2), 1, CanvasImageInterpolation.Linear);
            }
            return new(surface, "Windows PDF");
        }
        catch { surface.Dispose(); throw; }
    }

    private CanvasRenderTarget EnsureScratch()
    {
        const int side = (DocumentLayout.TilePixels + 2) * 2;
        return _scratch ??= new(_device, side, side, 96);
    }

    private CanvasBitmap DrawSystemPdfScratch(Tile tile)
    {
        var scratch = EnsureScratch();
        using var ds = scratch.CreateDrawingSession();
        ds.Clear(Colors.White);
        RenderSystemPdf(ds, tile, 2);
        return scratch;
    }

    private Rect PageIntersection(Tile tile)
    {
        var size = Layout.Pages[tile.Key.Page];
        var r = tile.Area;
        r.Intersect(new Rect(0, 0, size.Width, size.Height));
        return r;
    }

    private void RenderSystemPdf(CanvasDrawingSession ds, Tile tile, int samples)
    {
        var clipped = PageIntersection(tile);
        if (clipped.Width <= 0 || clipped.Height <= 0) return;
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
            var renderParams = new PdfRenderParams(clipped, width, height);
            var wrapper = (ICanvasResourceWrapperNative)Marshal.GetTypedObjectForIUnknown(
                ((IWinRTObject)ds).NativeObject.ThisPtr, typeof(ICanvasResourceWrapperNative));
            try
            {
                nint d2dContext = wrapper.GetNativeResource(0, 0, in IidD2D1DeviceContext);
                try
                {
                    _pdfRenderer.RenderPageToDeviceContext(((IWinRTObject)page).NativeObject.ThisPtr, d2dContext, in renderParams);
                    GC.KeepAlive(page);
                }
                finally { Marshal.Release(d2dContext); }
            }
            finally { Marshal.FinalReleaseComObject(wrapper); }
        }
        finally { ds.Transform = Matrix3x2.Identity; }
    }

    private static IPdfRendererNative CreatePdfRenderer(CanvasDevice device)
    {
        var access = (IDirect3DDxgiInterfaceAccess)Marshal.GetTypedObjectForIUnknown(
            ((IWinRTObject)device).NativeObject.ThisPtr, typeof(IDirect3DDxgiInterfaceAccess));
        try
        {
            nint dxgiDevice = access.GetInterface(in IidDxgiDevice);
            try
            {
                PdfCreateRenderer(dxgiDevice, out var renderer);
                return renderer;
            }
            finally { Marshal.Release(dxgiDevice); }
        }
        finally { Marshal.FinalReleaseComObject(access); }
    }

    public void Dispose()
    {
        _scratch?.Dispose();
        if (Marshal.IsComObject(_pdfRenderer)) Marshal.FinalReleaseComObject(_pdfRenderer);
    }

    [DllImport("windows.data.pdf.dll", ExactSpelling = true, PreserveSig = false)]
    private static extern void PdfCreateRenderer(nint device, [MarshalAs(UnmanagedType.Interface)] out IPdfRendererNative renderer);

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct PdfRenderParams(Rect source, uint width, uint height)
    {
        public readonly float Left = (float)source.X;
        public readonly float Top = (float)source.Y;
        public readonly float Right = (float)source.Right;
        public readonly float Bottom = (float)source.Bottom;
        public readonly uint DestinationWidth = width;
        public readonly uint DestinationHeight = height;
        public readonly float BackgroundR = 1, BackgroundG = 1, BackgroundB = 1, BackgroundA = 1;
        public readonly byte IgnoreHighContrast = 1;
    }

    [ComImport, Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDirect3DDxgiInterfaceAccess
    {
        nint GetInterface(in Guid iid);
    }

    [ComImport, Guid("5F10688D-EA55-4D55-A3B0-4DDB55C0C20A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICanvasResourceWrapperNative
    {
        nint GetNativeResource(nint device, float dpi, in Guid iid);
    }

    [ComImport, Guid("7D9DCD91-D277-4947-8527-07A0DAEDA94A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPdfRendererNative
    {
        void RenderPageToSurface();
        void RenderPageToDeviceContext(nint pdfPage, nint d2dDeviceContext, in PdfRenderParams renderParams);
    }
}
