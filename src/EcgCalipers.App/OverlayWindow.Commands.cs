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
        if (rr is null && qt is null) _qtc.Visibility = Visibility.Collapsed;
        else
        {
            _qtc.Visibility = Visibility.Visible;
            string? why = _stale ? "Grid lost: press R, or K"
                        : rr is null ? "RR caliper deleted (Q twice to restore)"
                        : qt is null ? "QT caliper deleted (Q twice to restore)"
                        : !_cal.HasTime ? "Not calibrated" : null;
            _qtc.Update(why is null ? QtcReadout.From(rr, qt, _cal) : null, _settings.Formula, why);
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
