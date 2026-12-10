using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using EcgCalipers.Core;

namespace EcgCalipers.App;

/// <summary>
/// EcgCalipers.exe --selftest [seconds] [folder]
///
/// Opens a synthetic MUSE-style ECG (dotted fine grid), puts the overlay over it and works it hard:
/// fast zoom checks, continuous caliper dragging, the tracing scrolling under it, and one zoom change.
/// Checks calibration accuracy, see-through drawing, that the overlay stays out of its own captures,
/// recalibration after the zoom change, UI responsiveness, and memory / GDI handle stability.
/// Writes report.txt, metrics.csv and screenshots to the folder. Exit code 0 means every check passed.
/// </summary>
internal sealed class SelfTest
{
    public static SelfTest? Current { get; private set; }

    private const int PatternW = 1000, PatternH = 720;
    private static readonly GridSpec Spec = GridSpec.MuseDotted;

    private readonly Application _app;
    private readonly OverlayWindow _overlay;
    private readonly int _seconds;
    private readonly string _dir;
    private readonly List<string> _failures = new();
    private readonly List<string> _passes = new();
    private readonly StringBuilder _csv = new("seconds,private_mb,working_set_mb,managed_mb,gdi,user,handles,detections,skipped_unchanged,detect_ms,confidence,pts_per_1000ms,max_ui_delay_ms\n");

    private Window? _patternWindow;
    private Image? _patternImage;
    private double _scale = 1;        // display scaling (physical px per DIP)
    private double _box;              // current large box in physical px
    private byte[]? _patternPixels;
    private int _patternShift;

    public SelfTest(Application app, OverlayWindow overlay, int seconds, string dir)
    {
        _app = app;
        _overlay = overlay;
        _seconds = Math.Max(20, seconds);
        _dir = Path.GetFullPath(dir);
        Directory.CreateDirectory(_dir);
        Current = this;
    }

    public void Start()
    {
        _overlay.PollInterval = TimeSpan.FromMilliseconds(250); // 6x the normal rate, to stress it
        _patternWindow = new Window
        {
            Title = "Self-test ECG",
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = 0,
            Top = 0,
            SizeToContent = SizeToContent.WidthAndHeight,
            Background = Brushes.White,
        };
        _patternImage = new Image { Stretch = Stretch.None };
        _patternWindow.Content = _patternImage;
        _patternWindow.SourceInitialized += (_, _) =>
        {
            _scale = VisualTreeHelper.GetDpi(_patternWindow).DpiScaleX;
            ShowPattern(23.7);
        };
        _patternWindow.Show();

        _overlay.ContentRendered += async (_, _) =>
        {
            try { await RunAsync(); }
            catch (Exception ex) { Fail("self-test crashed: " + ex); }
            finally { Finish(); }
        };
    }

    public void Fail(string message) => _failures.Add(message);

    private void Check(bool ok, string what)
    {
        if (ok) _passes.Add(what); else _failures.Add(what);
    }

    /// <summary>Renders the test ECG at a given large-box size in physical pixels (a "zoom level").</summary>
    private readonly Dictionary<(double box, int shift, double pulse), (byte[] pixels, BitmapSource bmp)> _patterns = new();
    private double _pulseWidth = 1; // standardisation pulse width in large boxes (1 = 25 mm/s)

    private void ShowPattern(double box)
    {
        _box = box;
        if (!_patterns.TryGetValue((box, _patternShift, _pulseWidth), out var p))
        {
            var pixels = TestPattern.Render(PatternW, PatternH, box, 7.3 + _patternShift, 4.1, Spec, new Random(5),
                pulseWidthBoxes: _pulseWidth, pulseHeightBoxes: 2, pulseX: 200);
            var bmp = BitmapSource.Create(PatternW, PatternH, 96 * _scale, 96 * _scale, PixelFormats.Bgr32, null, pixels, PatternW * 4);
            bmp.Freeze();
            p = _patterns[(box, _patternShift, _pulseWidth)] = (pixels, bmp);
        }
        _patternPixels = p.pixels;
        _patternImage!.Source = p.bmp;
    }

    /// <summary>Renders every pattern the run will need up front, so the timing checks measure the app, not the test.</summary>
    private void PrerenderPatterns()
    {
        int keep = _patternShift;
        double keepBox = _box;
        foreach (double box in new[] { keepBox, keepBox * 1.25 })
            foreach (int shift in new[] { 0, 3, 6 })
            {
                _patternShift = shift;
                ShowPattern(box);
            }
        _patternShift = keep;
        ShowPattern(keepBox);
    }

