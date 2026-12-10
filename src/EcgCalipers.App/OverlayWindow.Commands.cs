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

// Caliper commands, readouts, keyboard shortcuts and the settings menu.
public sealed partial class OverlayWindow
{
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
    private Caliper? PR => _layer.Calipers.FirstOrDefault(c => c.Role == CaliperRole.PR);
    private Caliper? QRS => _layer.Calipers.FirstOrDefault(c => c.Role == CaliperRole.QRS);

    /// <summary>
    /// The first caliper of a session: placed on an RR interval of the trace when beats can be read,
    /// otherwise in the middle of the window. It is a plain caliper; nothing snaps while dragging.
    /// </summary>
    private void AddFirstCaliper()
    {
        if (_trace is { } t && t.Beats.Count >= 2 && PickBeat(t) is int i and >= 1)
        {
            _layer.Add(new Caliper
            {
                Kind = CaliperKind.Time, Bar1 = t.Beats[i - 1].R, Bar2 = t.Beats[i].R,
                Cross = ClampY(t.BaselineY + Math.Max(1.3 * LargeBoxPointsY, 30)),
            });
            _layer.Focus();
        }
        else AddTimeCaliper();
    }

    private int? PickBeat(TracePoints t)
    {
        int i = new TraceAnalysis(t.BaselineY, 0, 0, t.Beats, t.MedianRr).PickBeat(_layer.ActualWidth / 2);
        return i >= 1 ? i : null;
    }

    private double ClampY(double y) => Math.Clamp(y, 14, Math.Max(14, _layer.ActualHeight - 14));

    /// <summary>Takes a fresh look at the trace under the window and returns the beats on it (or null).</summary>
    private async Task<TracePoints?> FreshTraceAsync()
    {
        for (int i = 0; i < 80 && _detecting; i++) await Task.Delay(25);
        _trace = null;
        await DetectAsync(DetectReason.Refresh);
        return _trace;
    }

    private bool _measuring;

    /// <summary>
    /// Q (full = false): clear the screen and place an RR and a QT caliper on the trace.
    /// I (full = true): also PR and QRS. Pressing the same key again removes them.
    /// Placed calipers are starting positions for the reader to check and nudge; nothing snaps afterwards.
    /// </summary>
    internal async Task MeasureAsync(bool full)
    {
        if (_measuring) return;
        _measuring = true;
        try
        {
            bool active = _layer.Calipers.Any(c => c.Role != CaliperRole.Plain);
            bool activeFull = PR is not null || QRS is not null;
            foreach (var c in _layer.Calipers.ToList()) _layer.Remove(c);
            if (active && activeFull == full) { UpdateReadouts(); return; } // same key again: just clear

            double box = LargeBoxPoints, boxY = LargeBoxPointsY, w = _layer.ActualWidth, h = _layer.ActualHeight;
            double msToPts = _cal.HasTime ? 1 / _cal.MsPerUnit : box / 200;
            var trace = _cal.HasTime && !_stale ? await FreshTraceAsync() : null;
            var notes = new List<string>();

            double rr1, rr2, onset, qrsEnd, tEnd, pOnset, baseY;
            if (trace is not null && !_stale && PickBeat(trace) is int i)
            {
                var b = trace.Beats[i];
                rr1 = trace.Beats[i - 1].R; rr2 = b.R; onset = b.QrsOnset; qrsEnd = b.QrsEnd; baseY = trace.BaselineY;
                if (b.TEnd is { } te) tEnd = te; else { tEnd = onset + 400 * msToPts; notes.Add("T-wave end not found: QT is at a default"); }
                if (b.POnset is { } po) pOnset = po; else { pOnset = onset - 160 * msToPts; if (full) notes.Add("P wave not found: PR is at a default"); }
            }
            else
            {
                // No beats found (or not calibrated): sensible defaults in the middle of the window.
                double x0 = Math.Max(20 + 160 * msToPts, w * 0.3);
                rr1 = x0 - 800 * msToPts + 20 * msToPts; rr2 = x0 + 20 * msToPts;
                if (rr1 < 10) { rr1 = x0; rr2 = x0 + 800 * msToPts; }
                onset = x0; qrsEnd = x0 + 90 * msToPts; tEnd = x0 + 400 * msToPts; pOnset = x0 - 160 * msToPts; baseY = h * 0.5;
                notes.Add(!_cal.HasTime ? "Not calibrated yet: press R to detect the grid, or K to calibrate manually"
                        : _stale ? "Grid lost: calipers are at default positions"
                        : "Couldn't find beats under the window: calipers are at default positions");
            }

            // Crossbars at different heights so the labels don't sit on top of each other.
            double level = Math.Max(0.9 * boxY, 24);
            if (full)
            {
                _layer.Add(new Caliper { Role = CaliperRole.PR, Bar1 = pOnset, Bar2 = onset, Cross = ClampY(baseY + 2.4 * level) });
                _layer.Add(new Caliper { Role = CaliperRole.QRS, Bar1 = onset, Bar2 = qrsEnd, Cross = ClampY(baseY + 1.4 * level) });
            }
            _layer.Add(new Caliper { Role = CaliperRole.QT, Bar1 = onset, Bar2 = tEnd, Cross = ClampY(baseY + (full ? 3.4 : 1.6) * level) });
            _layer.Add(new Caliper { Role = CaliperRole.RR, Bar1 = rr1, Bar2 = rr2, Cross = ClampY(baseY - Math.Max(2.4 * boxY, 54)) });
            _layer.Focus();
            UpdateReadouts();
            ShowBanner(notes.Count > 0 ? string.Join(". ", notes) + "."
                : "Calipers placed on the trace. These are starting positions: check each one and nudge it.", notes.Count > 0 ? 9 : 5);
        }
        finally { _measuring = false; }
    }

