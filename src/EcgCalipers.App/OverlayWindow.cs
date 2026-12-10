using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;
using EcgCalipers.Core;

namespace EcgCalipers.App;

/// <summary>
/// The see-through, always-on-top overlay. On open it measures the ECG grid underneath and drops a
/// calibrated caliper, with no dialogs. It re-measures when moved, resized or when the zoom underneath
/// changes, and falls back to manual calibration when it isn't confident.
///
/// Transparency: a per-pixel-alpha layered window (WPF AllowsTransparency), which is the only approach
/// that looks right on every PC (DWM "glass" picks up a tint when transparency effects are off, over
/// remote desktop, etc.). With GPU rendering, layered windows are a documented cause of WPF render-thread
/// failures reported as "Insufficient memory to continue the execution of the program", so the overlay
/// renders in software by default: a few lines and labels cost little, and the GPU path is never used.
/// </summary>
public sealed class OverlayWindow : Window
{
    private enum DetectReason { Startup, Explicit, Settle, Poll }

    private const int HotkeyId = 0xEC6;
    private const uint HotkeyVk = 0x45; // E  (Ctrl+Alt+E)

    private readonly AppSettings _settings;
    private readonly bool _persistSettings;
    private readonly bool _gpu;
    private readonly CaliperLayer _layer = new();
    private readonly QtcPanel _qtc = new();
    private readonly TextBlock _status = new();
    private readonly Border _banner = new();
    private readonly TextBlock _bannerText = new();
    private readonly Grid _content = new();
    private readonly DispatcherTimer _bannerTimer = new() { Interval = TimeSpan.FromSeconds(7) };
    private readonly DispatcherTimer _pollTimer = new() { Interval = TimeSpan.FromSeconds(1.5) };
    private readonly DispatcherTimer _settleTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };

    private static readonly Brush StatusOk = Frozen(Color.FromRgb(0xCF, 0xD8, 0xDC));
    private static readonly Brush StatusWarn = Frozen(Color.FromRgb(0xFF, 0xB7, 0x4D));

    private Calibration _cal = Calibration.None;
    private double _gridLx, _gridLy;          // last confident grid, in points
    private bool _detecting;
    private bool _affinityWorks = true;       // SetWindowDisplayAffinity available (Windows 10 2004+)
    private bool _excludedFromCapture;        // currently excluded (permanently, if HideFromScreenshots)
    private bool _hotkeyRegistered;
    private IntPtr _hwnd;
    private Button? _settingsButton;

    // Capture state, touched only by the single in-flight detection (guarded by _detecting).
    private byte[]? _captureBuffer;
    private ulong _lastHash;
    private GridResult? _lastResult;

    // Diagnostics (read by the self-test).
    internal CaliperLayer Layer => _layer;
    internal Calibration CurrentCalibration => _cal;
    internal GridResult? LastResult => _lastResult;
    internal ScreenCapture.Frame? LastFrame { get; private set; }
    internal int Detections { get; private set; }
    internal int SkippedUnchanged { get; private set; }
    internal double LastDetectMs { get; private set; }
    internal bool ExcludedFromCapture => _excludedFromCapture;
    internal IntPtr Hwnd => _hwnd;
    internal TimeSpan PollInterval { get => _pollTimer.Interval; set => _pollTimer.Interval = value; }
    internal Task RedetectAsync() => DetectAsync(DetectReason.Explicit);
    internal Button? SettingsButton => _settingsButton;
    internal ContextMenu? OpenMenu { get; private set; }
    internal void OpenCaliperMenu(Caliper c) => ShowCaliperMenu(c);

    public OverlayWindow(AppSettings settings, bool persistSettings, bool gpuRendering)
    {
        _settings = settings;
        _persistSettings = persistSettings;
        _gpu = gpuRendering;

        Title = "ECG Calipers";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;               // see class comment
        Background = Brushes.Transparent;
        Topmost = true;
        ResizeMode = ResizeMode.CanResize;
        MinWidth = 360;
        MinHeight = 220;
        FontFamily = new FontFamily("Segoe UI");
        try { Icon = BitmapFrame.Create(new Uri("pack://application:,,,/app.ico")); }
        catch { /* the .exe's embedded icon is used instead */ }
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0,
            ResizeBorderThickness = new Thickness(6),
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false,
        });

        RestorePlacement();
        Content = BuildLayout();
        _layer.ShowTicks = _settings.ShowTicks;

        _layer.Changed += (_, _) => UpdateReadouts();
        _layer.ContextRequested += (_, c) => ShowCaliperMenu(c);
        _qtc.CopyRequested += (_, _) => Copy();
        _bannerTimer.Tick += (_, _) => { _banner.Visibility = Visibility.Collapsed; _bannerTimer.Stop(); };
        _settleTimer.Tick += async (_, _) => { _settleTimer.Stop(); await DetectAsync(DetectReason.Settle); };
        _pollTimer.Tick += async (_, _) =>
        {
            if (_settings.WatchZoom && _excludedFromCapture && !_layer.IsDragging && IsVisible && WindowState == WindowState.Normal)
                await DetectAsync(DetectReason.Poll);
        };

        SourceInitialized += (_, _) => OnSourceInitialized();
        ContentRendered += async (_, _) =>
        {
            await Task.Delay(150);
            await DetectAsync(DetectReason.Startup);
            _pollTimer.Start();
        };
        LocationChanged += (_, _) => RestartSettle();
        SizeChanged += (_, _) => RestartSettle();
        DpiChanged += (_, _) => RestartSettle();
        StateChanged += async (_, _) =>
        {
            if (WindowState == WindowState.Normal) await DetectAsync(DetectReason.Explicit);
        };
        PreviewKeyDown += OnPreviewKeyDown;
        Closing += OnClosing;
        UpdateReadouts();
    }

    // ================================================================ layout

    private UIElement BuildLayout()
    {
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var toolbar = BuildToolbar();
        Grid.SetRow(toolbar, 0);
        root.Children.Add(toolbar);

        // Alpha 1/255: invisible, but a layered window only receives clicks where it isn't fully transparent.
        _content.Background = Frozen(Color.FromArgb(1, 255, 255, 255));
        _content.Children.Add(_layer);
        _content.Children.Add(_qtc);
        _bannerText.Foreground = Brushes.White;
        _bannerText.TextWrapping = TextWrapping.Wrap;
        _bannerText.FontSize = 13;
        _banner.Child = _bannerText;
        _banner.Background = Frozen(Color.FromArgb(235, 0x26, 0x32, 0x38));
        _banner.CornerRadius = new CornerRadius(6);
        _banner.Padding = new Thickness(12, 8, 12, 8);
        _banner.Margin = new Thickness(0, 0, 0, 16);
        _banner.MaxWidth = 560;
        _banner.HorizontalAlignment = HorizontalAlignment.Center;
        _banner.VerticalAlignment = VerticalAlignment.Bottom;
        _banner.Visibility = Visibility.Collapsed;
        _banner.IsHitTestVisible = false;
        _content.Children.Add(_banner);
        Grid.SetRow(_content, 1);
        root.Children.Add(_content);

        var outline = new Border
        {
            BorderBrush = Frozen(Color.FromArgb(190, 0x15, 0x65, 0xC0)),
            BorderThickness = new Thickness(2),
            IsHitTestVisible = false,
        };
        Grid.SetRowSpan(outline, 2);
        root.Children.Add(outline);
        return root;
    }

    private Border BuildToolbar()
    {
        var dock = new DockPanel { LastChildFill = true };

        var right = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(right, Dock.Right);
        _settingsButton = ToolButton("⚙", "Settings", () => ShowSettingsMenu(_settingsButton!));
        right.Children.Add(_settingsButton);
        right.Children.Add(ToolButton("?", "Keyboard shortcuts (F1)", ShowHelp));
        right.Children.Add(ToolButton("–", "Minimise (Ctrl+Alt+E brings it back)", () => WindowState = WindowState.Minimized));
        right.Children.Add(ToolButton("✕", "Close", Close));
        dock.Children.Add(right);

        var left = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(left, Dock.Left);
        left.Children.Add(ToolButton("Time", "Add a time caliper (T)", AddTimeCaliper));
        left.Children.Add(ToolButton("Amp", "Add an amplitude caliper (A)", AddAmplitudeCaliper));
        left.Children.Add(ToolButton("QTc", "QTc: RR and QT calipers with live readout (Q)", ToggleQtc));
        left.Children.Add(ToolButton("March", "March out the selected caliper (M)", ToggleMarch));
        left.Children.Add(ToolButton("Calibrate", "Calibrate manually with the selected caliper (K)", ManualCalibrate));
        left.Children.Add(ToolButton("Re-detect", "Measure the grid again (R)", async () => await DetectAsync(DetectReason.Explicit)));
        dock.Children.Add(left);

        _status.Foreground = StatusOk;
        _status.VerticalAlignment = VerticalAlignment.Center;
        _status.Margin = new Thickness(10, 0, 6, 0);
        _status.TextTrimming = TextTrimming.CharacterEllipsis;
        _status.FontSize = 12;
        dock.Children.Add(_status);

        var bar = new Border
        {
            Background = Frozen(Color.FromArgb(238, 0x26, 0x32, 0x38)),
            Padding = new Thickness(4, 3, 4, 3),
            Child = dock,
        };
        // Drag the window by the toolbar. Buttons handle their own clicks, so this only fires on the bar itself.
        bar.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed)
                try { DragMove(); } catch (InvalidOperationException) { }
        };
        return bar;
    }

    private static Button ToolButton(string text, string tip, Action onClick)
    {
        var b = new Button
        {
            Content = text,
            ToolTip = tip,
            Padding = new Thickness(9, 3, 9, 3),
            Margin = new Thickness(1, 0, 1, 0),
            Foreground = Brushes.White,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Focusable = false, // keep keyboard shortcuts with the overlay
            Cursor = Cursors.Hand,
        };
        b.Click += (_, _) => onClick();
        return b;
    }

    // ================================================================ window plumbing

    private void OnSourceInitialized()
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        var source = HwndSource.FromHwnd(_hwnd);
        source?.AddHook(WndProc);

        // Software rendering for this window: keeps the layered-window path off the GPU (see class comment).
        if (!_gpu && source?.CompositionTarget is { } target) target.RenderMode = RenderMode.SoftwareOnly;

        if (_settings.HideFromScreenshots) SetCaptureExclusion(true);

        _hotkeyRegistered = NativeMethods.RegisterHotKey(_hwnd, HotkeyId,
            NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT | NativeMethods.MOD_NOREPEAT, HotkeyVk);
    }

    /// <summary>Keeps this window out of screen captures (ours, screenshots, screen sharing).</summary>
    internal bool SetCaptureExclusion(bool exclude)
    {
        if (_hwnd == IntPtr.Zero || !_affinityWorks) return false;
        bool ok = NativeMethods.SetWindowDisplayAffinity(_hwnd, exclude ? NativeMethods.WDA_EXCLUDEFROMCAPTURE : NativeMethods.WDA_NONE);
        if (!ok && exclude) _affinityWorks = false; // older Windows
        _excludedFromCapture = ok && exclude;
        return ok;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_HOTKEY && wParam.ToInt32() == HotkeyId)
        {
            handled = true;
            if (WindowState == WindowState.Minimized || !IsActive)
            {
                WindowState = WindowState.Normal;
                Activate();
                Topmost = true;
                _layer.Focus();
                _ = DetectAsync(DetectReason.Explicit);
            }
            else WindowState = WindowState.Minimized;
        }
        return IntPtr.Zero;
    }

    private void RestorePlacement()
    {
        Width = Math.Max(MinWidth, _settings.Width);
        Height = Math.Max(MinHeight, _settings.Height);
        bool onScreen = !double.IsNaN(_settings.Left) && !double.IsNaN(_settings.Top)
            && _settings.Left < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 80
            && _settings.Top < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 60
            && _settings.Left + Width > SystemParameters.VirtualScreenLeft + 80
            && _settings.Top > SystemParameters.VirtualScreenTop - 10;
        if (onScreen)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = _settings.Left;
            Top = _settings.Top;
        }
        else WindowStartupLocation = WindowStartupLocation.CenterScreen;
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_persistSettings)
        {
            var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
            _settings.Left = bounds.Left; _settings.Top = bounds.Top;
            _settings.Width = bounds.Width; _settings.Height = bounds.Height;
            _settings.Save();
        }
        if (_hotkeyRegistered) NativeMethods.UnregisterHotKey(_hwnd, HotkeyId);
        _pollTimer.Stop();
        LastFrame = null;
        _captureBuffer = null;
    }

    private void RestartSettle()
    {
        if (!IsLoaded) return;
        _settleTimer.Stop();
        _settleTimer.Start();
    }

    // ================================================================ grid detection

    private async Task DetectAsync(DetectReason reason)
    {
        if (_detecting || !IsLoaded || WindowState == WindowState.Minimized) return;
        if (_layer.ActualWidth < 40 || _layer.ActualHeight < 40) return;
        _detecting = true;
        try
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            // Per-monitor DPI aware, so PointToScreen gives physical pixels.
            var origin = _layer.PointToScreen(new Point(0, 0));
            int x = (int)Math.Round(origin.X), y = (int)Math.Round(origin.Y);
            int w = (int)Math.Round(_layer.ActualWidth * dpi.DpiScaleX);
            int h = (int)Math.Round(_layer.ActualHeight * dpi.DpiScaleY);

            var (frame, result, unchanged) = await CaptureAndDetectAsync(x, y, w, h, reason);
            if (frame is null || result is null)
            {
                if (reason is DetectReason.Startup or DetectReason.Explicit)
                    ShowBanner("Couldn't read the screen under the window. Calibrate manually: stretch a caliper over 5 large boxes and press K.");
                return;
            }
            LastFrame = frame;
            if (unchanged) return; // nothing under the window changed since the last check
            // Offset between the rounded capture origin and the layer's true origin (physical pixels).
            ApplyDetection(result, dpi, reason, x - origin.X, y - origin.Y);
        }
        finally
        {
            _detecting = false;
        }
    }

    /// <summary>Captures the screen under the overlay (without the overlay in it) and measures the grid, off the UI thread.</summary>
    private async Task<(ScreenCapture.Frame? frame, GridResult? result, bool unchanged)> CaptureAndDetectAsync(
        int x, int y, int w, int h, DetectReason reason)
    {
        bool skipIfUnchanged = reason == DetectReason.Poll;
        if (_excludedFromCapture)
            return await Task.Run(() => CaptureAndDetect(x, y, w, h, skipIfUnchanged));

        if (_affinityWorks && SetCaptureExclusion(true))
        {
            // "Show calipers in screenshots" is on: exclude only for the moment of capture.
            try
            {
                await Task.Delay(60); // let the compositor apply it
                return await Task.Run(() => CaptureAndDetect(x, y, w, h, skipIfUnchanged));
            }
            finally { SetCaptureExclusion(false); }
        }

        // Older Windows without capture exclusion: hide our drawing briefly (never for the background check).
        if (reason == DetectReason.Poll) return (null, null, false);
        double opacity = _content.Opacity;
        _content.Opacity = 0;
        try
        {
            await Task.Delay(90);
            return await Task.Run(() => CaptureAndDetect(x, y, w, h, skipIfUnchanged));
        }
        finally { _content.Opacity = opacity; }
    }

    private (ScreenCapture.Frame?, GridResult?, bool) CaptureAndDetect(int x, int y, int w, int h, bool skipIfUnchanged)
    {
        var frame = ScreenCapture.Capture(x, y, w, h, _captureBuffer);
        if (frame is null) return (null, null, false);
        _captureBuffer = frame.Bgra;

        ulong hash = QuickHash(frame.Bgra);
        if (skipIfUnchanged && hash == _lastHash && _lastResult is not null)
        {
            SkippedUnchanged++;
            return (frame, _lastResult, true);
        }
        _lastHash = hash;

        var sw = Stopwatch.StartNew();
        var result = GridDetector.Detect(frame.Bgra, frame.Width, frame.Height, frame.Stride);
        LastDetectMs = sw.Elapsed.TotalMilliseconds;
        Detections++;
        _lastResult = result;
        return (frame, result, false);
    }

    /// <summary>Cheap fingerprint of a frame (every 13th byte), to skip re-measuring an unchanged screen.</summary>
    private static ulong QuickHash(byte[] data)
    {
        ulong h = 14695981039346656037UL;
        for (int i = 0; i < data.Length; i += 13) h = (h ^ data[i]) * 1099511628211UL;
        return h ^ (ulong)data.Length;
    }

    private void ApplyDetection(GridResult r, DpiScale dpi, DetectReason reason, double offX, double offY)
    {
        bool explicitAsk = reason is DetectReason.Startup or DetectReason.Explicit;

        if (!r.IsConfident())
        {
            _layer.ClearGrid();
            if (explicitAsk)
            {
                if (_cal.TimeSource == CalibrationSource.Auto) _cal = Calibration.None; // stale for this tracing
                if (!_layer.Calipers.Any(c => c.Kind == CaliperKind.Time)) AddTimeCaliper();
                ShowBanner($"Couldn't lock on to the grid ({r.Message.TrimEnd('.')}). " +
                           "Stretch the caliper across 5 large boxes and press K to calibrate manually.", 12);
            }
            UpdateReadouts();
            return;
        }

        double lx = r.LargeBoxX / dpi.DpiScaleX, ly = r.LargeBoxY / dpi.DpiScaleY;
        _layer.SetGrid(lx, ly, (r.PhaseX + offX) / dpi.DpiScaleX, (r.PhaseY + offY) / dpi.DpiScaleY);

        // A manual calibration stands until the user presses R.
        if (_cal.TimeSource == CalibrationSource.Manual && reason != DetectReason.Explicit)
        {
            UpdateReadouts();
            return;
        }

        var fresh = Calibration.FromGrid(lx, ly, _settings.Paper);
        bool hadAuto = _cal.HasTime && _cal.TimeSource == CalibrationSource.Auto;
        bool changed = !hadAuto || Math.Abs(fresh.MsPerUnit - _cal.MsPerUnit) / _cal.MsPerUnit > 0.01;
        _gridLx = lx; _gridLy = ly;

        if (explicitAsk || changed)
        {
            _cal = fresh;
            if (!explicitAsk && hadAuto)
                ShowBanner($"Zoom changed: recalibrated to {fresh.UnitsPer1000Ms:0.#} pts = 1000 msec.");
            else if (explicitAsk)
                ShowBanner($"Calibrated automatically: {fresh.UnitsPer1000Ms:0.#} pts = 1000 msec. " +
                           "The blue ticks on the edges should sit on the heavy grid lines.", 5);
        }

        if (reason == DetectReason.Startup && _layer.Calipers.Count == 0) AddTimeCaliper();
        UpdateReadouts();
    }

    // ================================================================ caliper commands

    private double LargeBoxPoints => _cal.HasTime ? _settings.Paper.MsPerLargeBox / _cal.MsPerUnit : 30;
    private double LargeBoxPointsY => _cal.HasAmplitude ? _settings.Paper.MvPerLargeBox / _cal.MvPerUnit : LargeBoxPoints;

    internal void AddTimeCaliper()
    {
        double span = 4 * LargeBoxPoints; // 800 msec at 25 mm/s
        double cx = _layer.ActualWidth / 2, cy = _layer.ActualHeight / 2 + 18 * (_layer.Calipers.Count % 4);
        _layer.Add(new Caliper { Kind = CaliperKind.Time, Bar1 = cx - span / 2, Bar2 = cx + span / 2, Cross = cy });
        _layer.Focus();
    }

    private void AddAmplitudeCaliper()
    {
        double span = 2 * LargeBoxPointsY; // 1 mV at 10 mm/mV
        double cx = _layer.ActualWidth * 0.3 + 18 * (_layer.Calipers.Count % 4), cy = _layer.ActualHeight / 2;
        _layer.Add(new Caliper { Kind = CaliperKind.Amplitude, Bar1 = cy - span / 2, Bar2 = cy + span / 2, Cross = cx });
        _layer.Focus();
    }

    private Caliper? RR => _layer.Calipers.FirstOrDefault(c => c.Role == CaliperRole.RR);
    private Caliper? QT => _layer.Calipers.FirstOrDefault(c => c.Role == CaliperRole.QT);

    /// <summary>
    /// Q: clear the screen and drop an RR and a QT caliper with the live panel (other calipers are removed
    /// so the screen isn't busy). Q again removes them.
    /// </summary>
    internal void ToggleQtc()
    {
        bool leaving = RR is not null || QT is not null;
        foreach (var c in _layer.Calipers.Where(c => !leaving || c.Role != CaliperRole.Plain).ToList()) _layer.Remove(c);
        if (leaving)
        {
            UpdateReadouts();
            return;
        }
        double box = LargeBoxPoints, w = _layer.ActualWidth, h = _layer.ActualHeight;
        double x0 = Math.Max(20, w * 0.3);
        _layer.Add(new Caliper { Role = CaliperRole.QT, Bar1 = x0, Bar2 = x0 + 2 * box, Cross = h * 0.62 });
        _layer.Add(new Caliper { Role = CaliperRole.RR, Bar1 = x0, Bar2 = x0 + 4 * box, Cross = h * 0.38 });
        _layer.Focus();
        if (!_cal.HasTime) ShowBanner("Not calibrated yet: press R to detect the grid, or K to calibrate manually.");
    }

    private void ToggleMarch()
    {
        var c = _layer.Selected is { Kind: CaliperKind.Time } s ? s : RR ?? _layer.Calipers.FirstOrDefault(k => k.Kind == CaliperKind.Time);
        if (c is null) { ShowBanner("Add a time caliper first (T)."); return; }
        c.MarchOut = !c.MarchOut;
        _layer.RaiseChanged();
    }

    /// <summary>Right-click on a caliper: march out / delete.</summary>
    private void ShowCaliperMenu(Caliper c)
    {
        var menu = BuildCaliperMenu(c);
        menu.PlacementTarget = _layer;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        OpenMenu = menu;
        menu.IsOpen = true;
    }

    internal ContextMenu BuildCaliperMenu(Caliper c)
    {
        var menu = new ContextMenu();
        if (c.Kind == CaliperKind.Time)
        {
            var march = new MenuItem { Header = "March out", IsCheckable = true, IsChecked = c.MarchOut, InputGestureText = "M" };
            march.Click += (_, _) => { c.MarchOut = !c.MarchOut; _layer.RaiseChanged(); };
            menu.Items.Add(march);
        }
        var delete = new MenuItem { Header = "Delete", InputGestureText = "Del" };
        delete.Click += (_, _) => { _layer.Remove(c); UpdateReadouts(); };
        menu.Items.Add(delete);
        return menu;
    }

    private void SetBeats(int n)
    {
        var c = _layer.Selected is { Kind: CaliperKind.Time } s ? s : RR;
        if (c is null) return;
        c.Beats = n;
        _layer.RaiseChanged();
        if (n > 1) ShowBanner($"Caliper spans {n} beats: stretch it across {n} intervals; it shows the mean.", 4);
    }

    private void ManualCalibrate()
    {
        var c = _layer.Selected ?? _layer.Calipers.FirstOrDefault(k => k.Kind == CaliperKind.Time);
        if (c is null)
        {
            AddTimeCaliper();
            ShowBanner("Stretch this caliper across a known interval (e.g. 5 large boxes), then press K again.");
            return;
        }
        var dlg = new CalibrationDialog(c.Kind, c.Span) { Owner = this };
        if (dlg.ShowDialog() != true) return;

        if (c.Kind == CaliperKind.Time)
        {
            c.Beats = 1;
            _cal = _cal.WithManualTime(c.Span, dlg.Value, _settings.Paper);
            _layer.ClearGrid();
            ShowBanner($"Manual calibration: {_cal.UnitsPer1000Ms:0.#} pts = 1000 msec. Press R to go back to automatic.");
        }
        else
        {
            _cal = _cal.WithManualAmplitude(c.Span, dlg.Value);
            ShowBanner("Amplitude calibrated manually.");
        }
        UpdateReadouts();
    }

    private void DeleteSelected()
    {
        if (_layer.Selected is { } c) _layer.Remove(c);
    }

    private void Copy()
    {
        string? text = null;
        if (RR is not null && QT is not null && QtcReadout.From(RR, QT, _cal) is { } r)
            text = r.ToClipboardText(_settings.Formula);
        else if (_layer.Selected is { } c)
            text = c.Label(_cal);
        if (text is null) return;
        for (int i = 0; i < 5; i++)
        {
            try { Clipboard.SetText(text); ShowBanner($"Copied: {text}", 3); return; }
            catch (System.Runtime.InteropServices.COMException) { Thread.Sleep(40); } // clipboard busy
        }
    }

    /// <summary>Diagnostic: puts exactly what the detector saw on the clipboard (memory only, nothing saved).</summary>
    private void CopyDetectorView()
    {
        if (LastFrame is not { } f) { ShowBanner("Nothing captured yet. Press R first."); return; }
        var bmp = BitmapSource.Create(f.Width, f.Height, 96, 96, PixelFormats.Bgr32, null, f.Bgra, f.Stride);
        try
        {
            Clipboard.SetImage(bmp);
            ShowBanner("Copied the detector's view to the clipboard. It may contain patient details; handle it accordingly.", 6);
        }
        catch (System.Runtime.InteropServices.COMException) { ShowBanner("Clipboard busy; try again."); }
    }

    // ================================================================ readouts

    private void UpdateReadouts()
    {
        _layer.Calibration = _cal;

        var rr = RR; var qt = QT;
        if (rr is null && qt is null) _qtc.Visibility = Visibility.Collapsed;
        else
        {
            _qtc.Visibility = Visibility.Visible;
            string? why = rr is null ? "RR caliper deleted (Q twice to restore)"
                        : qt is null ? "QT caliper deleted (Q twice to restore)"
                        : !_cal.HasTime ? "Not calibrated" : null;
            _qtc.Update(QtcReadout.From(rr, qt, _cal), _settings.Formula, why);
        }

        string paper = $"{_settings.SpeedMmPerSec:0} mm/s, {_settings.GainMmPerMv:0} mm/mV";
        string state = _cal.TimeSource switch
        {
            CalibrationSource.Auto => _layer.GridLocked ? "  ✓ grid locked" : "  (grid not visible)",
            CalibrationSource.Manual => "",
            _ => "  · press R to detect or K to calibrate",
        };
        string text = $"{_cal.Describe()}{state}   ·   {paper}";
        if (_status.Text != text) _status.Text = text;
        var brush = _cal.HasTime ? StatusOk : StatusWarn;
        if (_status.Foreground != brush) _status.Foreground = brush;
    }

    private void ShowBanner(string text, double seconds = 7)
    {
        _bannerText.Text = text;
        _banner.Visibility = Visibility.Visible;
        _bannerTimer.Stop();
        _bannerTimer.Interval = TimeSpan.FromSeconds(seconds);
        _bannerTimer.Start();
    }

    // ================================================================ keyboard

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var mods = Keyboard.Modifiers;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        bool ctrl = mods.HasFlag(ModifierKeys.Control), shift = mods.HasFlag(ModifierKeys.Shift);
        e.Handled = true;

        if (ctrl && shift && key == Key.D) { CopyDetectorView(); return; }
        if (ctrl && key == Key.C) { Copy(); return; }

        double step = shift ? 10 : ctrl ? 0.25 : 1;
        switch (key)
        {
            case Key.T: AddTimeCaliper(); break;
            case Key.A: AddAmplitudeCaliper(); break;
            case Key.Q: ToggleQtc(); break;
            case Key.M: ToggleMarch(); break;
            case Key.K: ManualCalibrate(); break;
            case Key.R: _ = DetectAsync(DetectReason.Explicit); break;
            case Key.C: Copy(); break;
            case Key.Delete: case Key.Back: DeleteSelected(); break;
            case Key.Escape: _layer.Select(null, CaliperPart.None); break;
            case Key.Tab: _layer.SelectNext(); break;
            case Key.Left: _layer.Nudge(-step, 0); break;
            case Key.Right: _layer.Nudge(step, 0); break;
            case Key.Up: _layer.Nudge(0, -step); break;
            case Key.Down: _layer.Nudge(0, step); break;
            case Key.F1: case Key.H: ShowHelp(); break;
            case >= Key.D1 and <= Key.D9: SetBeats(key - Key.D0); break;
            case >= Key.NumPad1 and <= Key.NumPad9: SetBeats(key - Key.NumPad0); break;
            default: e.Handled = false; break;
        }
    }

    private void ShowHelp()
    {
        string hotkey = _hotkeyRegistered ? "Ctrl+Alt+E   show / hide the overlay from any app" : "(Ctrl+Alt+E is in use by another app)";
        MessageBox.Show(this,
            "T            add a time caliper\n" +
            "A            add an amplitude caliper\n" +
            "Q            QTc: clears the screen, drops RR + QT calipers with live readout (Q again removes)\n" +
            "1–9          beats spanned by the RR (or selected) caliper; shows the mean\n" +
            "M            march out the selected caliper\n" +
            "C, Ctrl+C    copy the QTc line (or the selected measurement)\n" +
            "R            re-detect the grid (returns to automatic calibration)\n" +
            "K            calibrate manually with the selected caliper\n" +
            "Arrows       nudge (Shift ×10, Ctrl ×¼); a clicked bar moves alone\n" +
            "Tab          next caliper        Delete  remove caliper        Esc  deselect\n" +
            "Right-click  a caliper to march it out or delete it\n" +
            "Ctrl+Shift+D copy what the detector saw (diagnostic)\n" +
            hotkey + "\n\n" +
            "Drag bars to resize, the crossbar or label to move. Drag the window by its toolbar; resize from any edge.\n" +
            "Nothing is sent anywhere; screen captures stay in memory. Errors are logged (technical details only) to\n" +
            CrashLog.PathName,
            "ECG Calipers: shortcuts", MessageBoxButton.OK, MessageBoxImage.None);
    }

    // ================================================================ settings

    private void ShowSettingsMenu(Button anchor)
    {
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };

        var speed = new MenuItem { Header = "Paper speed" };
        foreach (var s in new[] { 25.0, 50.0 })
            speed.Items.Add(Check($"{s:0} mm/s", _settings.SpeedMmPerSec == s, () => { _settings.SpeedMmPerSec = s; PaperChanged(); }));
        menu.Items.Add(speed);

        var gain = new MenuItem { Header = "Gain" };
        foreach (var g in new[] { 5.0, 10.0, 20.0 })
            gain.Items.Add(Check($"{g:0} mm/mV", _settings.GainMmPerMv == g, () => { _settings.GainMmPerMv = g; PaperChanged(); }));
        menu.Items.Add(gain);

        var formula = new MenuItem { Header = "Headline QTc formula" };
        foreach (var f in Enum.GetValues<QtcFormula>())
            formula.Items.Add(Check(f.ToString(), _settings.Formula == f, () => { _settings.Formula = f; UpdateReadouts(); }));
        menu.Items.Add(formula);

        menu.Items.Add(new Separator());
        menu.Items.Add(Check("Show grid tick marks", _settings.ShowTicks, () => { _settings.ShowTicks = !_settings.ShowTicks; _layer.ShowTicks = _settings.ShowTicks; }));
        menu.Items.Add(Check("Recalibrate when zoom changes", _settings.WatchZoom, () => _settings.WatchZoom = !_settings.WatchZoom));
        menu.Items.Add(Check("Hide calipers from screenshots (needed for zoom watching)", _settings.HideFromScreenshots, () =>
        {
            _settings.HideFromScreenshots = !_settings.HideFromScreenshots;
            SetCaptureExclusion(_settings.HideFromScreenshots);
        }));
        menu.Items.Add(Check("Draw with the graphics card (restart to apply; not recommended)", _settings.GpuRendering, () =>
        {
            _settings.GpuRendering = !_settings.GpuRendering;
            ShowBanner("Close and reopen ECG Calipers to switch drawing mode.");
        }));
        OpenMenu = menu;
        menu.IsOpen = true;
    }

    private static MenuItem Check(string header, bool isChecked, Action onClick)
    {
        var item = new MenuItem { Header = header, IsCheckable = true, IsChecked = isChecked };
        item.Click += (_, _) => onClick();
        return item;
    }

    private void PaperChanged()
    {
        if (_cal.TimeSource == CalibrationSource.Auto && _gridLx > 0)
            _cal = Calibration.FromGrid(_gridLx, _gridLy, _settings.Paper);
        else if (_cal.TimeSource == CalibrationSource.Manual)
            ShowBanner("Manual calibration is in msec, so paper speed doesn't change it. Press R to use the grid instead.");
        UpdateReadouts();
    }

    private static SolidColorBrush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
