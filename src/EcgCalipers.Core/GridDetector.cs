namespace EcgCalipers.Core;

public enum GridMode { None, Colour, Grey }

/// <summary>Result for one axis (x = time, y = amplitude). All values in image pixels.</summary>
public sealed record AxisEstimate(
    bool Valid,
    double LargeBox,      // pixels per large (5 mm) box
    double Phase,         // geometric position of a heavy line, 0..LargeBox (pixel i spans [i, i+1])
    double Periodicity,   // 0..1, how strongly the profile repeats at LargeBox
    bool FineLinesSeen,   // the 5:1 fine/heavy structure was confirmed
    int HeavyLines,       // heavy lines used in the final fit
    double ResidualRms,   // pixels, scatter of heavy lines about the fit
    string Note)
{
    /// <summary>The 5:1 signals were mixed: the spacing might be the fine lines (off by a factor of 5).</summary>
    public bool Ambiguous { get; init; }

    public static AxisEstimate Invalid(string note) => new(false, 0, 0, 0, false, 0, 0, note);
}

public sealed record GridResult(
    GridMode Mode,
    AxisEstimate X,
    AxisEstimate Y,
    double LargeBoxX,
    double LargeBoxY,
    double PhaseX,
    double PhaseY,
    double Confidence,
    string Message)
{
    public const double DefaultThreshold = 0.5;
    public bool Found => LargeBoxX > 0 && LargeBoxY > 0;
    public bool IsConfident(double threshold = DefaultThreshold) => Found && Confidence >= threshold;

    public static GridResult NotFound(GridMode mode, string message, AxisEstimate? x = null, AxisEstimate? y = null) =>
        new(mode, x ?? AxisEstimate.Invalid(message), y ?? AxisEstimate.Invalid(message), 0, 0, 0, 0, 0, message);
}

public sealed class GridDetectorOptions
{
    /// <summary>Smallest plausible large box in pixels when the 5:1 pattern is confirmed.</summary>
    public double MinLargeBox { get; init; } = 8;
    /// <summary>Smallest plausible large box when the 5:1 pattern couldn't be confirmed (below this it is more likely the fine lines).</summary>
    public double MinHeavyOnlyLargeBox { get; init; } = 12;
    /// <summary>X and Y spacing must agree within this fraction (the ECG grid is square).</summary>
    public double AxisAgreement { get; init; } = 0.025;
}

/// <summary>
/// Finds the ECG grid in a screenshot and measures the large-box spacing to sub-pixel precision.
///
/// 1. Score each pixel for "grid-ness": colour saturation for red/pink/green grids, or darkness
///    relative to the paper for grey grids. The black trace and text score zero.
/// 2. Sum the score down each column and along each row: two 1D profiles with a peak at every grid line.
/// 3. Autocorrelate each profile to find the repeating period t, step down to the true fundamental,
///    then decide whether t is the small (1 mm) or large (5 mm) box from the 5:1 fine/heavy pattern.
/// 4. Locate every heavy line and fit a straight line through their positions; the slope is the
///    large-box spacing, averaged over every heavy line in the window.
/// 5. Combine the two axes, which must agree because the grid is square. Anything doubtful lowers the
///    confidence so the app falls back to manual calibration instead of guessing.
/// </summary>
public static class GridDetector
{
    public static GridResult Detect(ReadOnlySpan<byte> bgra, int width, int height, int stride,
        GridDetectorOptions? options = null)
    {
        options ??= new GridDetectorOptions();
        if (width < 40 || height < 40)
            return GridResult.NotFound(GridMode.None, "Window too small to find the grid.");
        if (stride < width * 4 || bgra.Length < (long)stride * (height - 1) + width * 4)
            throw new ArgumentException("Image buffer is smaller than width × height × 4.");

        var (col, row, mode) = BuildProfiles(bgra, width, height, stride);
        if (mode == GridMode.None || col is null || row is null)
            return GridResult.NotFound(GridMode.None, "No grid found under the window.");

        var ex = EstimateAxis(col, options);
        var ey = EstimateAxis(row, options);
        return Combine(mode, ex, ey, HighPassFor(col), HighPassFor(row), width, height, options);
    }

    // ================================================================ pixel scoring

