using EcgCalipers.Core;

int passed = 0, failed = 0;
void Check(string name, bool ok, string detail = "")
{
    if (ok) passed++; else failed++;
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}{(detail.Length > 0 ? "  — " + detail : "")}");
}
bool Near(double a, double b, double tol) => Math.Abs(a - b) <= tol;

// ------------------------------------------------------------ QTc maths
// The worked example from the design: RR 850, QT 340.
var r = new QtcReadout(850, 1, 340);
Check("Bazett 369 for RR 850 / QT 340", Math.Round(r.Bazett) == 369, $"{r.Bazett:0.0}");
Check("Fridericia 359", Math.Round(r.Fridericia) == 359, $"{r.Fridericia:0.0}");
Check("Framingham 363", Math.Round(r.Framingham) == 363, $"{r.Framingham:0.0}");
Check("Hodges 359", Math.Round(r.Hodges) == 359, $"{r.Hodges:0.0}");
Check("HR 71", Math.Round(r.HeartRate) == 71, $"{r.HeartRate:0.0}");
Check("RR 1000 leaves QT unchanged (all formulas)",
    new[] { QtcFormula.Bazett, QtcFormula.Fridericia, QtcFormula.Framingham, QtcFormula.Hodges }
        .All(f => Near(Qtc.Compute(f, 400, 1000), 400, 1e-9)));
Check("Clipboard text", r.ToClipboardText(QtcFormula.Bazett) == "QT 340, RR 850, HR 71, QTcB 369 msec",
    r.ToClipboardText(QtcFormula.Bazett));
Check("Clipboard text with multi-beat RR",
    new QtcReadout(850, 3, 340).ToClipboardText(QtcFormula.Fridericia) == "QT 340, RR 850 (mean of 3), HR 71, QTcF 359 msec");

// ------------------------------------------------------------ calibration
var paper = new PaperSettings();
// The user's EP Calipers calibration: 147 pts = 1000 msec, i.e. 29.4 pts per large box.
var cal = Calibration.FromGrid(29.4, 29.4, paper);
Check("Auto calibration: 29.4 pts/box gives 147 pts = 1000 msec", Near(cal.UnitsPer1000Ms, 147, 1e-9), cal.Describe());
Check("Amplitude: two large boxes = 1 mV", Near(58.8 * cal.MvPerUnit, 1.0, 1e-9));
var cal50 = Calibration.FromGrid(29.4, 29.4, new PaperSettings(SpeedMmPerSec: 50));
Check("50 mm/s halves the time per box", Near(cal50.UnitsPer1000Ms, 294, 1e-9));
var manual = Calibration.None.WithManualTime(147, 1000, paper);
Check("Manual 147 pts = 1000 msec", Near(manual.MsPerUnit, 1000.0 / 147, 1e-12) && manual.TimeSource == CalibrationSource.Manual);
Check("Manual time derives amplitude from square grid", Near(58.8 * manual.MvPerUnit, 1.0, 1e-9));
Check("Describe()", cal.Describe() == "Auto: 147 pts = 1000 msec", cal.Describe());

// ------------------------------------------------------------ calipers
var rr = new Caliper { Role = CaliperRole.RR, Bar1 = 100, Bar2 = 100 + 0.85 * 147 };
var qt = new Caliper { Role = CaliperRole.QT, Bar1 = 300, Bar2 = 300 + 0.34 * 147 };
var live = QtcReadout.From(rr, qt, cal)!;
Check("Calipers feed QTc panel: Bazett 369", Math.Round(live.Bazett) == 369, $"RR {live.RrMs:0.0} QT {live.QtMs:0.0}");
rr.Bar2 = 100 + 3 * 0.85 * 147; rr.Beats = 3;
Check("RR over 3 beats gives mean 850", Near(rr.IntervalMs(cal), 850, 1e-9));
Check("RR label", rr.Label(cal) == "RR 850 ms (mean of 3) · 71 bpm", rr.Label(cal));
Check("Uncalibrated label in points", new Caliper { Bar1 = 0, Bar2 = 50 }.Label(Calibration.None) == "50.0 pts");
var amp = new Caliper { Kind = CaliperKind.Amplitude, Bar1 = 10, Bar2 = 10 + 58.8 };
Check("Amplitude label", amp.Label(cal) == "1.00 mV", amp.Label(cal));

