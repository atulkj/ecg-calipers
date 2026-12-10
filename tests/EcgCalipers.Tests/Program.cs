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
};
foreach (var (name, box, spec) in cases)
{
    var img = Synthetic.Render(1400, 800, box, rng.NextDouble() * box, rng.NextDouble() * box, spec, rng);
    var res = GridDetector.Detect(img, 1400, 800, 1400 * 4);
    if (args.Contains("--verbose")) Console.WriteLine(GridDetectorDiagnostics.Explain(img, 1400, 800, 1400 * 4));
    double err = res.Found ? (res.LargeBoxX - box) / box * 100 : double.NaN;
    Check($"Synthetic {name}", res.IsConfident() && Math.Abs(err) < 1.0,
        $"found {res.LargeBoxX:0.000}/{res.LargeBoxY:0.000} px, error {err:+0.00;-0.00}%, conf {res.Confidence:0.00} ({res.Message})");
}

// Phase: tick marks must sit on the heavy lines.
{
    double box = 29.4, phx = 7.3, phy = 11.9;
    var img = Synthetic.Render(1200, 700, box, phx, phy, GridSpec.Pink, rng);
    var res = GridDetector.Detect(img, 1200, 700, 1200 * 4);
    double dx = Math.Abs(res.PhaseX - phx), dy = Math.Abs(res.PhaseY - phy);
    dx = Math.Min(dx, box - dx); dy = Math.Min(dy, box - dy);
    Check("Heavy-line phase within 0.5 px (tick marks land on lines)", dx < 0.5 && dy < 0.5, $"dx {dx:0.00}, dy {dy:0.00}");
}

// No-grid images must be rejected rather than guessed.
{
    var white = Enumerable.Repeat((byte)255, 800 * 500 * 4).ToArray();
    Check("Blank white is rejected", !GridDetector.Detect(white, 800, 500, 3200).IsConfident());
    var noise = new byte[800 * 500 * 4];
    rng.NextBytes(noise);
    Check("Random noise is rejected", !GridDetector.Detect(noise, 800, 500, 3200).IsConfident());
    var tiny = Synthetic.Render(30, 30, 10, 0, 0, GridSpec.Pink, rng);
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

record GridSpec(
    (byte r, byte g, byte b) Paper, (byte r, byte g, byte b) Heavy, (byte r, byte g, byte b) Fine,
    double HeavyWidth = 1.2, double FineWidth = 0.8, bool FineVisible = true, int Blur = 0, int Noise = 0)
{
    public static GridSpec Pink => new((255, 255, 255), (255, 173, 173), (245, 222, 214));
    public static GridSpec Green => new((255, 255, 255), (60, 170, 80), (190, 230, 195));
    public static GridSpec Grey => new((255, 255, 255), (150, 150, 150), (210, 210, 210));
    public static GridSpec DarkGreen => new((10, 10, 10), (0, 150, 60), (0, 70, 30));
}

static class Synthetic
{
    /// <summary>Anti-aliased ECG grid with fractional spacing plus a black trace, as BGRA.</summary>
    public static byte[] Render(int w, int h, double box, double phx, double phy, GridSpec s, Random rng)
    {
        double[] ColAlpha(int len, double phase, out bool[] heavy)
        {
            var a = new double[len];
            heavy = new bool[len];
            double small = box / 5;
            for (int k = (int)Math.Floor(-phase / small) - 1; k * small + phase < len + 2; k++)
            {
                double c = phase + k * small;
                bool hv = ((k % 5) + 5) % 5 == 0;
                if (!hv && !s.FineVisible) continue;
                double half = (hv ? s.HeavyWidth : s.FineWidth) / 2;
                for (int x = (int)Math.Floor(c - half); x <= (int)Math.Ceiling(c + half); x++)
                {
                    if (x < 0 || x >= len) continue;
                    double cov = Math.Max(0, Math.Min(x + 1, c + half) - Math.Max(x, c - half));
                    double v = Math.Min(1, cov);
                    if (hv) { if (v > 0.05) heavy[x] = true; a[x] = Math.Max(a[x], v * 2); }
                    else a[x] = Math.Max(a[x], v);
                }
            }
            return a;
        }
        var ax = ColAlpha(w, phx, out var hx);
        var ay = ColAlpha(h, phy, out var hy);
        var img = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                // alpha > 1 encodes heavy line coverage
                double vx = ax[x], vy = ay[y];
                bool heavyX = vx > 1 || hx[x] && vx > 0.5, heavyY = vy > 1 || hy[y] && vy > 0.5;
                var col = s.Paper;
                double cov;
                (byte r, byte g, byte b) lineCol;
                if (vx >= 1 || vy >= 1 || heavyX || heavyY)
                {
                    lineCol = (heavyX || heavyY) ? s.Heavy : s.Fine;
                    cov = Math.Min(1, Math.Max(vx > 1 ? vx / 2 : vx, vy > 1 ? vy / 2 : vy));
                }
                else { lineCol = s.Fine; cov = Math.Max(vx, vy); }
                int i = (y * w + x) * 4;
                img[i + 2] = Mix(col.r, lineCol.r, cov);
                img[i + 1] = Mix(col.g, lineCol.g, cov);
                img[i + 0] = Mix(col.b, lineCol.b, cov);
                img[i + 3] = 255;
            }

        // ECG-like trace in three rows: baseline with a QRS spike every ~0.8 s.
        double pxPerMs = box / 200;
        for (int row = 1; row <= 3; row++)
        {
            double baseY = h * row / 4.0;
            int prevY = (int)baseY;
            for (int x = 0; x < w; x++)
            {
                double tms = x / pxPerMs % 800;
                double v = tms < 40 ? Math.Sin(tms / 40 * Math.PI) * 2.2 * box
                         : tms > 250 && tms < 400 ? Math.Sin((tms - 250) / 150 * Math.PI) * 0.4 * box : 0;
                int yy = (int)(baseY - v);
                for (int y = Math.Min(prevY, yy); y <= Math.Max(prevY, yy); y++)
                    if (y >= 0 && y < h) { int i = (y * w + x) * 4; img[i] = img[i + 1] = img[i + 2] = 0; }
                prevY = yy;
            }
        }

        if (s.Blur > 0) img = BoxBlur(img, w, h, s.Blur);
        if (s.Noise > 0)
            for (int i = 0; i < img.Length; i++)
                if (i % 4 != 3) img[i] = (byte)Math.Clamp(img[i] + rng.Next(-s.Noise, s.Noise + 1), 0, 255);
        return img;
    }

    static byte Mix(byte a, byte b, double t) => (byte)Math.Round(a + (b - a) * Math.Clamp(t, 0, 1));

    static byte[] BoxBlur(byte[] src, int w, int h, int r)
    {
        var dst = new byte[src.Length];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                for (int c = 0; c < 4; c++)
                {
                    int sum = 0, cnt = 0;
                    for (int dy = -r; dy <= r; dy++)
                        for (int dx = -r; dx <= r; dx++)
                        {
                            int xx = x + dx, yy = y + dy;
                            if (xx < 0 || yy < 0 || xx >= w || yy >= h) continue;
                            sum += src[(yy * w + xx) * 4 + c]; cnt++;
                        }
                    dst[(y * w + x) * 4 + c] = (byte)(sum / cnt);
                }
        return dst;
    }
}