    /// <summary>
    /// Scores each pixel for "grid-ness" and sums the scores straight into a column profile and a row profile,
    /// without keeping any per-pixel arrays (the screen capture is the only large buffer).
    /// Colour grids: saturation (high on red/pink/green lines, ~0 on white paper and a black trace).
    /// Grey grids: darkness relative to the paper; very dark pixels (trace, text) score zero.
    /// </summary>
    internal static (double[]? col, double[]? row, GridMode mode) BuildProfiles(ReadOnlySpan<byte> bgra, int w, int h, int stride)
    {
        long n = (long)w * h;
        var lumHist = new long[256];
        long colourCount = 0;
        var col = new double[w];
        var row = new double[h];
        // One pass gathers the luminance histogram and, optimistically, the colour (saturation) profiles.
        for (int y = 0; y < h; y++)
        {
            var line = bgra.Slice(y * stride, w * 4);
            double rs = 0;
            for (int x = 0, i = 0; x < w; x++, i += 4)
            {
                int b = line[i], g = line[i + 1], r = line[i + 2];
                int mx = Math.Max(r, Math.Max(g, b)), c = mx - Math.Min(r, Math.Min(g, b));
                lumHist[(299 * r + 587 * g + 114 * b) / 1000]++;
                if (c < 8) continue; // linear in line coverage above this, so anti-aliasing doesn't bias line strength
                col[x] += c;
                rs += c;
                if (c >= 20 && mx >= 120) colourCount++;
            }
            row[y] = rs;
        }
        if (colourCount >= 0.01 * n) return (col, row, GridMode.Colour);

        // Not a coloured grid: score by darkness instead (second pass).
        Array.Clear(col);
        Array.Clear(row);

        // Grey grid: the paper is the most common bright luminance; lines are a little darker than it.
        int bg = -1;
        long best = 0, bright = 0;
        for (int l = 100; l < 256; l++)
        {
            bright += lumHist[l];
            if (lumHist[l] > best) { best = lumHist[l]; bg = l; }
        }
        if (bg < 0 || bright < 0.5 * n) return (null, null, GridMode.None);

        long lineish = 0;
        for (int y = 0; y < h; y++)
        {
            var line = bgra.Slice(y * stride, w * 4);
            double rs = 0;
            for (int x = 0, i = 0; x < w; x++, i += 4)
            {
                int l = (299 * line[i + 2] + 587 * line[i + 1] + 114 * line[i]) / 1000;
                int d = bg - l;
                if (l < 80 || d < 4) continue; // l < 80: trace or text, not grid
                col[x] += d;
                rs += d;
                if (d >= 8) lineish++;
            }
            row[y] = rs;
        }
        if (lineish < 0.01 * n) return (null, null, GridMode.None);
        return (col, row, GridMode.Grey);
    }

    // ================================================================ one axis

