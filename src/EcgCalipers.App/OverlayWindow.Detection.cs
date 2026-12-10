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

// Screen capture, grid detection and calibration for the overlay window.
public sealed partial class OverlayWindow
{
    private async Task DetectAsync(DetectReason reason)
    {
        if (!IsLoaded || WindowState == WindowState.Minimized) return;
        if (_layer.ActualWidth < 40 || _layer.ActualHeight < 40) return;
        if (_detecting)
        {
            // Don't drop a request made while a check is in flight (e.g. R pressed during a zoom check): run it next.
            if (reason != DetectReason.Poll && (_pending is null || reason == DetectReason.Explicit)) _pending = reason;
            return;
        }
        _detecting = true;
        try
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            // Per-monitor DPI aware, so PointToScreen gives physical pixels.
            var origin = _layer.PointToScreen(new Point(0, 0));
            int x = (int)Math.Round(origin.X), y = (int)Math.Round(origin.Y);
            int w = (int)Math.Round(_layer.ActualWidth * dpi.DpiScaleX);
            int h = (int)Math.Round(_layer.ActualHeight * dpi.DpiScaleY);

            // Beats are read only when calipers are about to be placed (it costs more than the grid check).
            bool wantBeats = reason is DetectReason.Startup or DetectReason.Refresh;
            var scale = new BeatScale(wantBeats, _settings.Paper.MsPerLargeBox,
                _cal.TimeSource == CalibrationSource.Manual ? LargeBoxPoints * dpi.DpiScaleX : 0,
                _cal.TimeSource == CalibrationSource.Manual ? LargeBoxPointsY * dpi.DpiScaleY : 0);
            var outcome = await CaptureAndDetectAsync(x, y, w, h, reason, scale);
            if (outcome.Unchanged) { _unchangedStreak++; return; } // nothing under the window changed
            _unchangedStreak = 0;
            if (outcome.Frame is null || outcome.Result is null)
            {
                if (reason is DetectReason.Startup or DetectReason.Explicit)
                    ShowBanner("Couldn't read the screen under the window. Calibrate manually: stretch a caliper over 5 large boxes and press K.");
                return;
            }
            LastFrame = outcome.Frame;
            _lastPulse = outcome.Pulse;
            if (wantBeats)
            {
                double offX = x - origin.X, offY = y - origin.Y;
                _trace = outcome.Trace is not { } t ? null : new TracePoints(
                    (t.BaselineY + offY) / dpi.DpiScaleY,
                    t.Beats.Select(b => new Beat(
                        (b.R + offX) / dpi.DpiScaleX, (b.QrsOnset + offX) / dpi.DpiScaleX, (b.QrsEnd + offX) / dpi.DpiScaleX,
                        b.POnset is { } po ? (po + offX) / dpi.DpiScaleX : null,
                        b.TEnd is { } te ? (te + offX) / dpi.DpiScaleX : null)).ToList(),
                    t.MedianRrPx / dpi.DpiScaleX);
            }
            // Offset between the rounded capture origin and the layer's true origin (physical pixels).
            ApplyDetection(outcome.Result, dpi, reason, x - origin.X, y - origin.Y);
        }
        finally
        {
            _detecting = false;
            if (_pending is { } next)
            {
                _pending = null;
                _ = Dispatcher.BeginInvoke(new Action(() => _ = DetectAsync(next)));
            }
        }
    }

    private readonly record struct Outcome(ScreenCapture.Frame? Frame, GridResult? Result, PulseCheck Pulse, bool Unchanged, TraceAnalysis? Trace = null);

    /// <summary>Whether to read beats, and the scale to use when the calibration is manual (pixels per large box).</summary>
    private readonly record struct BeatScale(bool Want, double MsPerLargeBox, double ManualBoxX, double ManualBoxY);

    /// <summary>Captures the screen under the overlay (without the overlay in it) and measures the grid, off the UI thread.</summary>
    private async Task<Outcome> CaptureAndDetectAsync(int x, int y, int w, int h, DetectReason reason, BeatScale beats)
    {
        bool skipIfUnchanged = reason == DetectReason.Poll;
        if (_excludedFromCapture)
            return await Task.Run(() => CaptureAndDetect(x, y, w, h, skipIfUnchanged, beats));

        if (_affinityWorks && SetCaptureExclusion(true))
        {
            // "Hide calipers from screenshots" is off: exclude only for the moment of capture.
            try
            {
                await Task.Delay(60); // let the compositor apply it
                return await Task.Run(() => CaptureAndDetect(x, y, w, h, skipIfUnchanged, beats));
            }
            finally { SetCaptureExclusion(false); }
        }

        // Older Windows without capture exclusion: hide our drawing briefly (never for the background check).
        if (reason == DetectReason.Poll) return new Outcome(null, null, PulseCheck.None, true);
        double opacity = _content.Opacity;
        _content.Opacity = 0;
        try
        {
            await Task.Delay(90);
            return await Task.Run(() => CaptureAndDetect(x, y, w, h, skipIfUnchanged, beats));
        }
        finally { _content.Opacity = opacity; }
    }

    /// <summary>Runs on a background thread; only one at a time (guarded by _detecting).</summary>
    private Outcome CaptureAndDetect(int x, int y, int w, int h, bool skipIfUnchanged, BeatScale beats)
    {
        // The background zoom check first reads four thin strips of the screen. Only if those changed
        // does it capture the whole area and measure again.
        ulong print = ScreenCapture.Fingerprint(x, y, w, h);
        if (skipIfUnchanged && print == _lastPrint && _lastResult is not null)
        {
            SkippedUnchanged++;
            return new Outcome(null, null, PulseCheck.None, true);
        }

        var frame = ScreenCapture.Capture(x, y, w, h, _captureBuffer);
        if (frame is null) return new Outcome(null, null, PulseCheck.None, false);
        _captureBuffer = frame.Bgra;
        _lastPrint = print;

        var sw = Stopwatch.StartNew();
        var result = GridDetector.Detect(frame.Bgra, frame.Width, frame.Height, frame.Stride);
        var pulse = result.IsConfident()
            ? _pulseDetector.Detect(frame.Bgra, frame.Width, frame.Height, frame.Stride, result)
            : PulseCheck.None;
        LastDetectMs = sw.Elapsed.TotalMilliseconds;
        Detections++;
        _lastResult = result;

        TraceAnalysis? trace = null;
        if (beats.Want)
        {
            // Scale from the grid when it was found; otherwise from a manual calibration.
            double bx = result.IsConfident() ? result.LargeBoxX : beats.ManualBoxX;
            double by = result.IsConfident() ? result.LargeBoxY : beats.ManualBoxY;
            if (bx > 0 && by > 0)
                trace = TraceAnalyzer.Analyze(frame.Bgra, frame.Width, frame.Height, frame.Stride, bx, by, beats.MsPerLargeBox, pulse);
        }
        return new Outcome(frame, result, pulse, false, trace);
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
                _stale = false;
                if (!_layer.Calipers.Any(c => c.Kind == CaliperKind.Time)) AddTimeCaliper();
                ShowBanner($"Couldn't lock on to the grid ({r.Message.TrimEnd('.')}). " +
                           "Stretch the caliper across 5 large boxes and press K to calibrate manually.", 12);
            }
            else if (_cal.TimeSource == CalibrationSource.Auto)
            {
                // The grid this calibration came from is no longer under the window. Keep the number, but
                // mark every reading as unverified until the grid is found again (or the user calibrates).
                _stale = true;
            }
            UpdateReadouts();
            return;
        }

        _stale = false;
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

        if (reason == DetectReason.Startup && _layer.Calipers.Count == 0) AddFirstCaliper();
        UpdateReadouts();
    }

    /// <summary>
    /// Compares the standardisation pulse (if one is in view) with the paper settings.
    /// Returns a warning such as "standardisation pulse suggests 50 mm/s", or null.
    /// Advisory only: it never changes the calibration.
    /// </summary>
    private string? PulseWarning()
    {
        var p = _lastPulse;
        if (p.Count == 0 || _stale) return null;
        var parts = new List<string>();
        if (_cal.TimeSource == CalibrationSource.Auto && p.SpeedMmPerSec is { } sp && sp != _settings.SpeedMmPerSec)
            parts.Add($"{sp:0} mm/s");
        if (_cal.AmpSource == CalibrationSource.Auto && p.GainMmPerMv is { } g && g != _settings.GainMmPerMv)
            parts.Add($"{g:0} mm/mV");
        return parts.Count == 0 ? null : "standardisation pulse suggests " + string.Join(" and ", parts);
    }
}