    /// <summary>P: copies a picture of the tracing with the calipers on it (the overlay is normally hidden from screenshots).</summary>
    private async Task CopyPictureAsync()
    {
        for (int i = 0; i < 80 && _detecting; i++) await Task.Delay(25);
        if (_detecting) return;
        _detecting = true; // keep the zoom check from capturing while the overlay is visible to capture
        bool wasExcluded = _excludedFromCapture;
        try
        {
            _banner.Visibility = Visibility.Collapsed;
            if (wasExcluded) SetCaptureExclusion(false);
            await Task.Delay(250); // let the compositor show the overlay to capture
            var dpi = VisualTreeHelper.GetDpi(this);
            var origin = _layer.PointToScreen(new Point(0, 0));
            int w = (int)Math.Round(_layer.ActualWidth * dpi.DpiScaleX), h = (int)Math.Round(_layer.ActualHeight * dpi.DpiScaleY);
            var shot = await Task.Run(() => ScreenCapture.Capture((int)Math.Round(origin.X), (int)Math.Round(origin.Y), w, h));
            if (shot is null) { ShowBanner("Couldn't capture the picture."); return; }
            var bmp = BitmapSource.Create(shot.Width, shot.Height, 96, 96, PixelFormats.Bgr32, null, shot.Bgra, shot.Stride);
            bmp.Freeze();
            LastPicture = shot;
            try
            {
                Clipboard.SetImage(bmp);
                ShowBanner("Picture with calipers copied: paste it anywhere. It may contain patient details.", 6);
            }
            catch (System.Runtime.InteropServices.COMException) { ShowBanner("Clipboard busy; try again."); }
        }
        finally
        {
            if (wasExcluded) SetCaptureExclusion(true);
            _detecting = false;
        }
    }

    internal ScreenCapture.Frame? LastPicture { get; private set; }
    internal Task CopyPictureForTestAsync() => CopyPictureAsync();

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
            _stale = false;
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
        if (_stale)
        {
            ShowBanner("Not copied: the grid is no longer under the window, so readings are unverified. Press R, or K to calibrate manually.");
            return;
        }
        string? text = null;
        if (RR is not null && QT is not null && QtcReadout.From(RR, QT, _cal, PR, QRS) is { } r)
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
        // The capture buffer is reused by the next check, so only read it while none is running.
        if (_detecting) { ShowBanner("Busy measuring; try again in a moment."); return; }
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
        _layer.Unverified = _stale;

