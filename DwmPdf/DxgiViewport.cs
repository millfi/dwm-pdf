#if DXGI_SWAP_CHAIN
using Microsoft.Graphics.Canvas;
using Microsoft.UI;
using Windows.Graphics.DirectX;

namespace DwmPdf;

internal sealed class DxgiViewport(WindowId window) : IDisposable
{
    private CanvasSwapChain? _swapChain;
    private (int Width, int Height) _size;

    public void Draw(TileScene? scene, int width, int height)
    {
        var device = scene?.Device ?? CanvasDevice.GetSharedDevice();
        if (_swapChain != null && _swapChain.Device != device) Dispose();
        try
        {
            if (_swapChain == null)
            {
                _swapChain = CanvasSwapChain.CreateForWindowId(device, window, width, height, 96,
                    DirectXPixelFormat.B8G8R8A8UIntNormalized, 2);
            }
            else if (_size != (width, height))
                _swapChain.ResizeBuffers(width, height);

            _size = (width, height);
            using (var drawing = _swapChain.CreateDrawingSession(Windows.UI.Color.FromArgb(255, 32, 32, 32)))
            {
                drawing.Units = CanvasUnits.Pixels;
                scene?.Draw(drawing);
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
    }
}
#endif
