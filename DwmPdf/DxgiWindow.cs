#if DXGI_SWAP_CHAIN
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.Windows.Storage.Pickers;
using Windows.Foundation;
using Windows.Storage;

namespace DwmPdf;

internal sealed partial class DxgiWindow
{
    private const string AppName = "DwmPdf";
    private readonly DispatcherQueue _queue;
    private readonly DispatcherQueueTimer _inputTimer;
    private readonly WindowProc _windowProc;
    private readonly nint _window;
    private readonly AppWindow _appWindow;
    private readonly DxgiViewport _viewport;
    private readonly DxgiManipulation _input;
    private AppWindowPresenter? _windowedPresenter;
    private TileScene? _scene;
    private StorageFile? _file;
    private CancellationTokenSource? _opening;
    private Task _load = Task.CompletedTask;
    private long _gestureDeadline, _wheelDeadline;
    private bool _closed, _picking, _framePending, _resetView, _tilesChanged;
    private (int Width, int Height, double Density) _size;
    private (Rect View, double Scale, bool Settled)? _pose;

    [STAThread]
    private static void Main()
    {
        var controller = DispatcherQueueController.CreateOnCurrentThread();
        var queue = controller.DispatcherQueue;
        SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(queue));
        try
        {
            var viewer = new DxgiWindow(queue);
            ShowWindow(viewer._window, 5); // SW_SHOW
            viewer.QueueFrame();
            _ = viewer.OpenSampleAsync();
            queue.RunEventLoop();
            GC.KeepAlive(viewer);
        }
        finally
        {
            controller.ShutdownQueue();
        }
    }

    private DxgiWindow(DispatcherQueue queue)
    {
        _queue = queue;
        _inputTimer = queue.CreateTimer();
        _inputTimer.Interval = TimeSpan.FromMilliseconds(15);
        _inputTimer.Tick += (_, _) => QueueFrame();

        _windowProc = ProcessMessage;
        var instance = GetModuleHandle(null);
        nint className = Marshal.StringToHGlobalUni(AppName + ".DxgiWindow");
        ushort atom;
        try
        {
            atom = RegisterClassEx(new()
            {
                Size = (uint)Marshal.SizeOf<WindowClass>(),
                Procedure = Marshal.GetFunctionPointerForDelegate(_windowProc),
                Instance = instance,
                Cursor = LoadCursor(0, 32512), // IDC_ARROW
                ClassName = className,
            });
            if (atom == 0) throw new Win32Exception();
        }
        finally { Marshal.FreeHGlobal(className); }

        const int defaultPosition = unchecked((int)0x80000000);
        const uint overlappedWindow = 0x00CF0000;
        _window = CreateWindowEx(0, atom, AppName, overlappedWindow,
            defaultPosition, defaultPosition, 1152, 864, 0, 0, instance, 0);
        if (_window == 0) throw new Win32Exception();

        var id = Win32Interop.GetWindowIdFromWindow(_window);
        _appWindow = AppWindow.GetFromWindowId(id);
        _viewport = new(id);
        _input = new(_window);
    }

    private nint ProcessMessage(nint window, uint message, nuint wParam, nint lParam)
    {
        try
        {
            switch (message)
            {
                case 0x000F: // WM_PAINT
                    ValidateRect(window, 0);
                    QueueFrame();
                    return 0;
                case 0x0014: // WM_ERASEBKGND
                    return 1;
                case 0x0005: // WM_SIZE
                    QueueFrame();
                    break;
                case 0x02E0: // WM_DPICHANGED
                    var rect = Marshal.PtrToStructure<NativeRect>(lParam);
                    SetWindowPos(window, 0, rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top,
                        0x0014); // SWP_NOZORDER | SWP_NOACTIVATE
                    QueueFrame();
                    return 0;
                case 0x0010: // WM_CLOSE
                    _ = CloseAsync();
                    return 0;
                case 0x0100: // WM_KEYDOWN
                    if (HandleKey((int)wParam, (lParam & 0x40000000) != 0)) return 0;
                    break;
                case 0x020A: // WM_MOUSEWHEEL
                case 0x020E: // WM_MOUSEHWHEEL
                    HandleWheel(message == 0x020E, wParam, lParam);
                    return 0;
                case 0x0250: // DM_POINTERHITTEST (precision touchpad)
                case 0x0246: // WM_POINTERDOWN (touchscreen)
                    uint pointer = (ushort)wParam;
                    if (_scene != null && GetPointerType(pointer, out uint type)
                        && (message == 0x0250 ? type == 5 : type == 2) && _input.SetContact(pointer))
                    {
                        _gestureDeadline = Environment.TickCount64 + 200;
                        StartInputUpdates();
                        return 0;
                    }
                    break;
            }
        }
        catch (Exception ex) { ReportError(ex.Message); }
        return DefWindowProc(window, message, wParam, lParam);
    }

    private bool HandleKey(int key, bool repeat)
    {
        bool control = GetKeyState(0x11) < 0;
        if (key == 'O' && control)
        {
            if (!repeat) _ = PickFileAsync();
            return true;
        }
        if (key == 0x7A || key == 0x1B && _windowedPresenter != null) // F11 or Escape
        {
            if (!repeat) ToggleFullScreen();
            return true;
        }
        if (_scene == null || _resetView || _size.Width == 0) return false;
        double step = 48 * _size.Density;
        switch (key)
        {
            case 0x25: _input.Pan(-step, 0); break; // Left
            case 0x26: _input.Pan(0, -step); break; // Up
            case 0x27: _input.Pan(step, 0); break; // Right
            case 0x28: _input.Pan(0, step); break; // Down
            case 0x21: _input.Pan(0, -_size.Height * .9); break; // Page Up
            case 0x22: _input.Pan(0, _size.Height * .9); break; // Page Down
            case '0' when control:
                _input.Zoom(1, new(_size.Width / 2.0, _size.Height / 2.0), reset: true);
                break;
            default: return false;
        }
        StartWheelUpdates();
        return true;
    }

    private void HandleWheel(bool horizontal, nuint wParam, nint lParam)
    {
        if (_scene == null || _resetView || _size.Width == 0) return;
        double notches = (short)(wParam >> 16) / 120.0;
        if (!horizontal && (wParam & 0x0008) != 0) // MK_CONTROL
        {
            var point = new NativePoint { X = (short)lParam, Y = (short)(lParam >> 16) };
            ScreenToClient(_window, ref point);
            _input.Zoom(Math.Pow(1.2, notches), new(point.X, point.Y));
        }
        else
        {
            double distance = notches * 120 * _size.Density;
            if (horizontal || (wParam & 0x0004) != 0) // MK_SHIFT
                _input.Pan(horizontal ? distance : -distance, 0);
            else
                _input.Pan(0, -distance);
        }
        StartWheelUpdates();
    }

    private void StartWheelUpdates()
    {
        _wheelDeadline = Environment.TickCount64 + 120;
        StartInputUpdates();
    }

    private void StartInputUpdates()
    {
        if (!_inputTimer.IsRunning) _inputTimer.Start();
        QueueFrame();
    }

    private void ToggleFullScreen()
    {
        if (_windowedPresenter == null)
        {
            var previous = _appWindow.Presenter;
            _appWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
            _windowedPresenter = previous;
        }
        else
        {
            _appWindow.SetPresenter(_windowedPresenter);
            _windowedPresenter = null;
        }
        QueueFrame();
    }

    private async Task OpenSampleAsync()
    {
        try
        {
            var sample = await StorageFile.GetFileFromApplicationUriAsync(new Uri("ms-appx:///Assets/gesture-lab.pdf"));
            if (!_closed && !_picking && _opening == null && _file == null) await LoadAsync(sample);
        }
        catch (Exception ex) { ReportError(ex.Message); }
    }

    private async Task PickFileAsync()
    {
        if (_picking || _closed) return;
        _picking = true;
        try
        {
            var picker = new FileOpenPicker(_appWindow.Id);
            picker.FileTypeFilter.Add(".pdf");
            var file = await picker.PickSingleFileAsync();
            if (file == null || _closed) return;
            var storage = await StorageFile.GetFileFromPathAsync(file.Path);
            if (!_closed) await LoadAsync(storage);
        }
        catch (Exception ex) { ReportError(ex.Message); }
        finally { _picking = false; }
    }

    private Task LoadAsync(StorageFile file, bool keepView = false)
    {
        var next = OpenAsync(file, keepView);
        _load = _load.IsCompleted ? next : Task.WhenAll(_load, next);
        return next;
    }

    private async Task OpenAsync(StorageFile file, bool keepView)
    {
        _opening?.Cancel();
        using var opening = new CancellationTokenSource();
        _opening = opening;
        try
        {
            var scene = await TileScene.OpenAsync(file, opening.Token);
            if (opening.IsCancellationRequested)
            {
                await scene.CloseAsync();
                return;
            }
            var old = _scene;
            _scene = scene;
            _file = file;
            _pose = null;
            _resetView = !keepView;
            scene.FrameChanged += TilesChanged;
            scene.RenderError += ReportError;
            SetWindowText(_window, file.Name + " — " + AppName);
            QueueFrame();
            if (old != null) await CloseSceneAsync(old);
        }
        catch (OperationCanceledException) when (opening.IsCancellationRequested) { }
        catch (Exception ex) { if (!opening.IsCancellationRequested) ReportError(ex.Message); }
        finally { if (_opening == opening) _opening = null; }
    }

    private void QueueFrame()
    {
        if (_closed || _framePending) return;
        _framePending = _queue.TryEnqueue(DrawFrame);
    }

    private void DrawFrame()
    {
        _framePending = false;
        if (_closed || !GetClientRect(_window, out var rect)) return;
        int width = rect.Right, height = rect.Bottom;
        if (width == 0 || height == 0)
        {
            _inputTimer.Stop();
            return;
        }
        try
        {
            if (_scene != null)
            {
                var size = (Width: width, Height: height, Density: GetDpiForWindow(_window) / 96.0);
                if (_pose == null || size != _size)
                {
                    _input.Resize(width, height, _scene.Layout, size.Density, _resetView);
                    _size = size;
                    _resetView = false;
                }
                var pose = _input.Read();
                long now = Environment.TickCount64;
                if (pose.Settled && now >= Math.Max(_wheelDeadline, _gestureDeadline)) _inputTimer.Stop();
                pose.Settled &= now >= _wheelDeadline;
                if (_pose == pose && _inputTimer.IsRunning && !_tilesChanged) return;
                if (_pose != pose)
                {
                    _scene.Update(pose.View, pose.Scale, pose.Settled, new(0, 0));
                    _pose = pose;
                }
            }
            _tilesChanged = false;
            _viewport.Draw(_scene, width, height);
        }
        catch (Exception ex)
        {
            _inputTimer.Stop();
            if (_opening == null && _file != null && _scene?.Device.IsDeviceLost(ex.HResult) == true)
                _ = LoadAsync(_file, keepView: true);
            else
                ReportError($"DXGI の表示に失敗しました。{ex.Message} (0x{ex.HResult:X8})");
        }
    }

    private void TilesChanged()
    {
        _tilesChanged = true;
        QueueFrame();
    }

    private void ReportError(string message)
    {
        if (!_closed) SetWindowText(_window, $"{AppName} — {message}");
        System.Diagnostics.Debug.WriteLine(message);
    }

    private async Task CloseSceneAsync(TileScene scene)
    {
        scene.FrameChanged -= TilesChanged;
        scene.RenderError -= ReportError;
        await scene.CloseAsync();
    }

    private async Task CloseAsync()
    {
        if (_closed) return;
        _closed = true;
        _inputTimer.Stop();
        ShowWindow(_window, 0); // SW_HIDE
        _opening?.Cancel();
        try
        {
            if (_scene != null) await CloseSceneAsync(_scene);
            await _load;
        }
        finally
        {
            _viewport.Dispose();
            _input.Dispose();
            DestroyWindow(_window);
            _queue.EnqueueEventLoopExit();
        }
    }
}
#endif
