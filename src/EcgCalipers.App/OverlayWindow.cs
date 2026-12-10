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
/// always renders in software: a few lines and labels cost little, and the GPU path is never used.
/// </summary>
public sealed partial class OverlayWindow : Window
{
    private enum DetectReason { Startup, Explicit, Settle, Poll, Refresh }

    /// <summary>Beats read off the trace, in this window's coordinates (points), for placing calipers.</summary>
    private sealed record TracePoints(double BaselineY, IReadOnlyList<Beat> Beats, double MedianRr);

    private const int HotkeyId = 0xEC6;
    private const uint HotkeyVk = 0x45; // E  (Ctrl+Alt+E)

    private readonly AppSettings _settings;
    private readonly bool _persistSettings;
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
    private ulong _lastPrint;
    private GridResult? _lastResult;
    private readonly PulseDetector _pulseDetector = new();

    private DetectReason? _pending;           // a request that arrived while a check was in flight
    private int _unchangedStreak, _pollTick;  // back off the zoom check when the screen is static
    private bool _stale;                      // auto calibration whose grid is no longer under the window
    private PulseCheck _lastPulse = PulseCheck.None;
    private string? _lastPulseWarning;
    private TracePoints? _trace;              // from the most recent capture that asked for beats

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
    internal bool IsDetecting => _detecting;
    internal bool CalibrationStale => _stale;
    internal PulseCheck LastPulse => _lastPulse;
    internal string? CurrentPulseWarning => _lastPulseWarning;
    internal ContextMenu? OpenMenu { get; private set; }
    internal void OpenCaliperMenu(Caliper c) => ShowCaliperMenu(c);

    public OverlayWindow(AppSettings settings, bool persistSettings)
    {
        _settings = settings;
        _persistSettings = persistSettings;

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
            if (!_settings.WatchZoom || !_excludedFromCapture || _layer.IsDragging || !IsVisible || WindowState != WindowState.Normal) return;
            // Nothing has changed for a while (about 30 s): check a third as often until something does.
            if (_unchangedStreak >= 20 && ++_pollTick % 3 != 0) return;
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
        left.Children.Add(ToolButton("QTc", "QTc: places RR and QT calipers on the trace, with live readout (Q)", () => _ = MeasureAsync(false)));
        left.Children.Add(ToolButton("Intervals", "PR, QRS, QT and RR calipers placed on the trace (I)", () => _ = MeasureAsync(true)));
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
        if (source?.CompositionTarget is { } target) target.RenderMode = RenderMode.SoftwareOnly;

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
}
