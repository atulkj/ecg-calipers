using System.Globalization;
using System.Text.RegularExpressions;
using EcgCalipers.Core;

// Grid-detector test bench.
//
//   dotnet run --project tools/EcgCalipers.Bench -- <folder-or-png> [...] [--scale 1.25] [--tolerance 1]
//
// Name each screenshot with your manual calibration as the last number, e.g. muse_zoom2_147.png
// (points per 1000 msec, as EP Calipers reports it). --scale is your Windows display scaling
// (1.25 for 125%), because screenshots are in physical pixels while EP Calipers reports points.
// A per-file override can go in the name as _s125 (for 125%).

double scale = 1.0, tolerancePct = 1.0;
bool verbose = false, traceOut = false;
var inputs = new List<string>();
for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--scale") scale = double.Parse(args[++i], CultureInfo.InvariantCulture);
    else if (args[i] == "--verbose") verbose = true;
    else if (args[i] == "--trace") traceOut = true;
    else if (args[i] == "--tolerance") tolerancePct = double.Parse(args[++i], CultureInfo.InvariantCulture);
    else inputs.Add(args[i]);
}
if (inputs.Count == 0)
{
    Console.WriteLine("Usage: EcgCalipers.Bench <folder-or-png> [...] [--scale 1.25] [--tolerance 1]");
    return 2;
}

var files = inputs.SelectMany(p => Directory.Exists(p)
        ? Directory.GetFiles(p, "*.png").OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToArray()
        : new[] { p }).ToList();

Console.WriteLine($"{"file",-34} {"mode",-6} {"x px",7} {"y px",7} {"pts/1000",9} {"expected",9} {"error",7} {"conf",5}  result");
int pass = 0, fail = 0, noTruth = 0;
foreach (var f in files)
{
    string name = Path.GetFileNameWithoutExtension(f);
    double fileScale = scale;
    var sm = Regex.Match(name, @"_s(\d{2,3})(?=_|$)");
    if (sm.Success) fileScale = int.Parse(sm.Groups[1].Value) / 100.0;

    double? expected = null;
    var nums = Regex.Matches(Regex.Replace(name, @"_s\d{2,3}(?=_|$)", ""), @"(?<=_)\d+(\.\d+)?$");
    if (nums.Count > 0) expected = double.Parse(nums[^1].Value, CultureInfo.InvariantCulture);

    PngReader.Image img;
    try { img = PngReader.Load(f); }
    catch (Exception ex) { Console.WriteLine($"{name,-34} could not read: {ex.Message}"); fail++; continue; }

    var sw = System.Diagnostics.Stopwatch.StartNew();
    var r = GridDetector.Detect(img.Bgra, img.Width, img.Height, img.Stride);
    sw.Stop();

    double pts = r.Found ? 5 * r.LargeBoxX / fileScale : double.NaN;
    string err = "", verdict;
    if (expected is double e && r.Found)
    {
        double pct = (pts - e) / e * 100;
        err = $"{pct:+0.00;-0.00}%";
        bool ok = Math.Abs(pct) <= tolerancePct && r.IsConfident();
        verdict = ok ? "PASS" : r.IsConfident() ? "FAIL (wrong)" : "FAIL (low confidence)";
        if (ok) pass++; else fail++;
    }
    else if (expected is null)
    {
        verdict = r.IsConfident() ? "detected (no expected value in name)" : "low confidence";
        noTruth++;
    }
    else { verdict = "FAIL (not found)"; fail++; }

    Console.WriteLine($"{Trunc(name, 34),-34} {r.Mode,-6} {r.LargeBoxX,7:0.000} {r.LargeBoxY,7:0.000} {pts,9:0.0} {(expected?.ToString("0.0") ?? "-"),9} {err,7} {r.Confidence,5:0.00}  {verdict}  [{sw.ElapsedMilliseconds} ms]");
    var pulse = new PulseDetector().Detect(img.Bgra, img.Width, img.Height, img.Stride, r);
    Console.WriteLine(pulse.Count == 0 ? "    pulse: none seen"
        : $"    pulse: {pulse.Count} seen, speed {(pulse.SpeedMmPerSec?.ToString("0") ?? "mixed")} mm/s, gain {(pulse.GainMmPerMv?.ToString("0") ?? "mixed")} mm/mV");
    if (r.IsConfident() && traceOut)
    {
        TraceAnalyzer.Debug = verbose;
        var ta = TraceAnalyzer.Analyze(img.Bgra, img.Width, img.Height, img.Stride, r.LargeBoxX, r.LargeBoxY, 200, pulse);
        double msPerPx = 200 / r.LargeBoxX;
        if (ta is null) Console.WriteLine("    trace: no beats found");
        else
        {
            Console.WriteLine($"    trace: baseline y={ta.BaselineY:0} beats={ta.Beats.Count} RR={ta.MedianRrPx * msPerPx:0} ms");
            foreach (var b in ta.Beats)
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"    BEAT {ta.BaselineY:0} {b.R:0.0} {b.QrsOnset:0.0} {b.QrsEnd:0.0} {b.POnset?.ToString("0.0", CultureInfo.InvariantCulture) ?? "-"} {b.TEnd?.ToString("0.0", CultureInfo.InvariantCulture) ?? "-"}")
                    + $"   QRS {(b.QrsEnd - b.QrsOnset) * msPerPx:0} PR {(b.POnset is { } p ? ((b.QrsOnset - p) * msPerPx).ToString("0") : "-")} QT {(b.TEnd is { } t ? ((t - b.QrsOnset) * msPerPx).ToString("0") : "-")}");
        }
    }
    if (verbose) Console.WriteLine("    " + GridDetectorDiagnostics.Explain(img.Bgra, img.Width, img.Height, img.Stride).Replace("\n", "\n    "));
    if (!r.IsConfident()) Console.WriteLine($"    {r.Message}  x: {r.X.Note}; y: {r.Y.Note}");
}
Console.WriteLine($"\n{pass} passed, {fail} failed, {noTruth} without expected value (tolerance {tolerancePct}%, display scale {scale:0.##}).");
return fail == 0 ? 0 : 1;

static string Trunc(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";
