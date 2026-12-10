namespace EcgCalipers.Core;

/// <summary>One heartbeat found on the trace. Positions are image pixels (x); null = not found.</summary>
public sealed record Beat(double R, double QrsOnset, double QrsEnd, double? POnset, double? TEnd);

/// <summary>The lead strip that was read, and the beats on it.</summary>
public sealed record TraceAnalysis(double BaselineY, double Top, double Bottom, IReadOnlyList<Beat> Beats, double MedianRrPx)
{
    /// <summary>
    /// The beat to measure: nearest the middle of the strip that has a beat before it (QT is corrected by the
    /// preceding RR), preferring beats where the T-wave end was found.
    /// </summary>
    public int PickBeat(double centreX)
    {
        int best = -1; double bestScore = double.MaxValue;
        for (int i = 1; i < Beats.Count; i++)
        {
            double rr = Beats[i].R - Beats[i - 1].R;
            if (Math.Abs(rr - MedianRrPx) > 0.25 * MedianRrPx) continue; // ectopic or a missed beat next to it
            double score = Math.Abs(0.5 * (Beats[i].R + Beats[i - 1].R) - centreX)
                         + (Beats[i].TEnd is null ? 10 * MedianRrPx : 0);
            if (score < bestScore) { bestScore = score; best = i; }
        }
        return best;
    }
}

