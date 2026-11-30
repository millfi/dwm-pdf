using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
#if DXGI_SWAP_CHAIN
using Microsoft.UI;
using Microsoft.UI.Xaml.Media;
#else
using Microsoft.UI.Xaml.Hosting;
#endif
using Windows.Foundation;
using Windows.Storage;
using Microsoft.Windows.Storage.Pickers;

namespace DwmPdf;

public sealed partial class MainPage : Page
{
    internal Window Owner { get; set; } = null!;
    private TileScene? _scene;
    private StorageFile? _file;
    private CancellationTokenSource? _opening;
    private bool _closed, _scheduled, _picking;
#if DXGI_SWAP_CHAIN
    private DxgiViewport? _dxgiViewport;
    private Rect _viewportBounds;
    private bool _frameScheduled;
#else
    private Microsoft.UI.Composition.Compositor? _compositor;
#endif

    public MainPage()
    {
        InitializeComponent();
        Loaded += Start;
        Scroller.ViewChanged += (_, _) => Schedule();
        Scroller.StateChanged += (_, _) => Schedule();
        Scroller.SizeChanged += (_, _) => Schedule();
#if DXGI_SWAP_CHAIN
        // The HWND covers the viewport, including where ScrollView overlays its bars.
        Scroller.HorizontalScrollBarVisibility = ScrollingScrollBarVisibility.Hidden;
        Scroller.VerticalScrollBarVisibility = ScrollingScrollBarVisibility.Hidden;
        Scroller.LayoutUpdated += (_, _) =>
        {
            if (_scene != null && XamlRoot != null && ViewportBounds(XamlRoot.RasterizationScale) != _viewportBounds)
                Schedule();
        };
        ActualThemeChanged += (_, _) => ScheduleFrame();
#endif
    }

