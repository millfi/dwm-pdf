#if DXGI_SWAP_CHAIN
using Microsoft.Graphics.Canvas;
using Microsoft.UI;
using Windows.Foundation;
using Windows.Storage;

namespace DwmPdf;

internal sealed partial class TileScene
{
    private sealed record Published(Tile Tile, LinkedListNode<(Tile Tile, CanvasRenderTarget Surface)> Node)
    {
        public CanvasRenderTarget Surface => Node.Value.Surface;
    }

    private readonly Dictionary<int, LinkedList<(Tile Tile, CanvasRenderTarget Surface)>> _pages = [];

    public CanvasDevice Device => _raster.Device;
    public event Action? FrameChanged;

    private TileScene(PdfRasterizer raster) => _raster = raster;

    public static async Task<TileScene> OpenAsync(StorageFile file, CancellationToken cancel)
    {
        var device = CanvasDevice.GetSharedDevice();
        return new(await Task.Run(() => PdfRasterizer.OpenAsync(file, device, cancel), cancel));
    }

    private void AddPage(int index) => _pages.Add(index, new());
    private void RemovePage(int index) => _pages.Remove(index);

    private Published PlaceTile(Tile tile, RasterTile result)
    {
        var tiles = _pages[tile.Key.Page];
        var entry = (tile, result.Surface);
        var node = tile.Preview ? tiles.AddFirst(entry) : tiles.AddLast(entry);
        FrameChanged?.Invoke();
        return new(tile, node);
    }

    private void PromoteTile(Published entry)
    {
        var tiles = _pages[entry.Tile.Key.Page];
        tiles.Remove(entry.Node);
        tiles.AddLast(entry.Node);
        FrameChanged?.Invoke();
    }

    private void UnplaceTile(Published entry)
    {
        _pages[entry.Tile.Key.Page].Remove(entry.Node);
        FrameChanged?.Invoke();
    }

    public void Draw(CanvasDrawingSession drawing, Point origin)
    {
        double scale = _physicalDensity;
        foreach (var (index, tiles) in _pages)
        {
            Rect page = Layout.Pages[index];
            if (!DocumentLayout.Intersects(_lastView, page)) continue;
            double x = (page.X - _lastView.X) * scale + origin.X;
            double y = (page.Y - _lastView.Y) * scale + origin.Y;
            Rect paper = new(x, y, page.Width * scale, page.Height * scale);
            drawing.FillRectangle(paper, Colors.White);
            using var clip = drawing.CreateLayer(1, paper);
            foreach (var (tile, surface) in tiles)
            {
                Rect area = tile.Area;
                Rect document = new(page.X + area.X, page.Y + area.Y, area.Width, area.Height);
                if (!DocumentLayout.Intersects(_lastView, document)) continue;
                Rect dest = new(x + area.X * scale, y + area.Y * scale, area.Width * scale, area.Height * scale);
                drawing.DrawImage(surface, dest, new Rect(0, 0, tile.Width, tile.Height), 1, CanvasImageInterpolation.Linear);
            }
        }
    }
}
#endif
