using System.Runtime.InteropServices;
using Microsoft.Graphics.Canvas;
using Windows.Foundation;
using Windows.Storage;
using WinRT;
using NativeDocument = Windows.Data.Pdf.PdfDocument;
using NativePage = Windows.Data.Pdf.PdfPage;

namespace DwmPdf.WindowsPdf;

internal sealed class PdfDocument(NativeDocument document) : IDisposable
{
    public static async Task<PdfDocument> LoadFromFileAsync(StorageFile file, CancellationToken cancel) =>
        new(await NativeDocument.LoadFromFileAsync(file).AsTask(cancel));

    public uint PageCount => document.PageCount;
    public PdfPage GetPage(uint index) => new(document.GetPage(index));
    public void Dispose() { }
}

internal sealed class PdfPage(NativePage page) : IDisposable
{
    internal NativePage Native => page;
    public Size Size => page.Size;
    public void Dispose() => page.Dispose();
}

internal sealed class PdfRenderer(CanvasDevice device) : IDisposable
{
    private static readonly Guid IidDxgiDevice = new("54EC77FA-1377-44E6-8C32-88FD5F44C84C");
    private static readonly Guid IidD2D1DeviceContext = new("E8F7FE7A-191C-466D-AD95-975678BDA998");

    private readonly IPdfRendererNative _pdfRenderer = CreatePdfRenderer(device);

    public string RenderPageToDeviceContext(PdfPage page, CanvasDrawingSession ds, Rect source,
        uint width, uint height, CancellationToken cancel, int samples = 1)
    {
        cancel.ThrowIfCancellationRequested();
        var renderParams = new PdfRenderParams(source, width, height);
        var wrapper = (ICanvasResourceWrapperNative)Marshal.GetTypedObjectForIUnknown(
            ((IWinRTObject)ds).NativeObject.ThisPtr, typeof(ICanvasResourceWrapperNative));
        try
        {
            nint d2dContext = wrapper.GetNativeResource(0, 0, in IidD2D1DeviceContext);
            try
            {
                _pdfRenderer.RenderPageToDeviceContext(((IWinRTObject)page.Native).NativeObject.ThisPtr, d2dContext, in renderParams);
                GC.KeepAlive(page.Native);
            }
            finally { Marshal.Release(d2dContext); }
        }
        finally { Marshal.FinalReleaseComObject(wrapper); }
        return "Windows PDF";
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
