using System.Diagnostics;
#if !DXGI_SWAP_CHAIN
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI.Composition;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Windows.Storage;
#endif
using Windows.Foundation;

namespace DwmPdf;

// The UI owns the published tiles. Replacing the plan never waits for the current GPU job.
internal sealed partial class TileScene
{
    private const long Budget = 96L * 1024 * 1024;
#if !DXGI_SWAP_CHAIN
    private sealed record Published(Tile Tile, SpriteVisual Visual, CompositionSurfaceBrush Brush,
        CompositionDrawingSurface Surface);
    private readonly Compositor _compositor;
    private readonly CompositionGraphicsDevice _graphics;
    private readonly CompositionColorBrush _paper;
    private readonly Dictionary<int, SpriteVisual> _pages = [];
    public ContainerVisual Root { get; }
#endif
    private readonly PdfRasterizer _raster;
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<int, string> _backend = [];
    private readonly Dictionary<TileKey, Published> _cache = [];
    private readonly Dictionary<TileKey, long> _requestedAt = [];
    private readonly HashSet<TileKey> _failed = [];
    private readonly Queue<double> _latencies = [];
    private List<Tile> _plan = [];
    private Task _pump = Task.CompletedTask;
    private Rect _lastView;
    private double _physicalDensity;
    private Point _viewportPixels;
    private bool _refineWhenReady;
    private long _lastTime, _bytes;
    private int _visiblePage;

    public DocumentLayout Layout => _raster.Layout;
    public bool Delay { get; set; }
    public double LatencyMs { get; private set; } = 100;
    public string PageStatus => $"{_visiblePage + 1} / {Layout.Pages.Length}　{_backend.GetValueOrDefault(_visiblePage, "プレビュー")}";
    public event Action? PublishedTile;
    public event Action<string>? RenderError;

#if !DXGI_SWAP_CHAIN
    private TileScene(Compositor compositor, CompositionGraphicsDevice graphics, PdfRasterizer raster)
    {
        (_compositor, _graphics, _raster) = (compositor, graphics, raster);
        Root = compositor.CreateContainerVisual();
        _paper = compositor.CreateColorBrush(Colors.White);
    }

    public static async Task<TileScene> OpenAsync(Compositor compositor, StorageFile file, CancellationToken cancel)
    {
        var device = CanvasDevice.GetSharedDevice();
        var graphics = CanvasComposition.CreateCompositionGraphicsDevice(compositor, device);
        try
        {
            var raster = await Task.Run(() => PdfRasterizer.OpenAsync(file, device, cancel, graphics), cancel);
            return new(compositor, graphics, raster);
        }
        catch { graphics.Dispose(); throw; }
    }
#endif

    public void Update(Rect view, double physicalDensity, bool settled, Point viewportPixels)
    {
        if (_stop.IsCancellationRequested || view.Width <= 0 || view.Height <= 0) return;
        long now = Stopwatch.GetTimestamp();
        Rect ahead = view;
        double elapsed = Stopwatch.GetElapsedTime(_lastTime, now).TotalMilliseconds;
        if (!settled && _lastTime != 0 && elapsed is > 0 and < 240)
        {
            double factor = Math.Clamp(LatencyMs, 30, 250) / elapsed;
            double dx = Math.Clamp((view.Left - _lastView.Left) * factor, -view.Width, view.Width);
            double dy = Math.Clamp((view.Top - _lastView.Top) * factor, -view.Height, view.Height);
            double dr = Math.Clamp((view.Right - _lastView.Right) * factor, -view.Width, view.Width);
            double db = Math.Clamp((view.Bottom - _lastView.Bottom) * factor, -view.Height, view.Height);
            ahead = new(view.X + dx, view.Y + dy, Math.Max(1, view.Width + dr - dx), Math.Max(1, view.Height + db - dy));
        }
        (_lastView, _lastTime) = (view, now);
        (_physicalDensity, _viewportPixels, _refineWhenReady) = (physicalDensity, viewportPixels, !settled);
        double density = settled ? physicalDensity : Math.Pow(2, Math.Ceiling(2 * Math.Log2(physicalDensity)) / 2);
        var candidates = Layout.Plan(view, ahead, density, settled, viewportPixels);
        long plannedBytes = 0;
        _plan = [];
        foreach (var tile in candidates)
        {
            if (plannedBytes + tile.Bytes > Budget) continue;
            plannedBytes += tile.Bytes;
            _plan.Add(tile);
        }
        var wanted = _plan.Select(t => t.Key).ToHashSet();
        _failed.IntersectWith(wanted);
        foreach (var key in _requestedAt.Keys.Where(k => !wanted.Contains(k)).ToArray()) _requestedAt.Remove(key);
        foreach (var t in _plan)
            if (!_cache.ContainsKey(t.Key)) _requestedAt.TryAdd(t.Key, now);

        var pages = _plan.Where(t => t.Preview).Select(t => t.Key.Page).ToHashSet();
        foreach (var i in _pages.Keys.Where(i => !pages.Contains(i)).ToArray())
        {
            foreach (var k in _cache.Keys.Where(k => k.Page == i).ToArray()) RemoveTile(k);
            RemovePage(i);
            _backend.Remove(i);
        }
        foreach (int i in pages)
        {
            if (_pages.ContainsKey(i)) continue;
            AddPage(i);
        }
        if (pages.Count != 0)
        {
            double middle = view.Y + view.Height / 2;
            _visiblePage = pages.MinBy(i => Math.Abs(middle - Math.Clamp(middle, Layout.Pages[i].Top, Layout.Pages[i].Bottom)));
        }
        if (_pump.IsCompleted) _pump = PumpAsync();
    }