    internal static AxisEstimate EstimateAxis(double[] p, GridDetectorOptions opt)
    {
        int n = p.Length;
        if (n < 40) return AxisEstimate.Invalid("Too few pixels.");

        var hp = HighPassFor(p);
        int maxLag = n / 2;
        var ac = Autocorrelation(hp, maxLag);
        if (ac is null) return AxisEstimate.Invalid("Flat image.");

        // End of the main lobe around lag 0.
        int s = 1;
        while (s < maxLag - 2 && ac[s + 1] < ac[s]) s++;

        var peaks = new List<int>();
        for (int l = Math.Max(s, 2); l < maxLag - 1; l++)
            if (ac[l] > ac[l - 1] && ac[l] >= ac[l + 1] && ac[l] > 0.08) peaks.Add(l);
        if (peaks.Count == 0) return AxisEstimate.Invalid("No repeating pattern.");

        double maxPeak = peaks.Max(l => ac[l]);
        int l1 = peaks.First(l => ac[l] >= 0.3 * maxPeak);

        // Period of the first strong repeat, refined across all its multiples.
        var (t, mult) = TrackMultiples(ac, l1, maxLag, s);

        // That repeat may be 2, 3 or 4 small boxes if the first peak was weak (every 5th line of such a
        // lattice is still heavy, which would make the answer 2-4x too large). Step down to the fundamental:
        // a lattice of period t/m has autocorrelation bumps at every multiple of t/m, not only at multiples of t.
        bool changed = true;
        for (int pass = 0; changed && pass < 8; pass++)
        {
            changed = false;
            foreach (int m in new[] { 4, 3, 2 })
            {
                double c = t / m;
                if (c < 2 || c < s + 0.5) continue; // a period can't sit inside the main lobe
                bool all = true; double sum = 0;
                for (int k = 1; k < m; k++)
                {
                    double v = Interp(ac, k * c) - 0.5 * (Interp(ac, (k - 0.5) * c) + Interp(ac, (k + 0.5) * c));
                    sum += v;
                    if (v <= 0.02) all = false;
                }
                if (all && sum / (m - 1) > 0.04)
                {
                    (t, mult) = TrackMultiples(ac, c, maxLag, s);
                    changed = true;
                    break;
                }
            }
        }

        // Is t the small box (heavy lines every 5th) or already the large box?
        var d = DecideFiveToOne(hp, p, ac, t, mult, maxLag);
        double large = d.FineIsT ? 5 * t : t;
        bool fine = d.FineIsT || d.FaintFineAtTOver5;
        bool ambiguous = !fine && d.Ambiguous;
        string signals = $"t {t:0.000}px, spectral {d.Spectral:0.00}, class {d.Class:0.00}, ac5 {d.Ac5:0.00}/{d.AcOther:0.00}";

        if (large < opt.MinLargeBox)
            return AxisEstimate.Invalid($"Grid too small ({large:0.0} px per large box); {signals}");
        if (!fine && large < opt.MinHeavyOnlyLargeBox)
            return AxisEstimate.Invalid($"Couldn't tell fine from heavy lines; {signals}");

        // Fit a straight line through every heavy line's position.
        var fit = FitHeavyLines(hp, large, fine);
        if (fit.count < 2)
            return AxisEstimate.Invalid($"Couldn't find enough heavy grid lines; {signals}");

        double periodicity = fit.slope <= maxLag - 1 ? Math.Clamp(Interp(ac, fit.slope), 0, 1)
                                                     : Math.Clamp(Interp(ac, t), 0, 1) * 0.7;
        string note = d.FineIsT ? "5:1 pattern confirmed" : d.FaintFineAtTOver5 ? "faint fine lines confirmed"
                    : ambiguous ? "ambiguous: fine or heavy?" : "heavy lines only";
        return new AxisEstimate(true, fit.slope, fit.phase, periodicity, fine, fit.count, fit.rms, $"{note}; {signals}")
        { Ambiguous = ambiguous };
    }

    internal sealed record FiveToOne(bool FineIsT, bool FaintFineAtTOver5, bool Ambiguous,
        double Spectral, double Class, double Ac5, double AcOther);

    /// <summary>
    /// Decides whether period t is the small box (every 5th line heavier) or the large box.
    /// Three signals, each fallible on its own:
    ///  • spectral: energy at k/(5t) vs the half-integer floor. Fooled by pixel-snapping patterns when 5t is a whole number of pixels.
    ///  • class: line strength of the strongest of the five line classes vs the others. Unreliable when lines are under ~6 px apart.
    ///  • ac5: autocorrelation peaks at multiples of 5t vs the rest. Weak when heavy and fine lines differ little (grey PDFs).
    /// Mixed signals mark the axis ambiguous, which lowers confidence so the app asks for manual calibration.
    /// </summary>
    internal static FiveToOne DecideFiveToOne(double[] hp, double[] raw, double[] ac, double t,
        List<(int k, double pos, double h)> mult, int maxLag)
    {
        double spectral = HeavyRatio(hp, t);
        double cls = HeavyClassRatio(hp, raw, t);
        var five = mult.Where(m => m.k % 5 == 0).Select(m => m.h).ToList();
        var other = mult.Where(m => m.k % 5 != 0).Select(m => m.h).ToList();
        double a5 = five.Count > 0 ? five.Average() : 0, ao = other.Count > 0 ? other.Average() : 0;
        bool haveAc = five.Count > 0 && other.Count > 0;
        bool acAgrees = haveAc && a5 >= 0.98 * ao;
        bool acStrong = haveAc && a5 >= 1.05 * ao + 0.02;
        bool classReliable = t >= 6;

        bool fineIsT = false;
        if (mult.Count >= 5 && !(classReliable && cls < 1.1))
            fineIsT = spectral > 3 || (spectral > 1.5 && acAgrees && cls > 1.2) || (acStrong && cls > 1.3);

        // Faint fine lines that didn't make the peak threshold: bumps in the autocorrelation at t/5 multiples.
        bool faint = false;
        if (!fineIsT && t / 5 >= 2.5 && 1.2 * t < maxLag)
        {
            double sum = 0; bool all = true;
            for (int k = 1; k <= 4; k++)
            {
                double c = Interp(ac, k * t / 5);
                double side = 0.5 * (Interp(ac, (k - 0.5) * t / 5) + Interp(ac, (k + 0.5) * t / 5));
                sum += c - side;
                if (c - side <= 0) all = false;
            }
            faint = all && sum / 4 > 0.03;
        }

        bool ambiguous = !fineIsT && !faint && (spectral > 1.5 || acStrong || (classReliable ? cls > 1.25 : cls > 1.2));
        return new FiveToOne(fineIsT, faint, ambiguous, spectral, cls, a5, ao);
    }