// ------------------------------------------------------------ grid detector: synthetic grids
var rng = new Random(11);
var cases = new (string name, double box, GridSpec spec)[]
{
    ("pink, user's zoom (29.4 px)", 29.4, GridSpec.Pink),
    ("pink, 40.0 px", 40.0, GridSpec.Pink),
    ("pink, low zoom 12.7 px", 12.7, GridSpec.Pink),
    ("pink, zoomed in 88.33 px", 88.33, GridSpec.Pink),
    ("pink at 150% scaling 44.1 px", 44.1, GridSpec.Pink),
    ("green grid 33.3 px", 33.3, GridSpec.Green),
    ("grey grid on white 27.1 px", 27.1, GridSpec.Grey),
    ("heavy lines only (fine invisible) 31.7 px", 31.7, GridSpec.Pink with { FineVisible = false }),
    ("blurred + noisy 22.3 px", 22.3, GridSpec.Pink with { Blur = 1, Noise = 12 }),
    ("dark background, green grid 36.2 px", 36.2, GridSpec.DarkGreen),
    ("MUSE-style dotted fine grid 18.9 px", 18.9, GridSpec.MuseDotted),
    ("MUSE-style dotted fine grid 23.6 px (125%)", 23.6, GridSpec.MuseDotted),
    ("MUSE-style dotted fine grid 37.8 px (zoomed)", 37.8, GridSpec.MuseDotted),
};
foreach (var (name, box, spec) in cases)
{
    var img = TestPattern.Render(1400, 800, box, rng.NextDouble() * box, rng.NextDouble() * box, spec, rng);
    var res = GridDetector.Detect(img, 1400, 800, 1400 * 4);
    if (args.Contains("--verbose")) Console.WriteLine(GridDetectorDiagnostics.Explain(img, 1400, 800, 1400 * 4));
    double err = res.Found ? (res.LargeBoxX - box) / box * 100 : double.NaN;
    Check($"Synthetic {name}", res.IsConfident() && Math.Abs(err) < 1.0,
        $"found {res.LargeBoxX:0.000}/{res.LargeBoxY:0.000} px, error {err:+0.00;-0.00}%, conf {res.Confidence:0.00} ({res.Message})");
}

// Phase: tick marks must sit on the heavy lines.
{
    double box = 29.4, phx = 7.3, phy = 11.9;
    var img = TestPattern.Render(1200, 700, box, phx, phy, GridSpec.Pink, rng);
    var res = GridDetector.Detect(img, 1200, 700, 1200 * 4);
    double dx = Math.Abs(res.PhaseX - phx), dy = Math.Abs(res.PhaseY - phy);
    dx = Math.Min(dx, box - dx); dy = Math.Min(dy, box - dy);
    Check("Heavy-line phase within 0.5 px (tick marks land on lines)", dx < 0.5 && dy < 0.5, $"dx {dx:0.00}, dy {dy:0.00}");
}

// Standardisation pulse: a cross-check on paper speed and gain.
{
    var pulseCases = new (string name, GridSpec spec, double box, double pw, double ph, int count, double? speed, double? gain)[]
    {
        ("standard 25 mm/s, 10 mm/mV", GridSpec.Pink, 29.4, 1, 2, 3, 25, 10),
        ("50 mm/s", GridSpec.Pink, 29.4, 2, 2, 3, 50, 10),
        ("half gain 5 mm/mV", GridSpec.Grey, 27.1, 1, 1, 3, 25, 5),
        ("double gain 20 mm/mV", GridSpec.Pink, 23.6, 1, 4, 3, 25, 20),
        ("MUSE dotted grid, standard", GridSpec.MuseDotted, 23.7, 1, 2, 3, 25, 10),
        ("MUSE dotted grid, 50 mm/s", GridSpec.MuseDotted, 18.9, 2, 2, 3, 50, 10),
        ("no pulse in view", GridSpec.Pink, 29.4, 0, 2, 0, null, null),
        ("no pulse, dotted grid", GridSpec.MuseDotted, 23.7, 0, 2, 0, null, null),
    };
    var pd = new PulseDetector();
    foreach (var c in pulseCases)
    {
        var img = TestPattern.Render(1400, 800, c.box, 6.2, 9.4, c.spec, rng, pulseWidthBoxes: c.pw, pulseHeightBoxes: c.ph, pulseX: 60);
        var grid = GridDetector.Detect(img, 1400, 800, 1400 * 4);
        var pc = pd.Detect(img, 1400, 800, 1400 * 4, grid);
        Check($"Pulse check: {c.name}", pc.Count == c.count && pc.SpeedMmPerSec == c.speed && pc.GainMmPerMv == c.gain,
            $"{pc.Count} pulses, speed {pc.SpeedMmPerSec?.ToString() ?? "-"}, gain {pc.GainMmPerMv?.ToString() ?? "-"}");
    }
}