    private double ExpectedPts => 5 * _box / _scale;

    private async Task RunAsync()
    {
        Log($"Display scaling {_scale:0.##}, excluded from capture: {_overlay.ExcludedFromCapture}");
        PrerenderPatterns();
        await Task.Delay(1200);
        await _overlay.RedetectAsync();
        await WaitUntil(() => _overlay.CurrentCalibration.HasTime, TimeSpan.FromSeconds(15));

        // 1. Calibration accuracy on the dotted MUSE-style grid.
        var cal = _overlay.CurrentCalibration;
        double err = cal.HasTime ? (cal.UnitsPer1000Ms - ExpectedPts) / ExpectedPts * 100 : double.NaN;
        Check(cal.HasTime && Math.Abs(err) < 1,
            $"Calibration: {cal.UnitsPer1000Ms:0.0} pts = 1000 msec, expected {ExpectedPts:0.0} (error {err:+0.00;-0.00}%)");

        // 2. The detector's own capture must not contain the overlay.
        await Task.Delay(700);
        await WaitUntil(() => !_overlay.IsDetecting, TimeSpan.FromSeconds(5)); // the capture buffer is reused between checks
        if (_overlay.LastFrame is { } frame)
        {
            Save(frame.Bgra, frame.Width, frame.Height, "detector_view.png");
            int blue = CountCaliperBlue(frame.Bgra);
            Check(blue < 20, $"Overlay excluded from its own screen capture ({blue} caliper-coloured pixels in detector view)");
        }
        else Fail("No detector frame captured");

        // 3. See-through: with exclusion lifted, a screenshot should show the calipers AND the tracing through the window.
        await CheckSeeThroughAsync();

        // 4. Caliper commands: Q clears other calipers; the right-click menu marches out and deletes.
        Check(_overlay.Icon is not null, "Window icon loaded");
        // The first caliper should have landed on an RR interval of the test trace (800 msec).
        var first = _overlay.Layer.Calipers.FirstOrDefault();
        double firstMs = first?.IntervalMs(_overlay.CurrentCalibration) ?? double.NaN;
        Check(first is { Role: CaliperRole.Plain } && Math.Abs(firstMs - 800) < 24, $"First caliper placed on an RR interval ({firstMs:0} msec, expected 800)");

        _overlay.AddTimeCaliper();
        _overlay.AddTimeCaliper();
        await _overlay.MeasureAsync(false);
        {
            var c0 = _overlay.CurrentCalibration;
            double rrMs = _overlay.Layer.Calipers.FirstOrDefault(c => c.Role == CaliperRole.RR)?.IntervalMs(c0) ?? double.NaN;
            double qtMs = _overlay.Layer.Calipers.FirstOrDefault(c => c.Role == CaliperRole.QT)?.IntervalMs(c0) ?? double.NaN;
            Check(Math.Abs(rrMs - 800) < 24 && Math.Abs(qtMs - 400) < 45, $"Q places RR and QT on the trace (RR {rrMs:0}, expected 800; QT {qtMs:0}, expected 400)");
        }
        var roles = _overlay.Layer.Calipers.Select(c => c.Role).OrderBy(r => r).ToList();
        Check(roles.SequenceEqual(new[] { CaliperRole.RR, CaliperRole.QT }), $"Q clears other calipers (left: {string.Join(", ", roles)})");
        var qt = _overlay.Layer.Calipers.FirstOrDefault(c => c.Role == CaliperRole.QT);
        if (qt is not null)
        {
            var items = _overlay.BuildCaliperMenu(qt).Items.OfType<MenuItem>().ToList();
            var march = items.FirstOrDefault(i => i.Header as string == "March out");
            var delete = items.FirstOrDefault(i => i.Header as string == "Delete");
            march?.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, march));
            bool marched = qt.MarchOut;
            delete?.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, delete));
            Check(marched && !_overlay.Layer.Calipers.Contains(qt), $"Right-click menu: march out ({marched}) and delete ({!_overlay.Layer.Calipers.Contains(qt)})");
        }
        await _overlay.MeasureAsync(false);
        Check(_overlay.Layer.Calipers.Count == 0, $"Q again removes the QTc calipers ({_overlay.Layer.Calipers.Count} left)");

        // Full interval set (I): the test trace has PR 160, QRS 40, QT 400, RR 800 msec.
        await _overlay.MeasureAsync(true);
        {
            var c0 = _overlay.CurrentCalibration;
            double Ms(CaliperRole role) => _overlay.Layer.Calipers.FirstOrDefault(c => c.Role == role)?.IntervalMs(c0) ?? double.NaN;
            double rrMs = Ms(CaliperRole.RR), prMs = Ms(CaliperRole.PR), qrsMs = Ms(CaliperRole.QRS), qtMs = Ms(CaliperRole.QT);
            Check(_overlay.Layer.Calipers.Count == 4 && Math.Abs(rrMs - 800) < 24 && Math.Abs(prMs - 160) < 45 && qrsMs > 15 && qrsMs < 110 && Math.Abs(qtMs - 400) < 45,
                $"I places the interval set (RR {rrMs:0}/800, PR {prMs:0}/160, QRS {qrsMs:0}/40, QT {qtMs:0}/400)");
        }
        await _overlay.MeasureAsync(true);
        Check(_overlay.Layer.Calipers.Count == 0, "I again removes the interval calipers");
        _overlay.AddTimeCaliper();

        // 4a. Safety checks: speed/gain cross-check from the standardisation pulse, and loss of the grid.
        await CheckSafetyAsync();

        // 4b. The real toolbar Settings button and both menus, opened and clicked as a user would.
        await CheckMenusAsync();

        // The picture key: calipers visible in the copied picture, then hidden from capture again.
        await _overlay.CopyPictureForTestAsync();
        int inPicture = _overlay.LastPicture is { } pic ? CountCaliperBlue(pic.Bgra) : -1;
        Check(inPicture > 100 && _overlay.ExcludedFromCapture, $"Picture with calipers ({inPicture} caliper-coloured pixels), overlay hidden from capture again afterwards");

        // 4c. Move and resize the overlay hard, as a user does when fitting it over a tracing.
        await CheckMoveResizeAsync();

        // 5. Stress: drag calipers continuously, scroll the tracing, change zoom once, watch memory/handles/responsiveness.
        var caliper = _overlay.Layer.Calipers.FirstOrDefault();
        double baseSpan = caliper?.Span ?? 0;
        var clock = Stopwatch.StartNew();
        double nextSample = 0, nextScroll = 2, zoomAt = -1, recalAfter = -1, maxDelay = 0, maxDelayAfterWarmup = 0;
        double? privateAtQuarter = null;
        int gdiAtQuarter = -1;
        using var proc = Process.GetCurrentProcess();

        while (clock.Elapsed.TotalSeconds < _seconds)
        {
            var before = clock.Elapsed.TotalMilliseconds;
            await Task.Delay(50);
            double delay = clock.Elapsed.TotalMilliseconds - before - 50;
            maxDelay = Math.Max(maxDelay, delay);
            double t = clock.Elapsed.TotalSeconds;
            if (t > 5) maxDelayAfterWarmup = Math.Max(maxDelayAfterWarmup, delay);

            if (caliper is not null)
            {
                caliper.Bar2 = caliper.Bar1 + baseSpan + 25 * Math.Sin(t * 3);
                caliper.Cross += Math.Sin(t * 5) * 0.5;
                _overlay.Layer.RaiseChanged();
            }

            if (t >= nextScroll && zoomAt < 0) // scroll the tracing a little so detection really re-runs
            {
                nextScroll += 2;
                _patternShift = (_patternShift + 3) % 9;
                ShowPattern(_box);
            }

            if (zoomAt < 0 && t >= 0.4 * _seconds)
            {
                zoomAt = t;
                ShowPattern(_box * 1.25);
                Log($"Zoom changed at {t:0.0}s: large box now {_box:0.00} px");
            }
            if (zoomAt >= 0 && recalAfter < 0 && _overlay.CurrentCalibration.HasTime
                && Math.Abs(_overlay.CurrentCalibration.UnitsPer1000Ms - ExpectedPts) / ExpectedPts < 0.01)
                recalAfter = t - zoomAt;

            if (t >= nextSample)
            {
                nextSample += 1;
                proc.Refresh();
                uint gdi = NativeMethods.GetGuiResources(proc.Handle, NativeMethods.GR_GDIOBJECTS);
                uint user = NativeMethods.GetGuiResources(proc.Handle, NativeMethods.GR_USEROBJECTS);
                double privateMb = proc.PrivateMemorySize64 / 1048576.0;
                if (privateAtQuarter is null && t >= 0.25 * _seconds) { privateAtQuarter = privateMb; gdiAtQuarter = (int)gdi; }
                var r = _overlay.LastResult;
                _csv.Append(string.Create(CultureInfo.InvariantCulture,
                    $"{t:0},{privateMb:0.0},{proc.WorkingSet64 / 1048576.0:0.0},{GC.GetTotalMemory(false) / 1048576.0:0.0},{gdi},{user},{proc.HandleCount}," +
                    $"{_overlay.Detections},{_overlay.SkippedUnchanged},{_overlay.LastDetectMs:0.0},{r?.Confidence ?? 0:0.00}," +
                    $"{_overlay.CurrentCalibration.UnitsPer1000Ms:0.00},{maxDelay:0}\n"));
                maxDelay = 0;
            }
        }

        // 6. Results of the stress run.
        Check(recalAfter >= 0 && recalAfter < 5,
            recalAfter >= 0 ? $"Recalibrated after zoom change in {recalAfter:0.0} s (now {_overlay.CurrentCalibration.UnitsPer1000Ms:0.0}, expected {ExpectedPts:0.0})"
                            : $"Did not recalibrate after zoom change (shows {_overlay.CurrentCalibration.UnitsPer1000Ms:0.0}, expected {ExpectedPts:0.0})");

        proc.Refresh();
        double privateEnd = proc.PrivateMemorySize64 / 1048576.0;
        int gdiEnd = (int)NativeMethods.GetGuiResources(proc.Handle, NativeMethods.GR_GDIOBJECTS);
        double growth = privateEnd - (privateAtQuarter ?? privateEnd);
        Check(growth < 60, $"Memory stable: private bytes {privateAtQuarter:0} MB → {privateEnd:0} MB (growth {growth:+0;-0} MB)");
        Check(gdiAtQuarter < 0 || gdiEnd - gdiAtQuarter < 25, $"GDI handles stable: {gdiAtQuarter} → {gdiEnd}");
        Check(maxDelayAfterWarmup < 1000, $"UI stayed responsive: worst stall {maxDelayAfterWarmup:0} ms during dragging (limit 1000)");
        Log($"Detections run: {_overlay.Detections}, skipped as unchanged: {_overlay.SkippedUnchanged}, last detection took {_overlay.LastDetectMs:0} ms");
    }

    private async Task CheckSafetyAsync()
    {
        var pulse = _overlay.LastPulse;
        Check(pulse.Count > 0 && pulse.SpeedMmPerSec == 25 && pulse.GainMmPerMv == 10 && _overlay.CurrentPulseWarning is null,
            $"Standardisation pulse read as {pulse.SpeedMmPerSec?.ToString() ?? "?"} mm/s, {pulse.GainMmPerMv?.ToString() ?? "?"} mm/mV ({pulse.Count} seen), no warning");

        // A tracing recorded at 50 mm/s (pulse twice as wide) must raise a warning...
        _pulseWidth = 2;
        ShowPattern(_box);
        await WaitUntil(() => _overlay.CurrentPulseWarning is not null, TimeSpan.FromSeconds(5));
        Check(_overlay.CurrentPulseWarning?.Contains("50 mm/s") == true, $"50 mm/s tracing raises a warning (\"{_overlay.CurrentPulseWarning ?? "none"}\")");
        // ...and clear again on a standard tracing.
        _pulseWidth = 1;
        ShowPattern(_box);
        await WaitUntil(() => _overlay.CurrentPulseWarning is null, TimeSpan.FromSeconds(5));
        Check(_overlay.CurrentPulseWarning is null, "Warning clears on a standard tracing");

        // Grid disappears under the window (blank page): readings must be flagged, then recover.
        var blank = BitmapSource.Create(PatternW, PatternH, 96 * _scale, 96 * _scale, PixelFormats.Bgr32, null,
            Enumerable.Repeat((byte)255, PatternW * PatternH * 4).ToArray(), PatternW * 4);
        blank.Freeze();
        var shown = _patternImage!.Source;
        _patternImage.Source = blank;
        await WaitUntil(() => _overlay.CalibrationStale, TimeSpan.FromSeconds(5));
        Check(_overlay.CalibrationStale && _overlay.Layer.Unverified, "Grid lost: readings flagged as unverified");
        _patternImage.Source = shown;
        await WaitUntil(() => !_overlay.CalibrationStale, TimeSpan.FromSeconds(5));
        Check(!_overlay.CalibrationStale && !_overlay.Layer.Unverified, "Grid found again: flag cleared");
    }

    private async Task CheckMoveResizeAsync()
    {
        int failuresBefore = _failures.Count;
        double left = _overlay.Left, top = _overlay.Top, width = _overlay.Width, height = _overlay.Height;
        var rng = new Random(3);
        int steps = 0;
        try
        {
            // Many small steps, like dragging an edge or the toolbar.
            for (int i = 0; i < 240; i++, steps++)
            {
                _overlay.Width = 420 + 900 * (0.5 + 0.5 * Math.Sin(i * 0.11));
                _overlay.Height = 260 + 520 * (0.5 + 0.5 * Math.Cos(i * 0.07));
                _overlay.Left = 60 + 80 * Math.Sin(i * 0.05);
                _overlay.Top = 40 + 60 * Math.Cos(i * 0.09);
                await Task.Delay(12);
            }
            // Big jumps, including far larger than the screen and very small.
            for (int i = 0; i < 60; i++, steps++)
            {
                _overlay.Width = rng.Next(360, 3900);
                _overlay.Height = rng.Next(220, 2200);
                _overlay.Left = rng.Next(-200, 400);
                _overlay.Top = rng.Next(-50, 300);
                await Task.Delay(40);
            }
            for (int i = 0; i < 6; i++, steps++)
            {
                _overlay.WindowState = WindowState.Maximized; await Task.Delay(250);
                _overlay.WindowState = WindowState.Normal; await Task.Delay(250);
                _overlay.WindowState = WindowState.Minimized; await Task.Delay(250);
                _overlay.WindowState = WindowState.Normal; await Task.Delay(250);
            }
        }
        catch (Exception ex) { Fail("Move/resize: " + ex); }
        _overlay.Left = left; _overlay.Top = top; _overlay.Width = width; _overlay.Height = height;
        await Task.Delay(1500);
        await _overlay.RedetectAsync();
        await WaitUntil(() => _overlay.CurrentCalibration.HasTime && !_overlay.CalibrationStale, TimeSpan.FromSeconds(6));
        using var proc = Process.GetCurrentProcess();
        Check(_failures.Count == failuresBefore, $"Move, resize, maximise and minimise ({steps} steps) without errors; private memory now {proc.PrivateMemorySize64 >> 20} MB");
        Check(_overlay.CurrentCalibration.HasTime && !_overlay.CalibrationStale, "Calibration recovers after moving back");
    }

    private async Task CheckMenusAsync()
    {
        int failuresBefore = _failures.Count;
        try
        {
            var button = _overlay.SettingsButton;
            button?.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, button));
            await Task.Delay(600);
            var menu = _overlay.OpenMenu;
            Check(menu is { IsOpen: true }, "Settings menu opens from the toolbar button");
            if (menu is not null)
            {
                foreach (var item in menu.Items.OfType<MenuItem>())
                {
                    if (item.Items.Count > 0) // choice submenus: re-pick the current choice (leaves settings unchanged)
                    {
                        item.IsSubmenuOpen = true;
                        await Task.Delay(150);
                        foreach (var choice in item.Items.OfType<MenuItem>().Where(c => c.IsChecked))
                            choice.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, choice));
                        item.IsSubmenuOpen = false;
                    }
                    else if (item.IsCheckable) // toggles: twice, so they end where they started
                    {
                        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
                        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
                    }
                }
                menu.IsOpen = false;
            }

            var caliper = _overlay.Layer.Calipers.FirstOrDefault();
            if (caliper is not null)
            {
                _overlay.OpenCaliperMenu(caliper);
                await Task.Delay(400);
                Check(_overlay.OpenMenu is { IsOpen: true }, "Caliper right-click menu opens");
                if (_overlay.OpenMenu is { } m) m.IsOpen = false;
            }
            await Task.Delay(300);
        }
        catch (Exception ex) { Fail("Menus: " + ex); }
        Check(_failures.Count == failuresBefore, "Menus and settings items work without errors");
    }

    private async Task CheckSeeThroughAsync()
    {
        bool wasExcluded = _overlay.ExcludedFromCapture;
        _overlay.SetCaptureExclusion(false);
        await Task.Delay(400);
        int w = PatternW, h = PatternH; // the pattern is drawn 1:1 in physical pixels at the screen origin
        var shot = await Task.Run(() => ScreenCapture.Capture(0, 0, w, h));
        if (wasExcluded) _overlay.SetCaptureExclusion(true);
        if (shot is null) { Fail("Screenshot failed"); return; }
        Save(shot.Bgra, shot.Width, shot.Height, "screen_with_overlay.png");

        int blue = CountCaliperBlue(shot.Bgra);
        Check(blue > 200, $"Overlay visible on screen ({blue} caliper-coloured pixels)");

        // Compare the overlay's caliper area with the tracing underneath; skip calipers, labels, ticks and the banner.
        var origin = _overlay.Layer.PointToScreen(new Point(0, 0));
        int x0 = (int)origin.X + 14, y0 = (int)origin.Y + 14;
        int x1 = (int)(origin.X + _overlay.Layer.ActualWidth * _scale) - 14;
        int y1 = (int)(origin.Y + _overlay.Layer.ActualHeight * _scale) - 80;
        int samples = 0, match = 0, black = 0;
        for (int y = Math.Max(0, y0); y < Math.Min(h, y1); y += 3)
            for (int x = Math.Max(0, x0); x < Math.Min(w, x1); x += 3)
            {
                if (NearBlue(shot.Bgra, w, h, x, y, 6)) continue;
                int i = (y * w + x) * 4;
                samples++;
                int d = Math.Max(Math.Abs(shot.Bgra[i] - _patternPixels![i]),
                        Math.Max(Math.Abs(shot.Bgra[i + 1] - _patternPixels[i + 1]), Math.Abs(shot.Bgra[i + 2] - _patternPixels[i + 2])));
                if (d <= 40) match++;
                if (shot.Bgra[i] < 30 && shot.Bgra[i + 1] < 30 && shot.Bgra[i + 2] < 30) black++;
            }
        double pct = samples > 0 ? 100.0 * match / samples : 0;
        Check(samples > 1000 && pct >= 90,
            $"See-through: {pct:0.0}% of the overlay area shows the tracing underneath ({samples} samples, {100.0 * black / Math.Max(1, samples):0.0}% black)");
    }

    private static bool IsCaliperBlue(byte[] p, int i) =>
        p[i + 2] < 90 && Math.Abs(p[i + 1] - 0x65) < 50 && p[i] > 140; // #1565C0 and its anti-aliased edges

    private static int CountCaliperBlue(byte[] p)
    {
        int n = 0;
        for (int i = 0; i < p.Length; i += 4) if (IsCaliperBlue(p, i)) n++;
        return n;
    }

    private static bool NearBlue(byte[] p, int w, int h, int x, int y, int r)
    {
        for (int yy = Math.Max(0, y - r); yy <= Math.Min(h - 1, y + r); yy++)
            for (int xx = Math.Max(0, x - r); xx <= Math.Min(w - 1, x + r); xx++)
            {
                int i = (yy * w + xx) * 4;
                if (IsCaliperBlue(p, i)) return true;
                // label boxes and the toolbar: white or dark panels that aren't part of the grey tracing
                if (p[i] > 30 && p[i] < 70 && p[i + 1] > 40 && p[i + 1] < 60 && p[i + 2] > 30 && p[i + 2] < 50) return true;
            }
        return false;
    }

    private async Task WaitUntil(Func<bool> condition, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (!condition() && sw.Elapsed < timeout) await Task.Delay(100);
    }

    private void Save(byte[] bgra, int w, int h, string name)
    {
        try
        {
            var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr32, null, bgra, w * 4);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using var f = File.Create(Path.Combine(_dir, name));
            enc.Save(f);
        }
        catch (Exception ex) { Log($"Couldn't save {name}: {ex.Message}"); }
    }

    private readonly StringBuilder _log = new();
    private void Log(string s) => _log.AppendLine(s);

    private bool _finished;
    internal void FinishNow() => Finish();

    private void Finish()
    {
        if (_finished) return;
        _finished = true;
        var sb = new StringBuilder();
        sb.AppendLine($"ECG Calipers self-test: {(_failures.Count == 0 ? "PASSED" : "FAILED")}  ({_seconds} s)");
        sb.AppendLine(CrashLog.Describe());
        sb.AppendLine();
        foreach (var p in _passes) sb.AppendLine("PASS  " + p);
        foreach (var f in _failures) sb.AppendLine("FAIL  " + f);
        sb.AppendLine();
        sb.Append(_log);
        try
        {
            File.WriteAllText(Path.Combine(_dir, "report.txt"), sb.ToString());
            File.WriteAllText(Path.Combine(_dir, "metrics.csv"), _csv.ToString());
            if (File.Exists(CrashLog.PathName)) File.Copy(CrashLog.PathName, Path.Combine(_dir, "error.log"), true);
        }
        catch { }
        _app.Shutdown(_failures.Count == 0 ? 0 : 1);
    }
}