    /// <summary>
    /// Follows autocorrelation peaks at k·T, re-fitting T as it goes (sub-pixel via parabolas).
    ///
    /// Bounded by construction. The search never looks inside the main lobe around lag 0 (below
    /// <paramref name="minLag"/>): doing so once let the fitted period collapse towards zero, so k·T stopped
    /// advancing and the loop ran until memory was exhausted. The period may also not drift more than 25%
    /// from its starting value, and the number of steps is capped.
    /// </summary>
    private static (double period, List<(int k, double pos, double h)> mult) TrackMultiples(double[] ac, double t0, int maxLag, int minLag)
    {
        var list = new List<(int k, double pos, double h)>();
        if (!(t0 >= 1.5) || double.IsInfinity(t0)) return (t0, list);
        minLag = Math.Max(1, minLag);
        double t = t0;
        double swkp = 0, swkk = 0;
        int maxSteps = (int)Math.Min(maxLag, Math.Ceiling(maxLag / (0.75 * t0)) + 1);
        for (int k = 1; k <= maxSteps; k++)
        {
            double pred = k * t;
            if (pred > maxLag - 3) break;
            int win = Math.Max(1, (int)Math.Round(0.2 * t));
            int lo = Math.Max(minLag, (int)Math.Floor(pred - win));
            int hi = Math.Min(maxLag - 2, (int)Math.Ceiling(pred + win));
            if (hi < lo) continue; // this multiple falls inside the main lobe
            int best = lo;
            for (int i = lo; i <= hi; i++) if (ac[i] > ac[best]) best = i;
            double pos = best + ParabolicOffset(ac[best - 1], ac[best], ac[best + 1]);
            double h = ac[best];
            list.Add((k, pos, h));
            double wgt = Math.Max(h, 0.02);
            swkp += wgt * k * pos;
            swkk += wgt * k * k;
            t = Math.Clamp(swkp / swkk, 0.75 * t0, 1.25 * t0);
        }
        return (t, list);
    }

    /// <summary>Spectral energy at k/(5t), k = 1..4, relative to half-integer k (the noise floor).</summary>
    internal static double HeavyRatio(double[] hp, double t)
    {
        double big = 5 * t;
        if (hp.Length < 2 * big) return 0;
        double signal = 0, floor = 0;
        foreach (double k in new[] { 1.0, 2.0, 3.0, 4.0 }) signal += Magnitude(hp, big / k);
        foreach (double k in new[] { 1.5, 2.5, 3.5, 4.5 }) floor += Magnitude(hp, big / k);
        return signal / Math.Max(floor, 1e-9);
    }