    private async Task PumpAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            var tile = _plan.FirstOrDefault(t => !_cache.ContainsKey(t.Key) && !_failed.Contains(t.Key));
            if (tile is null)
            {
                if (_refineWhenReady && _failed.Count == 0)
                {
                    _refineWhenReady = false;
                    if (RefineVisibleTiles()) continue;
                }
                // No obsolete-resolution surface may obscure a reused tile after zooming back.
                var current = _plan.Select(t => t.Key).ToHashSet();
                if (_failed.Count == 0)
                    foreach (var key in _cache.Keys.Where(k => !current.Contains(k)).ToArray()) RemoveTile(key);
                return;
            }
            try
            {
                if (Delay) await Task.Delay(200, _stop.Token);
                if (!_requestedAt.ContainsKey(tile.Key)) continue;
                var result = await Task.Run(() => _raster.RenderAsync(tile, _stop.Token), _stop.Token);
                if (_stop.IsCancellationRequested || !_requestedAt.Remove(tile.Key, out var requested))
                {
                    result.Surface.Dispose();
                    continue;
                }
                Publish(tile, result);
                if (!tile.Preview)
                {
                    _backend[tile.Key.Page] = result.Backend;
                    _latencies.Enqueue(Stopwatch.GetElapsedTime(requested).TotalMilliseconds);
                    if (_latencies.Count > 48) _latencies.Dequeue();
                    LatencyMs = _latencies.Order().ElementAt((int)Math.Ceiling(_latencies.Count * .95) - 1);
                }
                PublishedTile?.Invoke();
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                if (_stop.IsCancellationRequested) return;
                _failed.Add(tile.Key);
                RenderError?.Invoke($"ページ {tile.Key.Page + 1} の描画に失敗しました。{ex.Message} (0x{ex.HResult:X8})");
            }
        }
    }

    // If rendering catches up during a gesture, spend the spare time sampling the
    // latest notified pose exactly. The next input invalidates only unfinished work.
    private bool RefineVisibleTiles()
    {
        var wanted = _plan.Select(t => t.Key).ToHashSet();
        long bytes = _plan.Sum(t => t.Bytes);
        var exact = Layout.Plan(_lastView, _lastView, _physicalDensity, true, _viewportPixels);
        bool queued = false;
        foreach (var tile in exact.Where(t => t.Priority == 1))
        {
            if (!wanted.Add(tile.Key) || bytes + tile.Bytes > Budget) continue;
            bytes += tile.Bytes;
            _plan.Add(tile);
            if (_cache.TryGetValue(tile.Key, out var cached))
            {
                PromoteTile(cached);
            }
            else
            {
                _requestedAt[tile.Key] = Stopwatch.GetTimestamp();
                queued = true;
            }
        }
        return queued;
    }

    private void Publish(Tile tile, RasterTile result)
    {
        _cache.Add(tile.Key, PlaceTile(tile, result));
        _bytes += tile.Bytes;
        if (_bytes <= Budget) return;
        var wanted = _plan.Select(t => t.Key).ToHashSet();
        foreach (var key in _cache.Keys.Where(k => !wanted.Contains(k)).ToArray())
        {
            RemoveTile(key);
            if (_bytes <= Budget) break;
        }
    }

    private void RemoveTile(TileKey key)
    {
        if (!_cache.Remove(key, out var entry)) return;
        UnplaceTile(entry);
        entry.Surface.Dispose();
        _bytes -= entry.Tile.Bytes;
    }

    public async Task CloseAsync()
    {
        _stop.Cancel();
        await _pump;
        foreach (var key in _cache.Keys.ToArray()) RemoveTile(key);
        foreach (var page in _pages.Keys.ToArray()) RemovePage(page);
        _raster.Dispose();
#if !DXGI_SWAP_CHAIN
        Root.Dispose();
        _paper.Dispose();
        _graphics.Dispose();
#endif
        _stop.Dispose();
    }

#if !DXGI_SWAP_CHAIN
    private void AddPage(int index)
    {
        var page = Layout.Pages[index];
        var visual = _compositor.CreateSpriteVisual();
        visual.Size = new((float)page.Width, (float)page.Height);
        visual.Offset = new((float)page.X, (float)page.Y, 0);
        visual.Brush = _paper;
        visual.Clip = _compositor.CreateInsetClip();
        Root.Children.InsertAtTop(visual);
        _pages.Add(index, visual);
    }

    private void RemovePage(int index)
    {
        if (!_pages.Remove(index, out var visual)) return;
        Root.Children.Remove(visual);
        visual.Clip?.Dispose();
        visual.Dispose();
    }

    private Published PlaceTile(Tile tile, RasterTile result)
    {
        var children = _pages[tile.Key.Page].Children;
        var brush = _compositor.CreateSurfaceBrush(result.Surface);
        brush.Stretch = CompositionStretch.Fill;
        var visual = _compositor.CreateSpriteVisual();
        visual.Brush = brush;
        visual.Size = new((float)tile.Area.Width, (float)tile.Area.Height);
        visual.Offset = new((float)tile.Area.X, (float)tile.Area.Y, 0);
        if (tile.Preview) children.InsertAtBottom(visual);
        else children.InsertAtTop(visual);
        return new(tile, visual, brush, result.Surface);
    }

    private void PromoteTile(Published entry)
    {
        var children = _pages[entry.Tile.Key.Page].Children;
        children.Remove(entry.Visual);
        children.InsertAtTop(entry.Visual);
    }

    private void UnplaceTile(Published entry)
    {
        _pages[entry.Tile.Key.Page].Children.Remove(entry.Visual);
        entry.Visual.Dispose();
        entry.Brush.Dispose();
    }
#endif
}
