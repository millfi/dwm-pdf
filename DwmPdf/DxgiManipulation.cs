#if DXGI_SWAP_CHAIN
using System.Runtime.InteropServices;
using Windows.Foundation;
using NativeRect = DwmPdf.DxgiWindow.NativeRect;

namespace DwmPdf;

// Direct Manipulation supplies physical-pixel pan, pinch and inertia to the Win32 host.
internal sealed class DxgiManipulation : IDisposable
{
    private readonly nint _window;
    private readonly IManager _manager;
    private readonly IUpdateManager _updates;
    private readonly IViewport _viewport;
    private readonly IContent _content;
    private readonly IPrimaryContent _primary;
    private readonly float[] _transform = new float[6];
    private int _width, _height;
    private double _documentWidth, _documentHeight, _density;

    public DxgiManipulation(nint window)
    {
        _window = window;
        var managerType = Type.GetTypeFromCLSID(new("54E211B6-3650-4F75-8334-FA359598E1C5"))!;
        _manager = (IManager)Activator.CreateInstance(managerType)!;
        _updates = (IUpdateManager)_manager.GetUpdateManager(typeof(IUpdateManager).GUID);
        _viewport = (IViewport)_manager.CreateViewport(0, window, typeof(IViewport).GUID);
        try
        {
            const int panAndZoom = 0x1 | 0x2 | 0x4 | 0x10 | 0x20; // Interaction, X/Y translation, scaling, translation inertia
            _viewport.ActivateConfiguration(panAndZoom);
            const int manualUpdate = 0x2, disablePixelSnapping = 0x10;
            _viewport.SetViewportOptions(manualUpdate | disablePixelSnapping);
            _content = (IContent)_viewport.GetPrimaryContent(typeof(IContent).GUID);
            _primary = (IPrimaryContent)_content;
            _primary.SetHorizontalAlignment(2); // Center
            _primary.SetVerticalAlignment(1); // Top
            _viewport.SetViewportRect(new(0, 0, 1, 1));
            _content.SetContentRect(new(0, 0, 1, 1));
            _manager.Activate(window);
            _viewport.Enable();
            _updates.Update(0);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Resize(int width, int height, DocumentLayout layout, double density, bool reset)
    {
        var (view, scale, _) = Read();
        _viewport.Stop();
        if (_width != width || _height != height)
        {
            _viewport.SetViewportRect(new(0, 0, width, height));
            (_width, _height) = (width, height);
        }
        if (_documentWidth != layout.Width || _documentHeight != layout.Height)
        {
            _content.SetContentRect(new(0, 0, (int)Math.Ceiling(layout.Width), (int)Math.Ceiling(layout.Height)));
            (_documentWidth, _documentHeight) = (layout.Width, layout.Height);
        }
        double zoom = reset || _density == 0 ? 1 : scale / _density;
        if (_density != density)
        {
            _primary.SetZoomBoundaries((float)(0.25 * density), (float)(8 * density));
            _density = density;
        }
        Move(reset ? 0 : view.X, reset ? 0 : view.Y, zoom * density);
    }

    public bool SetContact(uint pointer) => _viewport.SetContact(pointer) >= 0;

    public (Rect View, double Scale, bool Settled) Read()
    {
        _updates.Update(0);
        _content.GetOutputTransform(_transform, (uint)_transform.Length);
        double scale = _transform[0];
        double inset = (_width - _documentWidth * scale) / 2;
        double x = inset > 0 ? inset : _transform[4];
        return (new(-x / scale, -_transform[5] / scale, _width / scale, _height / scale),
            scale, _viewport.GetStatus() is not (3 or 4)); // Running or inertia
    }

    public void Pan(double dx, double dy)
    {
        var (view, scale, _) = Read();
        Move(view.X + dx / scale, view.Y + dy / scale, scale);
    }

    public void Zoom(double multiplier, Point anchor, bool reset = false)
    {
        var (view, scale, _) = Read();
        double next = reset ? _density : Math.Clamp(scale * multiplier, 0.25 * _density, 8 * _density);
        Move(view.X + anchor.X / scale - anchor.X / next, view.Y + anchor.Y / scale - anchor.Y / next, next);
    }

    private void Move(double x, double y, double scale)
    {
        double width = _width / scale, height = _height / scale;
        x = Math.Clamp(x, 0, Math.Max(0, _documentWidth - width));
        y = Math.Clamp(y, 0, Math.Max(0, _documentHeight - height));
        _viewport.Stop();
        _viewport.ZoomToRect((float)x, (float)y, (float)(x + width), (float)(y + height), false);
    }

    public void Dispose()
    {
        _viewport.Abandon();
        _manager.Deactivate(_window);
    }

    // The method order follows directmanipulation.h. Unused slots have no managed callers.
    [ComImport, Guid("FBF5D3B4-70C7-4163-9322-5A6F660D6FBC"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IManager
    {
        void Activate(nint window);
        [PreserveSig] int Deactivate(nint window);
        void RegisterHitTestTarget();
        void ProcessInput();
        [return: MarshalAs(UnmanagedType.IUnknown)]
        object GetUpdateManager(in Guid iid);
        [return: MarshalAs(UnmanagedType.IUnknown)]
        object CreateViewport(nint frameInfo, nint window, in Guid iid);
    }

    [ComImport, Guid("B0AE62FD-BE34-46E7-9CAA-D361FACBB9CC"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUpdateManager
    {
        void RegisterWaitHandleCallback();
        void UnregisterWaitHandleCallback();
        void Update(nint frameInfo);
    }

    [ComImport, Guid("28B85A3D-60A0-48BD-9BA1-5CE8D9EA3A6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IViewport
    {
        void Enable();
        void Disable();
        [PreserveSig] int SetContact(uint pointer);
        void ReleaseContact();
        void ReleaseAllContacts();
        int GetStatus();
        void GetTag();
        void SetTag();
        void GetViewportRect();
        void SetViewportRect(in NativeRect rect);
        void ZoomToRect(float left, float top, float right, float bottom, [MarshalAs(UnmanagedType.Bool)] bool animate);
        void SetViewportTransform();
        void SyncDisplayTransform();
        [return: MarshalAs(UnmanagedType.IUnknown)]
        object GetPrimaryContent(in Guid iid);
        void AddContent();
        void RemoveContent();
        void SetViewportOptions(int options);
        void AddConfiguration();
        void RemoveConfiguration();
        void ActivateConfiguration(int configuration);
        void SetManualGesture();
        void SetChaining();
        void AddEventHandler();
        void RemoveEventHandler();
        void SetInputMode();
        void SetUpdateMode();
        void Stop();
        [PreserveSig] int Abandon();
    }

    [ComImport, Guid("B89962CB-3D89-442B-BB58-5098FA0F9F16"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContent
    {
        void GetContentRect();
        void SetContentRect(in NativeRect rect);
        void GetViewport();
        void GetTag();
        void SetTag();
        void GetOutputTransform([Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] float[] transform, uint count);
    }

    [ComImport, Guid("C12851E4-1698-4625-B9B1-7CA3EC18630B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPrimaryContent
    {
        void SetSnapInterval();
        void SetSnapPoints();
        void SetSnapType();
        void SetSnapCoordinate();
        void SetZoomBoundaries(float minimum, float maximum);
        void SetHorizontalAlignment(int alignment);
        void SetVerticalAlignment(int alignment);
    }
}
#endif