    /// <summary>
    /// Mean strength of the strongest of the five line classes (j mod 5) relative to the other four.
    /// Lines are located on the high-passed profile; strength is measured on the raw profile above its
    /// background level, so the high-pass filter can't push fine lines below zero.
    /// </summary>
    internal static double HeavyClassRatio(double[] hp, double[] raw, double t)
    {
        int n = hp.Length;
        if (n < 6 * t || t < 2) return 0;
        var sortedRaw = raw.OrderBy(v => v).ToArray();
        double baseline = sortedRaw[(int)(0.15 * (n - 1))];

        double x0 = PhaseOf(hp, t);
        var mass = new double[5];
        var count = new int[5];
        int jMin = (int)Math.Ceiling((1 - x0) / t), jMax = (int)Math.Floor((n - 2 - x0) / t);
        double centre = n / 2.0, a = x0, b = t;
        var pts = new List<(double k, double x)>();
        foreach (int j in Enumerable.Range(jMin, Math.Max(0, jMax - jMin + 1)).OrderBy(j => Math.Abs(x0 + j * t - centre)))
        {
            double pred = a + b * j;
            int lo = Math.Max(1, (int)Math.Floor(pred - 0.3 * t)), hi = Math.Min(n - 2, (int)Math.Ceiling(pred + 0.3 * t));
            if (hi < lo) continue;
            int best = lo;
            for (int i = lo; i <= hi; i++) if (hp[i] > hp[best]) best = i;
            double x = best + ParabolicOffset(hp[best - 1], hp[best], hp[best + 1]);
            pts.Add((j, x));
            if (pts.Count >= 4) (a, b) = LinFit(pts);
            int mlo = Math.Max(0, (int)Math.Round(x - 0.4 * t)), mhi = Math.Min(n - 1, (int)Math.Round(x + 0.4 * t));
            double m = 0;
            for (int i = mlo; i <= mhi; i++) m += raw[i] - baseline;
            int c = ((j % 5) + 5) % 5;
            mass[c] += m; count[c]++;
        }
        if (count.Any(c => c == 0)) return 0;
        var mean = Enumerable.Range(0, 5).Select(c => mass[c] / count[c]).ToArray();
        int heavy = Array.IndexOf(mean, mean.Max());
        double others = Enumerable.Range(0, 5).Where(c => c != heavy).Average(c => mean[c]);
        if (others <= 0) return 0; // fine lines not measurable, so this test can't confirm anything
        return mean[heavy] / others;
    }

    /// <summary>Does this profile repeat at period L? Used to let one axis vouch for the other.</summary>
    internal static bool SupportsPeriod(double[] hp, double large)
    {
        if (hp.Length < 2 * large) return false;
        double sig = Magnitude(hp, large) + Magnitude(hp, large / 2);
        double floor = Magnitude(hp, large / 1.5) + Magnitude(hp, large / 2.5);
        return sig > 2.0 * floor;
    }

    /// <summary>
    /// Locates heavy lines starting from the centre of the profile and working outwards, refitting
    /// position = phase + k·spacing as it goes, then drops outliers and fits again.
    /// </summary>
    private static (double slope, double phase, int count, double rms) FitHeavyLines(double[] hp, double large, bool fine)
    {
        int n = hp.Length;
        double x0 = PhaseOf(hp, large);
        double halfWin = Math.Max(1.0, fine ? 0.35 * large / 5 : 0.2 * large);

        // Threshold: a real heavy line is a clear positive peak.
        var positive = hp.Where(v => v > 0).OrderBy(v => v).ToArray();
        double p90 = positive.Length > 0 ? positive[(int)(0.9 * (positive.Length - 1))] : 0;
        double thr = 0.3 * p90;

        int kMin = (int)Math.Ceiling((1 - x0) / large);
        int kMax = (int)Math.Floor((n - 2 - x0) / large);
        double centre = n / 2.0;
        var ks = Enumerable.Range(kMin, Math.Max(0, kMax - kMin + 1))
                           .OrderBy(k => Math.Abs(x0 + k * large - centre)).ToList();

        double a = x0, b = large;
        var pts = new List<(double k, double x)>();
        foreach (int k in ks)
        {
            double pred = a + b * k;
            int lo = Math.Max(1, (int)Math.Floor(pred - halfWin));
            int hi = Math.Min(n - 2, (int)Math.Ceiling(pred + halfWin));
            if (hi <= lo) continue;
            int best = lo;
            for (int i = lo; i <= hi; i++) if (hp[i] > hp[best]) best = i;
            if (hp[best] < thr) continue;
            double x = best + ParabolicOffset(hp[best - 1], hp[best], hp[best + 1]);
            pts.Add((k, x));
            if (pts.Count >= 3) (a, b) = LinFit(pts);
        }
        if (pts.Count < 2) return (large, x0, pts.Count, 0);

        (a, b) = LinFit(pts);
        // Drop outliers (a trace or label artefact near a line) and refit.
        double tol = Math.Max(0.6, 0.25 * (fine ? b / 5 : b));
        var kept = pts.Where(q => Math.Abs(q.x - (a + b * q.k)) <= tol).ToList();
        if (kept.Count >= 2 && kept.Count < pts.Count) (a, b) = LinFit(kept);
        else kept = pts;

        double rms = Math.Sqrt(kept.Average(q => Math.Pow(q.x - (a + b * q.k), 2)));
        double phase = (((a + 0.5) % b) + b) % b; // pixel i spans [i, i+1]; report the geometric centre
        return (b, phase, kept.Count, rms);
    }