        var rr = RR; var qt = QT;
        if (rr is null && qt is null && PR is null && QRS is null) _qtc.Visibility = Visibility.Collapsed;
        else
        {
            _qtc.Visibility = Visibility.Visible;
            string? why = _stale ? "Grid lost: press R, or K"
                        : rr is null ? "RR caliper deleted (press Q or I to replace)"
                        : qt is null ? "QT caliper deleted (press Q or I to replace)"
                        : !_cal.HasTime ? "Not calibrated" : null;
            _qtc.Update(why is null ? QtcReadout.From(rr, qt, _cal, PR, QRS) : null, _settings.Formula, why);
        }

        // Cross-check against the standardisation pulse; say so once per new warning.
        string? pulseWarning = PulseWarning();
        if (pulseWarning is not null && pulseWarning != _lastPulseWarning)
            ShowBanner($"Check the paper settings: the {pulseWarning}, but ⚙ is set to " +
                       $"{_settings.SpeedMmPerSec:0} mm/s and {_settings.GainMmPerMv:0} mm/mV. Readings follow the ⚙ settings.", 12);
        _lastPulseWarning = pulseWarning;

        string paper = $"{_settings.SpeedMmPerSec:0} mm/s, {_settings.GainMmPerMv:0} mm/mV";
        bool pulseAgrees = pulseWarning is null && !_stale && _lastPulse.Count > 0
            && _lastPulse.SpeedMmPerSec is not null && _lastPulse.GainMmPerMv is not null && _cal.TimeSource == CalibrationSource.Auto;
        string text;
        if (_stale) text = "⚠ Grid lost: readings unverified. Press R to retry or K to calibrate manually";
        else if (pulseWarning is not null) text = $"⚠ {char.ToUpper(pulseWarning[0])}{pulseWarning[1..]}   ·   set to {paper}";
        else
        {
            string state = _cal.TimeSource switch
            {
                CalibrationSource.Auto => _layer.GridLocked ? "  ✓ grid locked" : "",
                CalibrationSource.Manual => "",
                _ => "  · press R to detect or K to calibrate",
            };
            text = $"{_cal.Describe()}{state}   ·   {paper}{(pulseAgrees ? " ✓ pulse" : "")}";
        }
        if (_status.Text != text) _status.Text = text;
        var brush = _cal.HasTime && !_stale && pulseWarning is null ? StatusOk : StatusWarn;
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
            case Key.Q: _ = MeasureAsync(false); break;
            case Key.I: _ = MeasureAsync(true); break;
            case Key.P: _ = CopyPictureAsync(); break;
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
            "Q            QTc: clears the screen, places RR + QT calipers on the trace (Q again removes)\n" +
            "I            Intervals: places PR, QRS, QT and RR calipers on the trace (I again removes)\n" +
            "             Placed calipers are starting positions: check each one and nudge it\n" +
            "P            copy a picture of the tracing with the calipers on it\n" +
            "1–9          beats spanned by the RR (or selected) caliper; shows the mean\n" +
            "M            march out the selected caliper\n" +
            "C, Ctrl+C    copy the measurements (or the selected one)\n" +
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
        OpenMenu = menu;
        menu.IsOpen = true;
    }

    private MenuItem Check(string header, bool isChecked, Action onClick)
    {
        var item = new MenuItem { Header = header, IsCheckable = true, IsChecked = isChecked };
        item.Click += (_, _) =>
        {
            onClick();
            if (_persistSettings) _settings.Save(); // don't wait for a clean exit
        };
        return item;
    }

    private void PaperChanged()
    {
        _lastPulseWarning = null; // re-evaluate against the new settings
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
