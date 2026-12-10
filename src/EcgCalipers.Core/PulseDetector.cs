namespace EcgCalipers.Core;

/// <summary>
/// What the standardisation (calibration) pulses under the window say about the recording.
/// Null speed or gain means "no pulses seen, or they disagree" (e.g. chest leads at half gain).
/// </summary>
public sealed record PulseCheck(int Count, double? SpeedMmPerSec, double? GainMmPerMv)
{
    public static readonly PulseCheck None = new(0, null, null);

    /// <summary>Where each pulse is in the image (pixels), so the beat finder can ignore them.</summary>
    public IReadOnlyList<(int X1, int X2, int Top, int Bottom)> Regions { get; init; } = Array.Empty<(int, int, int, int)>();
}

/// <summary>
/// Finds the standardisation pulse drawn at the left of each ECG row: a flat-topped rectangle,
/// 200 ms wide and 1 mV tall. Measured in large boxes it is 1 wide × 2 tall at 25 mm/s and 10 mm/mV;
/// 2 wide means 50 mm/s; 1 or 4 tall means 5 or 20 mm/mV.
///
/// It is used only as a cross-check on the paper settings, never to calibrate.
///
/// Method: score every pixel for "ink" (saturation or darkness, whichever is larger). A pulse edge is a
/// vertical stroke clearly stronger than a heavy grid line, at least 0.8 of a large box tall. A pulse is
/// two such strokes with the same top and bottom, joined across the top by a horizontal stroke that is
/// not there just outside them (which rules out two tall R waves and heavy grid lines).
/// </summary>
public sealed class PulseDetector
{
    private byte[]? _strength; // reused between calls