    // ================================================================ combining axes

    private static GridResult Combine(GridMode mode, AxisEstimate ex, AxisEstimate ey, double[] hpx, double[] hpy,
        int w, int h, GridDetectorOptions opt)
    {
        if (!ex.Valid && !ey.Valid)
            return GridResult.NotFound(mode, $"No grid found ({ex.Note}).", ex, ey);

        bool Disagree(AxisEstimate a, AxisEstimate b) =>
            Math.Abs(a.LargeBox - b.LargeBox) / ((a.LargeBox + b.LargeBox) / 2) > opt.AxisAgreement;

        // The grid is square. If one axis confirmed the 5:1 pattern and the other failed, is ambiguous, or
        // disagrees without confirmation, adopt the confirmed spacing, provided the other profile repeats at it too.
        double vouchPenalty = 1.0;
        if (ex.Valid && ex.FineLinesSeen && (!ey.Valid || ey.Ambiguous || (!ey.FineLinesSeen && Disagree(ex, ey)))
            && SupportsPeriod(hpy, ex.LargeBox))
        {
            ey = ex with { Phase = (PhaseOf(hpy, ex.LargeBox) + 0.5) % ex.LargeBox, Note = "spacing taken from time axis" };
            vouchPenalty = 0.85;
        }
        else if (ey.Valid && ey.FineLinesSeen && (!ex.Valid || ex.Ambiguous || (!ex.FineLinesSeen && Disagree(ex, ey)))
            && SupportsPeriod(hpx, ey.LargeBox))
        {
            ex = ey with { Phase = (PhaseOf(hpx, ey.LargeBox) + 0.5) % ey.LargeBox, Note = "spacing taken from amplitude axis" };
            vouchPenalty = 0.85;
        }

        double lx, ly, px, py, conf;
        string msg;
        if (ex.Valid && ey.Valid)
        {
            lx = ex.LargeBox; ly = ey.LargeBox; px = ex.Phase; py = ey.Phase;
            double disagreement = Math.Abs(lx - ly) / ((lx + ly) / 2);
            conf = 0.5 * (Quality(ex, w) + Quality(ey, h));
            if (disagreement > opt.AxisAgreement)
            {
                conf *= 0.4;
                msg = $"Horizontal and vertical grid spacing disagree ({lx:0.0} vs {ly:0.0} px).";
            }
            else
            {
                msg = "Grid found.";
                // Two independent axes agreeing this closely is strong evidence, if at least one confirmed 5:1.
                if (disagreement < 0.005 && (ex.FineLinesSeen || ey.FineLinesSeen) && !ex.Ambiguous && !ey.Ambiguous)
                    conf = 1 - (1 - conf) * 0.6;
            }
        }
        else
        {
            var good = ex.Valid ? ex : ey;
            lx = ly = good.LargeBox;
            px = ex.Valid ? ex.Phase : 0;
            py = ey.Valid ? ey.Phase : 0;
            conf = 0.75 * Quality(good, ex.Valid ? w : h);
            msg = ex.Valid ? "Grid found on the time axis only." : "Grid found on the amplitude axis only.";
        }

        conf *= vouchPenalty;
        if (!(ex.FineLinesSeen || ey.FineLinesSeen)) conf *= 0.85;
        if (Math.Min(w / lx, h / ly) < 2) { conf *= 0.5; msg += " Few large boxes visible; enlarge the window."; }

        return new GridResult(mode, ex, ey, lx, ly, px, py, Math.Clamp(conf, 0, 1), msg);
    }

    /// <summary>0..1 quality for one axis: periodicity, line coverage and straightness; ambiguous axes count for little.</summary>
    private static double Quality(AxisEstimate a, int length)
    {
        if (!a.Valid) return 0;
        double ambiguity = a.Ambiguous ? 0.3 : 1.0;
        double expected = Math.Max(1, Math.Floor(length / a.LargeBox));
        double coverage = Math.Clamp(a.HeavyLines / expected, 0, 1);
        double straight = Math.Clamp(1 - a.ResidualRms / Math.Max(1, 0.1 * a.LargeBox), 0, 1);
        double periodic = Math.Clamp(a.Periodicity / 0.5, 0, 1);
        return ambiguity * periodic * (0.5 + 0.5 * coverage) * (0.6 + 0.4 * straight);
    }