// Beat finder: starting positions for the calipers. The synthetic trace has RR 800, PR 160, QRS 40, QT 400 msec.
{
    var beatCases = new (string name, GridSpec spec, double box)[]
    {
        ("pink grid 29.4 px", GridSpec.Pink, 29.4), ("grey grid 23.6 px", GridSpec.Grey, 23.6),
        ("MUSE dotted 23.7 px", GridSpec.MuseDotted, 23.7), ("MUSE dotted 37.8 px", GridSpec.MuseDotted, 37.8),
        ("pink grid, small 18.9 px", GridSpec.Pink, 18.9),
    };
    foreach (var c in beatCases)
    {
        var img = TestPattern.Render(1400, 800, c.box, 6.2, 9.4, c.spec, rng, pulseWidthBoxes: 1, pulseX: 60);
        var grid = GridDetector.Detect(img, 1400, 800, 1400 * 4);
        var pulse = new PulseDetector().Detect(img, 1400, 800, 1400 * 4, grid);
        var ta = TraceAnalyzer.Analyze(img, 1400, 800, 1400 * 4, grid.LargeBoxX, grid.LargeBoxY, 200, pulse);
        double ms = 200 / c.box;
        int i = ta?.PickBeat(700) ?? -1;
        if (ta is null || i < 1) { Check($"Beat finder: {c.name}", false, "no beats"); continue; }
        var b = ta.Beats[i];
        double rrMs = (b.R - ta.Beats[i - 1].R) * ms, qrs = (b.QrsEnd - b.QrsOnset) * ms;
        double qtMs = b.TEnd is { } t ? (t - b.QrsOnset) * ms : double.NaN, prMs = b.POnset is { } p ? (b.QrsOnset - p) * ms : double.NaN;
        Check($"Beat finder: {c.name}", Math.Abs(rrMs - 800) < 16 && Math.Abs(qtMs - 400) < 40 && Math.Abs(prMs - 160) < 40 && qrs > 15 && qrs < 100,
            $"RR {rrMs:0} (800), PR {prMs:0} (160), QRS {qrs:0} (40), QT {qtMs:0} (400), {ta.Beats.Count} beats");
    }
    // Nothing to find: must return null, not invent beats.
    var blank = TestPattern.Render(900, 500, 29.4, 3, 3, GridSpec.Pink, rng, trace: false);
    Check("Beat finder: grid with no trace gives nothing", TraceAnalyzer.Analyze(blank, 900, 500, 3600, 29.4, 29.4, 200) is null);
}

// The detector must always finish quickly, whatever is under the window. (A loop that never ended on
// small grids once grew a list until the app ran out of memory.) Sweep many grid sizes, including
// far too small to measure, plus noise, and require every call to return within a few seconds.
{
    var specs = new[] { GridSpec.Pink, GridSpec.Grey, GridSpec.MuseDotted, GridSpec.Pink with { Blur = 1 }, GridSpec.Pink with { FineVisible = false } };
    int runs = 0, slow = 0; double worstMs = 0; string worst = "";
    var frng = new Random(99);
    for (double box = 3.0; box <= 60 && slow == 0; box += box < 16 ? 0.13 : 0.9)
        foreach (var spec in specs)
        {
            int w = 500 + frng.Next(0, 300), h = 300 + frng.Next(0, 200);
            var img = TestPattern.Render(w, h, box, frng.NextDouble() * box, frng.NextDouble() * box, spec, frng);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var task = Task.Run(() => GridDetector.Detect(img, w, h, w * 4));
            bool done = task.Wait(TimeSpan.FromSeconds(5));
            runs++;
            if (!done) { slow++; worst = $"box {box:0.00} px, {w}x{h}, spec #{Array.IndexOf(specs, spec)} did not finish"; break; }
            if (sw.Elapsed.TotalMilliseconds > worstMs) { worstMs = sw.Elapsed.TotalMilliseconds; worst = $"box {box:0.00} px"; }
        }
    Check("Detector always finishes (grid sizes 3 to 60 px, five styles)", slow == 0, $"{runs} images, slowest {worstMs:0} ms ({worst})");
    if (slow > 0) { Console.WriteLine("\nStopping: a detection is still running."); Environment.Exit(1); }
}