    public PulseCheck Detect(ReadOnlySpan<byte> bgra, int w, int h, int stride, GridResult grid)
    {
        if (!grid.Found || w < 40 || h < 40) return PulseCheck.None;
        double lx = grid.LargeBoxX, ly = grid.LargeBoxY;
        if (lx < 10 || ly < 10) return PulseCheck.None; // too small to tell a pulse from a QRS

        // ---- ink strength per pixel: saturation, or darkness relative to the local paper level.
        // The paper level is taken per small block (its brightest pixel), because some viewers shade
        // parts of the page, so one global paper level would under-rate strokes in the lighter areas.
        if (_strength is null || _strength.Length != w * h) _strength = new byte[w * h];
        var s = _strength;
        int block = Math.Clamp((int)Math.Round(Math.Min(lx, ly) / 3), 4, 16);
        int bw = (w + block - 1) / block, bh = (h + block - 1) / block;
        var paper = new byte[bw * bh];
        for (int y = 0; y < h; y++)
        {
            var line = bgra.Slice(y * stride, w * 4);
            int o = y * w, po = (y / block) * bw;
            for (int x = 0, i = 0; x < w; x++, i += 4)
            {
                byte lum = (byte)((299 * line[i + 2] + 587 * line[i + 1] + 114 * line[i]) / 1000);
                s[o + x] = lum;
                if (lum > paper[po + x / block]) paper[po + x / block] = lum;
            }
        }
        for (int y = 0; y < h; y++)
        {
            var line = bgra.Slice(y * stride, w * 4);
            int o = y * w, po = (y / block) * bw;
            for (int x = 0, i = 0; x < w; x++, i += 4)
            {
                int b = line[i], g = line[i + 1], r = line[i + 2];
                int chroma = Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b));
                int dark = paper[po + x / block] - s[o + x];
                s[o + x] = (byte)Math.Max(chroma, dark);
            }
        }
        int S3(int x, int y) { int o = y * w + x; return s[o - 1] + s[o] + s[o + 1]; }

        // ---- how strong is a heavy grid line? (3-pixel-wide sum across it, median along it)
        var heavySamples = new List<int>();
        int rowStep = Math.Max(1, h / 60);
        for (double gx = grid.PhaseX; gx < w - 2; gx += lx)
        {
            int x = (int)Math.Floor(gx);
            if (x < 1 || x >= w - 1) continue;
            for (int y = 0; y < h; y += rowStep) heavySamples.Add(S3(x, y));
        }
        if (heavySamples.Count < 10) return PulseCheck.None;
        heavySamples.Sort();
        double heavy = Math.Max(12, heavySamples[heavySamples.Count / 2]);
        double inkThreshold = 1.5 * heavy;

        // ---- vertical strokes
        int minRun = (int)Math.Ceiling(0.8 * ly);
        var runs = new List<Run>();
        for (int x = 1; x < w - 1; x++)
        {
            int start = -1; long sum = 0;
            for (int y = 0; y <= h; y++)
            {
                bool ink = y < h && S3(x, y) >= inkThreshold;
                if (ink) { if (start < 0) { start = y; sum = 0; } sum += S3(x, y); }
                else if (start >= 0)
                {
                    int len = y - start;
                    if (len >= minRun) runs.Add(new Run(x, start, y - 1, (double)sum / len));
                    start = -1;
                }
            }
        }
        if (runs.Count < 2 || runs.Count > 6000) return PulseCheck.None; // far too many strokes to be an ECG

        // A stroke shows up in 2-4 adjacent columns: keep the strongest of each cluster.
        runs.Sort((a, b) => b.Mass.CompareTo(a.Mass));
        var strokes = new List<Run>();
        foreach (var r in runs)
            if (!strokes.Any(k => Math.Abs(k.X - r.X) <= 3 && k.Top <= r.Bottom && r.Top <= k.Bottom))
                strokes.Add(r);
        strokes.Sort((a, b) => a.X.CompareTo(b.X));

        // ---- pairs of strokes that form a flat-topped rectangle
        double tol = Math.Max(1.5, 0.07 * ly);
        var pulses = new List<(double wBoxes, double hBoxes)>();
        var regions = new List<(int, int, int, int)>();
        for (int i = 0; i < strokes.Count; i++)
            for (int j = i + 1; j < strokes.Count; j++)
            {
                Run a = strokes[i], b = strokes[j];
                double width = b.X - a.X;
                if (width < 0.8 * lx) continue;
                if (width > 2.3 * lx) break;
                if (Math.Abs(a.Top - b.Top) > tol || Math.Abs(a.Bottom - b.Bottom) > 1.5 * tol) continue;
                double height = 0.5 * ((a.Bottom - a.Top) + (b.Bottom - b.Top));
                if (!HasFlatTop(s, w, h, a, b, 0.5 * (a.Mass + b.Mass))) continue;

                double wb = width / lx, hb = height / ly;
                double wClass = Nearest(wb, 1, 2), hClass = Nearest(hb, 1, 2, 4);
                if (Math.Abs(wb - wClass) / wClass > 0.15 || Math.Abs(hb - hClass) / hClass > 0.15) continue;
                pulses.Add((wClass, hClass));
                regions.Add((a.X, b.X, Math.Min(a.Top, b.Top), Math.Max(a.Bottom, b.Bottom)));
            }

        if (pulses.Count == 0) return PulseCheck.None;
        double? speed = pulses.All(p => p.wBoxes == pulses[0].wBoxes) ? 25 * pulses[0].wBoxes : null;
        double? gain = pulses.All(p => p.hBoxes == pulses[0].hBoxes) ? 5 * pulses[0].hBoxes : null;
        return new PulseCheck(pulses.Count, speed, gain) { Regions = regions };
    }

    private readonly record struct Run(int X, int Top, int Bottom, double Mass);

    /// <summary>Is there a horizontal stroke joining the two tops that isn't there just outside them?</summary>
    private static bool HasFlatTop(byte[] s, int w, int h, Run a, Run b, double strokeMass)
    {
        int top = (int)Math.Round(0.5 * (a.Top + b.Top));
        int y0 = Math.Max(0, top - 2), y1 = Math.Min(h - 1, top + 2);
        int Band(int x) { int v = 0; for (int y = y0; y <= y1; y++) v += s[y * w + x]; return v; }

        int width = b.X - a.X;
        int margin = 3;
        // Level just outside the pulse on the same rows (grid lines, paper).
        // Median, so a page border or a neighbouring stroke doesn't distort it.
        var outside_ = new List<int>();
        for (int x = Math.Max(0, a.X - width + margin); x <= a.X - margin; x++) outside_.Add(Band(x));
        for (int x = b.X + margin; x <= Math.Min(w - 1, b.X + width - margin); x++) outside_.Add(Band(x));
        if (outside_.Count < Math.Max(4, width / 3)) return false; // pulse cut off by the window edge: can't judge
        outside_.Sort();
        double outside = outside_[outside_.Count / 2];

        int inside = 0, strong = 0;
        for (int x = a.X + margin; x <= b.X - margin; x++)
        {
            inside++;
            if (Band(x) - outside >= 0.3 * strokeMass) strong++;
        }
        return inside >= 3 && strong >= 0.8 * inside;
    }

    private static double Nearest(double v, params double[] options) =>
        options.OrderBy(o => Math.Abs(Math.Log(v / o))).First();
}