    // ================================================================ numerics

    internal static double[] HighPassFor(double[] p) => HighPass(p, Math.Clamp((p.Length / 20) | 1, 15, 61));

    private static double[] HighPass(double[] p, int w)
    {
        int n = p.Length, half = w / 2;
        var prefix = new double[n + 1];
        for (int i = 0; i < n; i++) prefix[i + 1] = prefix[i] + p[i];
        var hp = new double[n];
        for (int i = 0; i < n; i++)
        {
            int lo = Math.Max(0, i - half), hi = Math.Min(n, i + half + 1);
            hp[i] = p[i] - (prefix[hi] - prefix[lo]) / (hi - lo);
        }
        double mean = hp.Average();
        for (int i = 0; i < n; i++) hp[i] -= mean;
        return hp;
    }

    private static double[]? Autocorrelation(double[] x, int maxLag)
    {
        int n = x.Length;
        double e0 = 0;
        for (int i = 0; i < n; i++) e0 += x[i] * x[i];
        e0 /= n;
        if (e0 < 1e-9) return null;
        var ac = new double[maxLag + 1];
        for (int l = 0; l <= maxLag; l++)
        {
            double s = 0;
            for (int i = 0; i + l < n; i++) s += x[i] * x[i + l];
            ac[l] = s / (n - l) / e0;
        }
        return ac;
    }

    private static double Magnitude(double[] hp, double period)
    {
        double re = 0, im = 0, w = 2 * Math.PI / period;
        for (int x = 0; x < hp.Length; x++)
        {
            re += hp[x] * Math.Cos(w * x);
            im += hp[x] * Math.Sin(w * x);
        }
        return Math.Sqrt(re * re + im * im);
    }

    /// <summary>Position (0..period, in pixel-index units) of the dominant line, from the Fourier phase at 1/period.</summary>
    private static double PhaseOf(double[] hp, double period)
    {
        double re = 0, im = 0, k = 2 * Math.PI / period;
        for (int x = 0; x < hp.Length; x++)
        {
            re += hp[x] * Math.Cos(k * x);
            im += hp[x] * Math.Sin(k * x);
        }
        double ph = Math.Atan2(im, re) / k;
        return ((ph % period) + period) % period;
    }

    private static (double a, double b) LinFit(List<(double k, double x)> pts)
    {
        double n = pts.Count, sk = 0, sx = 0, skk = 0, skx = 0;
        foreach (var (k, x) in pts) { sk += k; sx += x; skk += k * k; skx += k * x; }
        double den = n * skk - sk * sk;
        if (Math.Abs(den) < 1e-12) return (pts[0].x, 0);
        double b = (n * skx - sk * sx) / den;
        double a = (sx - b * sk) / n;
        return (a, b);
    }

    private static double ParabolicOffset(double a, double b, double c)
    {
        double den = a - 2 * b + c;
        if (Math.Abs(den) < 1e-12) return 0;
        return Math.Clamp(0.5 * (a - c) / den, -0.5, 0.5);
    }

    private static double Interp(double[] a, double x)
    {
        if (x <= 0) return a[0];
        if (x >= a.Length - 1) return a[^1];
        int i = (int)x;
        double f = x - i;
        return a[i] * (1 - f) + a[i + 1] * f;
    }

    internal static string ExplainAxis(double[] p)
    {
        var e = EstimateAxis(p, new GridDetectorOptions());
        return e.Valid
            ? $"{e.LargeBox:0.000} px, phase {e.Phase:0.00}, periodicity {e.Periodicity:0.00}, {e.HeavyLines} heavy lines, rms {e.ResidualRms:0.00}{(e.Ambiguous ? ", AMBIGUOUS" : "")}; {e.Note}"
            : "invalid: " + e.Note;
    }
}

public static class GridDetectorDiagnostics
{
    /// <summary>Human-readable account of what each axis decided (the bench's --verbose flag).</summary>
    public static string Explain(ReadOnlySpan<byte> bgra, int width, int height, int stride)
    {
        var (col, row, mode) = GridDetector.BuildProfiles(bgra, width, height, stride);
        if (col is null || row is null) return $"mode {mode}: no grid-like pixels";
        return $"mode {mode}\n  x: {GridDetector.ExplainAxis(col)}\n  y: {GridDetector.ExplainAxis(row)}";
    }
}