/// <summary>
/// Reads heartbeats off a screenshot of an ECG, to give calipers a sensible starting position.
/// These are suggestions for the reader to adjust, not measurements: at typical zoom one pixel is about
/// 10 msec, and P-wave and T-wave ends are judgement calls even for people.
///
/// 1. Trace ink = dark, unsaturated pixels. Rows with ink right across the image are lead baselines.
/// 2. For each baseline, follow the trace column by column (connected ink only, so labels and
///    neighbouring leads are ignored), recording where it is and how tall it is in each column.
/// 3. QRS complexes are where the trace is steep (it spans many rows in one column). The strip with the
///    most regular beats is used, preferring the lowest (usually the rhythm strip).
/// 4. Around each QRS: onset and end where the steepness stops; T end by the tangent method; P onset
///    where the P wave leaves the baseline.
/// </summary>
public static class TraceAnalyzer
{
    public static bool Debug;
    /// <param name="largeBoxX">Pixels per large box along time.</param>
    /// <param name="largeBoxY">Pixels per large box along amplitude.</param>
    /// <param name="msPerLargeBox">200 at 25 mm/s, 100 at 50 mm/s.</param>
    public static TraceAnalysis? Analyze(ReadOnlySpan<byte> bgra, int w, int h, int stride,
        double largeBoxX, double largeBoxY, double msPerLargeBox, PulseCheck? pulses = null)
    {
        if (w < 60 || h < 40 || largeBoxX < 8 || largeBoxY < 8) return null;
        double pxPerMs = largeBoxX / msPerLargeBox;

        // ---- 1. ink mask
        var ink = new bool[w * h];
        var rowInk = new int[h];
        for (int y = 0; y < h; y++)
        {
            var line = bgra.Slice(y * stride, w * 4);
            int o = y * w, n = 0;
            for (int x = 0, i = 0; x < w; x++, i += 4)
            {
                int b = line[i], g = line[i + 1], r = line[i + 2];
                int mx = Math.Max(r, Math.Max(g, b)), mn = Math.Min(r, Math.Min(g, b));
                if (mx < 170 && mx - mn < 60) { ink[o + x] = true; n++; }
            }
            rowInk[y] = n;
        }

        // Page borders and frames are dead-straight lines right across the image: not trace. Remove them.
        for (int y = 0; y < h; y++)
            if (rowInk[y] > 0.8 * w) { Array.Clear(ink, y * w, w); rowInk[y] = 0; }
        // Likewise dead-straight vertical lines taller than any QRS (frames, selection boxes, borders).
        int tooTall = (int)(5 * largeBoxY);
        for (int x = 0; x < w; x++)
        {
            int start = -1;
            for (int y = 0; y <= h; y++)
            {
                bool on = y < h && ink[y * w + x];
                if (on) { if (start < 0) start = y; continue; }
                // allow 1-2 px breaks, so a line interrupted by anti-aliasing still counts as one
                if (start >= 0 && y + 2 < h && (ink[(y + 1) * w + x] || ink[(y + 2) * w + x])) continue;
                if (start >= 0 && y - start > tooTall)
                    for (int k = start; k < y; k++) if (ink[k * w + x]) { ink[k * w + x] = false; rowInk[k]--; }
                start = -1;
            }
        }

        RemoveSpecks(ink, rowInk, w, h, (int)Math.Max(4, Math.Pow(0.1 * Math.Min(largeBoxX, largeBoxY), 2)));

        // ---- baselines: rows (within a small window) holding ink across much of the width
        int half = Math.Max(1, (int)Math.Round(0.3 * largeBoxY));
        var windowed = new double[h];
        long acc = 0;
        var prefix = new long[h + 1];
        for (int y = 0; y < h; y++) { acc += rowInk[y]; prefix[y + 1] = acc; }
        for (int y = 0; y < h; y++)
            windowed[y] = prefix[Math.Min(h, y + half + 1)] - prefix[Math.Max(0, y - half)];
        double maxW = windowed.Max();
        if (maxW < 0.2 * w) return null;
        var baselines = new List<int>();
        int minSep = (int)Math.Max(3, 1.5 * largeBoxY);
        foreach (int y in Enumerable.Range(0, h).OrderByDescending(y => windowed[y]))
        {
            if (windowed[y] < 0.3 * maxW || windowed[y] < 0.2 * w) break;
            if (baselines.All(b => Math.Abs(b - y) >= minSep)) baselines.Add(y);
            if (baselines.Count >= 12) break;
        }

        // ---- 2-4. analyse each strip, keep the best
        TraceAnalysis? best = null; double bestScore = 0;
        if (Debug) Console.WriteLine("      baselines: " + string.Join(",", baselines.OrderBy(b => b)));
        foreach (int baseY in baselines)
        {
            var strip = Follow(ink, w, h, baseY, (int)Math.Round(3.2 * largeBoxY));
            if (strip is null) continue;
            var a = AnalyzeStrip(strip, largeBoxY, pxPerMs, pulses);
            if (a is null || a.Beats.Count < 2) continue;
            var rr = a.Beats.Zip(a.Beats.Skip(1), (p, q) => q.R - p.R).ToArray();
            // Score: how many intervals agree with the median (one missed or extra beat shouldn't sink a strip),
            // with a preference for lower on the page, where the rhythm strip usually is.
            int agree = rr.Count(v => Math.Abs(v - a.MedianRrPx) <= 0.2 * a.MedianRrPx);
            double regular = (double)agree / rr.Length;
            double score = (agree + 0.5 * regular) * (1 + 0.3 * baseY / h);
            if (Debug) Console.WriteLine($"      strip y={baseY}: {a.Beats.Count} beats, regular {regular:0.00}, score {score:0.0}, RR px {string.Join(",", rr.Select(v => v.ToString("0")))}");
            if (score > bestScore) { bestScore = score; best = a; }
        }
        return best;
    }