// No-grid images must be rejected rather than guessed.
{
    var white = Enumerable.Repeat((byte)255, 800 * 500 * 4).ToArray();
    Check("Blank white is rejected", !GridDetector.Detect(white, 800, 500, 3200).IsConfident());
    var noise = new byte[800 * 500 * 4];
    rng.NextBytes(noise);
    Check("Random noise is rejected", !GridDetector.Detect(noise, 800, 500, 3200).IsConfident());
    var tiny = TestPattern.Render(30, 30, 10, 0, 0, GridSpec.Pink, rng);
    Check("Tiny window is rejected", !GridDetector.Detect(tiny, 30, 30, 120).IsConfident());
}

// ------------------------------------------------------------ the user's own sample tracings
string? samples = FindUp("samples");
if (samples != null)
{
    foreach (var f in Directory.GetFiles(samples, "*.png").OrderBy(x => x))
    {
        var img = PngReader.Load(f);
        var res = GridDetector.Detect(img.Bgra, img.Width, img.Height, img.Stride);
        double expected = double.Parse(Path.GetFileNameWithoutExtension(f).Split('_')[^1], System.Globalization.CultureInfo.InvariantCulture);
        double pts = 5 * res.LargeBoxX;
        Check($"Sample {Path.GetFileName(f)}", res.IsConfident() && Math.Abs(pts - expected) / expected < 0.01,
            $"{pts:0.00} pts/1000 msec (expected {expected}), conf {res.Confidence:0.00}");
        var pc = new PulseDetector().Detect(img.Bgra, img.Width, img.Height, img.Stride, res);
        var ta = TraceAnalyzer.Analyze(img.Bgra, img.Width, img.Height, img.Stride, res.LargeBoxX, res.LargeBoxY, 200, pc);
        int bi = ta?.PickBeat(img.Width / 2.0) ?? -1;
        var rrs = ta is null ? Array.Empty<double>() : ta.Beats.Zip(ta.Beats.Skip(1), (p, q) => q.R - p.R).ToArray();
        Check($"Sample {Path.GetFileName(f)} beats", ta is not null && bi >= 1 && ta.Beats.Count >= 9 && ta.BaselineY > 0.75 * img.Height
            && rrs.All(v => Math.Abs(v - ta.MedianRrPx) < 0.15 * ta.MedianRrPx) && ta.Beats[bi].TEnd is not null,
            ta is null ? "none" : $"{ta.Beats.Count} beats on the rhythm strip, RR {ta.MedianRrPx * 200 / res.LargeBoxX:0} msec, all intervals regular");
        Check($"Sample {Path.GetFileName(f)} pulse", pc.Count == 0 || (pc.SpeedMmPerSec is null or 25 && pc.GainMmPerMv is null or 10),
            $"{pc.Count} pulses, speed {pc.SpeedMmPerSec?.ToString() ?? "-"}, gain {pc.GainMmPerMv?.ToString() ?? "-"}");
    }
}
else Console.WriteLine("(samples folder not found; skipped)");

Console.WriteLine($"\n{passed} passed, {failed} failed.");
return failed == 0 ? 0 : 1;

static string? FindUp(string dir)
{
    var d = new DirectoryInfo(AppContext.BaseDirectory);
    while (d != null)
    {
        var p = Path.Combine(d.FullName, dir);
        if (Directory.Exists(p)) return p;
        d = d.Parent;
    }
    return null;
}
