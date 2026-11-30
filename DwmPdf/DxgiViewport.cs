#if DXGI_SWAP_CHAIN
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Graphics.Canvas;
using Microsoft.UI;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.UI;

namespace DwmPdf;

// The child HWND is output-only. WinUI continues to receive input over the viewport.
internal sealed class DxgiViewport(nint parent) : IDisposable
{
    private nint _window;
    private CanvasSwapChain? _swapChain;
    private (int X, int Y, int Width, int Height) _bounds;

    public void Draw(TileScene scene, Rect bounds, Color background)
    {
        int x = (int)Math.Round(bounds.X), y = (int)Math.Round(bounds.Y);
        int width = (int)Math.Round(bounds.Right) - x, height = (int)Math.Round(bounds.Bottom) - y;
        if (width <= 0 || height <= 0)
        {
            if (_window != 0) ShowWindow(_window, 0); // SW_HIDE
            return;
        }

        if (_swapChain != null && _swapChain.Device != scene.Device) Dispose();
        try
        {
            if (_window == 0)
            {
                const uint child = 0x40000000, disabled = 0x08000000;
                _window = CreateWindowEx(0, "STATIC", null, child | disabled, x, y, width, height, parent, 0, 0, 0);
                if (_window == 0) throw new Win32Exception();
                _bounds = (x, y, width, height);
            }
            if (_swapChain == null)
            {
                var id = Win32Interop.GetWindowIdFromWindow(_window);
                _swapChain = CanvasSwapChain.CreateForWindowId(scene.Device, id, width, height, 96,
                    DirectXPixelFormat.B8G8R8A8UIntNormalized, 2);
            }
            else if (_bounds.Width != width || _bounds.Height != height)
                _swapChain.ResizeBuffers(width, height);

            if (_bounds != (x, y, width, height))
            {
                const uint noActivate = 0x0010, noZOrder = 0x0004;
                if (!SetWindowPos(_window, 0, x, y, width, height, noActivate | noZOrder)) throw new Win32Exception();
                _bounds = (x, y, width, height);
            }

            if (!IsWindowVisible(_window)) ShowWindow(_window, 4); // SW_SHOWNOACTIVATE
            using (var drawing = _swapChain.CreateDrawingSession(background))
            {
                drawing.Units = CanvasUnits.Pixels;
                scene.Draw(drawing, new(bounds.X - x, bounds.Y - y));
            }
            _swapChain.Present(1);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        _swapChain?.Dispose();
        _swapChain = null;
        if (_window != 0)
        {
            DestroyWindow(_window);
            _window = 0;
        }
    }

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(uint exStyle, string className, string? name, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint window, int command);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint window);
}
#endif