    private async void Start(object sender, RoutedEventArgs args)
    {
        Loaded -= Start;
#if DXGI_SWAP_CHAIN
        _dxgiViewport = new(Win32Interop.GetWindowFromWindowId(Owner.AppWindow.Id));
#else
        _compositor = ElementCompositionPreview.GetElementVisual(this).Compositor;
        Microsoft.UI.Xaml.Media.CompositionTarget.SurfaceContentsLost += RecoverSurfaces;
#endif
        XamlRoot.Changed += RootChanged;
        try
        {
            var sample = await StorageFile.GetFileFromApplicationUriAsync(new Uri("ms-appx:///Assets/gesture-lab.pdf"));
            if (!_closed && _opening == null && _file == null) await OpenAsync(sample);
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private async void PickFile(object sender, RoutedEventArgs args)
    {
        if (_picking) return;
        _picking = true;
        try
        {
            var picker = new FileOpenPicker(Owner.AppWindow.Id);
            picker.FileTypeFilter.Add(".pdf");
            var file = await picker.PickSingleFileAsync();
            if (file != null && !_closed) await OpenAsync(await StorageFile.GetFileFromPathAsync(file.Path));
        }
        catch (Exception ex) { ShowError(ex.Message); }
        finally { _picking = false; }
    }

    private async Task OpenAsync(StorageFile file, bool keepView = false)
    {
        _opening?.Cancel();
        using var opening = new CancellationTokenSource();
        _opening = opening;
        ErrorBar.IsOpen = false;
        Status.Text = "読み込み中…";
        try
        {
#if DXGI_SWAP_CHAIN
            var scene = await TileScene.OpenAsync(file, opening.Token);
#else
            var scene = await TileScene.OpenAsync(_compositor!, file, opening.Token);
#endif
            if (opening.IsCancellationRequested)
            {
                await scene.CloseAsync();
                return;
            }
            var old = _scene;
            _scene = scene;
            _file = file;
            scene.Delay = Delay.IsChecked == true;
            scene.PublishedTile += RefreshStatus;
            scene.RenderError += ShowError;
            DocumentExtent.Width = scene.Layout.Width;
            DocumentExtent.Height = scene.Layout.Height;
#if DXGI_SWAP_CHAIN
            scene.FrameChanged += ScheduleFrame;
#else
            ElementCompositionPreview.SetElementChildVisual(Paper, scene.Root);
#endif
            Owner.Title = file.Name + " — DwmPdf";
            Scroller.UpdateLayout();
            if (!keepView)
            {
                Scroller.ZoomTo(1, null, new ScrollingZoomOptions(ScrollingAnimationMode.Disabled));
                Scroller.ScrollTo(0, 0, new ScrollingScrollOptions(ScrollingAnimationMode.Disabled));
            }
            Schedule();
            if (old != null)
            {
                old.RenderError -= ShowError;
                old.PublishedTile -= RefreshStatus;
#if DXGI_SWAP_CHAIN
                old.FrameChanged -= ScheduleFrame;
#endif
                await old.CloseAsync();
            }
        }
        catch (OperationCanceledException) when (opening.IsCancellationRequested) { }
        catch (Exception ex) { if (!opening.IsCancellationRequested) ShowError(ex.Message); }
        finally
        {
            if (_opening == opening) _opening = null;
            RefreshStatus();
        }
    }

    // Both presenters plan tiles from the same ScrollView pose notifications.
    private void Schedule()
    {
        if (_scheduled || _scene == null || _closed) return;
        _scheduled = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, () =>
        {
            _scheduled = false;
            if (_scene == null || _closed || XamlRoot == null) return;
            double z = Scroller.ZoomFactor, d = XamlRoot.RasterizationScale;
            double centeredInset = Math.Max(0, Scroller.ViewportWidth - _scene.Layout.Width * z) / 2;
            Rect view = new((Scroller.HorizontalOffset - centeredInset) / z, Scroller.VerticalOffset / z,
                Scroller.ViewportWidth / z, Scroller.ViewportHeight / z);
            var origin = Scroller.TransformToVisual(null).TransformPoint(new(0, 0));
            _scene.Update(view, d * z, Scroller.State == ScrollingInteractionState.Idle, new(origin.X * d, origin.Y * d));
#if DXGI_SWAP_CHAIN
            _viewportBounds = new(origin.X * d, origin.Y * d, Scroller.ViewportWidth * d, Scroller.ViewportHeight * d);
            ScheduleFrame();
#endif
            RefreshStatus();
        });
    }

    private void RefreshStatus()
    {
        if (_closed || _opening != null) return;
        string status = _scene?.PageStatus ?? "PDF を選択してください";
        string zoom = $"{Scroller.ZoomFactor * 100:0}%";
        if (Status.Text != status) Status.Text = status;
        if (!Equals(Zoom.Content, zoom)) Zoom.Content = zoom;
    }

    private void ShowError(string message)
    {
        if (_closed) return;
        ErrorBar.Message = message;
        ErrorBar.IsOpen = true;
    }

    private void ChangeDelay(object sender, RoutedEventArgs args)
    {
        if (_scene != null) _scene.Delay = Delay.IsChecked == true;
    }

    private void ResetZoom(object sender, RoutedEventArgs args) => Scroller.ZoomTo(1, null);
    private void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => Schedule();
#if DXGI_SWAP_CHAIN
    private Rect ViewportBounds(double density)
    {
        var origin = Scroller.TransformToVisual(null).TransformPoint(new(0, 0));
        return new(origin.X * density, origin.Y * density, Scroller.ViewportWidth * density, Scroller.ViewportHeight * density);
    }

    private void ScheduleFrame()
    {
        if (_frameScheduled || _closed || _scene == null) return;
        _frameScheduled = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, () =>
        {
            _frameScheduled = false;
            if (_closed || _scene == null || _dxgiViewport == null) return;
            var background = ((Content as Grid)?.Background as SolidColorBrush)?.Color ?? Colors.Black;
            try { _dxgiViewport.Draw(_scene, _viewportBounds, background); }
            catch (Exception ex)
            {
                if (_opening == null && _file != null && _scene.Device.IsDeviceLost(ex.HResult))
                    _ = OpenAsync(_file, keepView: true);
                else
                    ShowError($"DXGI の表示に失敗しました。{ex.Message} (0x{ex.HResult:X8})");
            }
        });
    }
#else
    private void RecoverSurfaces(object? sender, object args)
    {
        DispatcherQueue.TryEnqueue(async () =>
        {
            if (!_closed && _opening == null && _file != null) await OpenAsync(_file, keepView: true);
        });
    }
#endif

    internal async void Close()
    {
        _closed = true;
        _opening?.Cancel();
#if DXGI_SWAP_CHAIN
        _dxgiViewport?.Dispose();
#else
        Microsoft.UI.Xaml.Media.CompositionTarget.SurfaceContentsLost -= RecoverSurfaces;
#endif
        if (XamlRoot != null) XamlRoot.Changed -= RootChanged;
        var scene = _scene;
        _scene = null;
        if (scene != null) await scene.CloseAsync();
    }
}