    /// <summary>
    /// Removes isolated dots (some viewers draw the fine grid as dark dots): connected groups of ink no bigger
    /// than <paramref name="maxSize"/> pixels. The trace is one long connected line, so it is untouched.
    /// </summary>
    private static void RemoveSpecks(bool[] ink, int[] rowInk, int w, int h, int maxSize)
    {
        var seen = new bool[ink.Length];
        var stack = new Stack<int>();
        var group = new List<int>();
        for (int start = 0; start < ink.Length; start++)
        {
            if (!ink[start] || seen[start]) continue;
            group.Clear();
            stack.Push(start); seen[start] = true;
            bool big = false;
            while (stack.Count > 0)
            {
                int p = stack.Pop();
                if (!big) { group.Add(p); if (group.Count > maxSize) big = true; }
                int px = p % w, py = p / w;
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int nx = px + dx, ny = py + dy;
                        if (nx < 0 || ny < 0 || nx >= w || ny >= h) continue;
                        int q = ny * w + nx;
                        if (ink[q] && !seen[q]) { seen[q] = true; stack.Push(q); }
                    }
            }
            if (!big)
                foreach (int p in group) { ink[p] = false; rowInk[p / w]--; }
        }
    }

    private sealed record Strip(int BaseY, int Top, int Bottom, float[] T, float[] B, bool[] Valid);

    /// <summary>Follows the connected trace through the strip around <paramref name="baseY"/>.</summary>
    private static Strip? Follow(bool[] ink, int w, int h, int baseY, int reach)
    {
        int y0 = Math.Max(0, baseY - reach), y1 = Math.Min(h - 1, baseY + reach);
        var top = new float[w]; var bot = new float[w]; var valid = new bool[w];

        // Vertical ink runs in a column, within the strip.
        List<(int t, int b)> Runs(int x)
        {
            var list = new List<(int, int)>();
            int start = -1;
            for (int y = y0; y <= y1 + 1; y++)
            {
                bool on = y <= y1 && ink[y * w + x];
                if (on) { if (start < 0) start = y; }
                else if (start >= 0)
                {
                    // Anti-aliased steep strokes break into pieces: join pieces at most 2 px apart.
                    if (list.Count > 0 && start - list[^1].Item2 <= 3) list[^1] = (list[^1].Item1, y - 1);
                    else list.Add((start, y - 1));
                    start = -1;
                }
            }
            return list;
        }

        double prevT = baseY, prevB = baseY; bool have = false; int lost = 0, got = 0;
        for (int x = 0; x < w; x++)
        {
            var runs = Runs(x);
            (int t, int b)? pick = null;
            if (have && lost <= 2)
            {
                // Connected to the previous column's piece of trace (touching or overlapping).
                double bestOv = double.NegativeInfinity;
                foreach (var r in runs)
                {
                    double ov = Math.Min(r.b, prevB + 2) - Math.Max(r.t, prevT - 2);
                    if (ov >= 0 && ov > bestOv) { bestOv = ov; pick = r; }
                }
                // Merge every run connected to the previous piece (a peak can split into two runs).
                if (pick is { } p0)
                    foreach (var r in runs)
                        if (Math.Min(r.b, prevB + 2) - Math.Max(r.t, prevT - 2) >= 0)
                            pick = (Math.Min(pick.Value.t, r.t), Math.Max(pick.Value.b, r.b));
            }
            if (pick is null)
            {
                // (Re)start on the run nearest the baseline, if it is close to it.
                double bestD = double.MaxValue;
                foreach (var r in runs)
                {
                    double d = r.t <= baseY && baseY <= r.b ? 0 : Math.Min(Math.Abs(r.t - baseY), Math.Abs(r.b - baseY));
                    if (d < bestD) { bestD = d; pick = r; }
                }
                if (bestD > Math.Max(3, reach * 0.12)) pick = null;
            }
            // Inside a steep stroke, anti-aliasing leaves gaps in the column: absorb the pieces just above and below.
            if (pick is { } grown && (grown.b - grown.t >= 2 || (have && prevB - prevT >= 2)))
            {
                int gap = Math.Max(4, reach / 10);
                for (bool again = true; again;)
                {
                    again = false;
                    foreach (var r in runs)
                    {
                        if (r.t > grown.b && r.t - grown.b <= gap) { grown = (grown.t, r.b); again = true; }
                        else if (r.b < grown.t && grown.t - r.b <= gap) { grown = (r.t, grown.b); again = true; }
                    }
                }
                pick = grown;
            }
            if (pick is { } p)
            {
                top[x] = p.t; bot[x] = p.b; valid[x] = true; prevT = p.t; prevB = p.b; have = true; lost = 0; got++;
            }
            else lost++;
        }
        if (got < 0.5 * w) return null;
        // Fill short gaps so later steps can treat the strip as continuous.
        int last = -1;
        for (int x = 0; x < w; x++)
        {
            if (valid[x]) { last = x; continue; }
            int next = x; while (next < w && !valid[next]) next++;
            int src = last >= 0 ? last : next < w ? next : -1;
            if (src < 0) return null;
            float mid = 0.5f * (top[src] + bot[src]); // flat, so a gap never looks like a QRS
            for (int k = x; k < next; k++) { top[k] = mid; bot[k] = mid; }
            x = next - 1;
        }
        return new Strip(baseY, y0, y1, top, bot, valid);
    }

    private static TraceAnalysis? AnalyzeStrip(Strip s, double largeBoxY, double pxPerMs, PulseCheck? pulses)
    {
        int w = s.T.Length;
        var c = new double[w]; var e = new double[w];
        for (int x = 0; x < w; x++) { c[x] = 0.5 * (s.T[x] + s.B[x]); e[x] = s.B[x] - s.T[x] + 1; }
        double thickness = Median(e);
        double baseline = Median(c);

        // Steepness per column: how far the trace travels vertically (dimensionless, so independent of zoom).
        var act = new double[w];
        for (int x = 0; x < w; x++)
        {
            double slope = Math.Abs(c[Math.Min(w - 1, x + 1)] - c[Math.Max(0, x - 1)]) / 2;
            act[x] = Math.Max(e[x] - thickness, slope);
        }

        // ---- QRS complexes: tall, steep excursions
        var sortedE = e.OrderBy(v => v).ToArray();
        double p98 = sortedE[(int)(0.98 * (w - 1))];
        double tall = Math.Max(Math.Max(0.35 * largeBoxY, 0.45 * (p98 - thickness)), 4);
        int ms(double v) => Math.Max(1, (int)Math.Round(v * pxPerMs));
        var peaks = new List<(int x, double dev)>();
        for (int x = 0; x < w; x++)
        {
            if (e[x] - thickness < tall) continue;
            int end = x;
            while (end + 1 < w && (e[end + 1] - thickness >= tall || Enumerable.Range(end + 1, Math.Min(ms(60), w - end - 1)).Any(k => e[k] - thickness >= tall))) end++;
            // R (or dominant S) position: the furthest point from the baseline in this cluster.
            int rx = x; double dev = 0;
            for (int k = Math.Max(0, x - ms(20)); k <= Math.Min(w - 1, end + ms(20)); k++)
            {
                double d = Math.Max(baseline - s.T[k], s.B[k] - baseline);
                if (d > dev) { dev = d; rx = k; }
            }
            peaks.Add((rx, dev));
            x = end;
        }
        // The standardisation pulse is not a heartbeat.
        if (pulses is not null)
            peaks.RemoveAll(p => pulses.Regions.Any(r => p.x >= r.X1 - 4 && p.x <= r.X2 + 4 && r.Bottom >= s.Top && r.Top <= s.Bottom));
        if (peaks.Count < 2) return null;
        // Drop small marks (lead-change ticks) and anything closer than 200 msec to a bigger neighbour.
        double typical = Median(peaks.Select(p => p.dev).ToArray());
        peaks = peaks.Where(p => p.dev >= 0.45 * typical).ToList();
        for (int i = 1; i < peaks.Count; i++)
            if (peaks[i].x - peaks[i - 1].x < ms(200))
            {
                peaks.RemoveAt(peaks[i].dev > peaks[i - 1].dev ? i - 1 : i);
                i--;
            }
        if (peaks.Count < 2) return null;
        double medianRr = Median(peaks.Zip(peaks.Skip(1), (a, b) => (double)(b.x - a.x)).ToArray());

        // Smoothed centre line for the slow waves (P, T).
        int sm = Math.Max(1, ms(15));
        var cs = new double[w];
        var pre = new double[w + 1];
        for (int x = 0; x < w; x++) pre[x + 1] = pre[x] + c[x];
        for (int x = 0; x < w; x++)
        {
            int lo = Math.Max(0, x - sm), hi = Math.Min(w, x + sm + 1);
            cs[x] = (pre[hi] - pre[lo]) / (hi - lo);
        }

        const double steep = 1.6; // px of travel per px of time: well above any P or T wave, well below a QRS
        var beats = new List<Beat>();
        for (int i = 0; i < peaks.Count; i++)
        {
            int r = peaks[i].x;
            // QRS onset / end: walk out from R until the trace stops being steep for ~20 msec.
            int quiet = ms(20), limit = ms(110);
            int on = r, calm = 0;
            for (int x = r; x >= Math.Max(1, r - limit); x--)
            {
                if (act[x] >= steep) { on = x; calm = 0; } else if (++calm >= quiet) break;
            }
            int off = r; calm = 0;
            for (int x = r; x <= Math.Min(w - 2, r + limit); x++)
            {
                if (act[x] >= steep) { off = x; calm = 0; } else if (++calm >= quiet) break;
            }
            double onset = on - 0.5, qrsEnd = off + 0.5;

            // Local isoelectric level: median of the centre line over this beat (most of a beat is near it).
            int a0 = Math.Max(0, r - (int)(0.35 * medianRr)), a1 = Math.Min(w - 1, r + (int)(0.9 * medianRr));
            double iso = Median(cs.AsSpan(a0, a1 - a0 + 1).ToArray());
            int prevEnd = i > 0 ? peaks[i - 1].x + ms(120) : 0;
            int nextOn = i + 1 < peaks.Count ? peaks[i + 1].x - ms(60) : w - 1;

            // ---- T end (tangent method)
            double? tEnd = null;
            int t0 = Math.Min(w - 1, off + ms(60)), t1 = Math.Min(Math.Min(w - 3, nextOn - ms(60)), off + (int)(0.62 * medianRr));
            if (t1 - t0 > ms(80))
            {
                int pk = t0; double amp = 0;
                for (int x = t0; x <= t1; x++) { double d = Math.Abs(cs[x] - iso); if (d > amp) { amp = d; pk = x; } }
                if (amp >= Math.Max(1.2, 0.06 * largeBoxY) && pk > t0 && pk < t1)
                {
                    double sign = Math.Sign(cs[pk] - iso);
                    int d2 = Math.Max(1, ms(15)), sx = -1; double smax = 0;
                    for (int x = pk + 1; x <= Math.Min(t1, pk + ms(220)); x++)
                    {
                        if (x + d2 >= w || x - d2 < 0) continue;
                        double slope = -sign * (cs[x + d2] - cs[x - d2]) / (2.0 * d2); // returning towards baseline
                        if (slope > smax) { smax = slope; sx = x; }
                    }
                    if (sx > 0 && smax > 0.02)
                    {
                        double xe = sx + Math.Abs(cs[sx] - iso) / smax;
                        if (xe > pk && xe <= t1 + ms(60)) tEnd = Math.Min(xe, nextOn);
                    }
                    if (tEnd is null) // fall back: where the T wave is back within 10% of its height
                        for (int x = pk; x <= t1; x++)
                            if (Math.Abs(cs[x] - iso) <= 0.1 * amp) { tEnd = x; break; }
                }
            }

            // ---- P onset
            double? pOn = null;
            int p1 = on - ms(40), p0 = Math.Max(prevEnd, on - ms(320));
            if (p1 - p0 > ms(60))
            {
                int pk = p0; double amp = 0;
                for (int x = p0; x <= p1; x++) { double d = Math.Abs(cs[x] - iso); if (d > amp) { amp = d; pk = x; } }
                if (amp >= Math.Max(1.0, 0.045 * largeBoxY))
                {
                    int x = pk;
                    while (x > p0 && Math.Abs(cs[x] - iso) > Math.Max(0.5, 0.2 * amp)) x--;
                    if (pk - x <= ms(120)) pOn = x;
                }
            }
            beats.Add(new Beat(r + 0.5, onset, qrsEnd, pOn, tEnd));
        }
        return new TraceAnalysis(baseline, s.Top, s.Bottom, beats, medianRr);
    }

    private static double Median(double[] v)
    {
        if (v.Length == 0) return 0;
        var a = (double[])v.Clone();
        Array.Sort(a);
        return a[a.Length / 2];
    }
}
