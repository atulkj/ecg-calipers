namespace EcgCalipers.Core;

public enum QtcFormula { Bazett, Fridericia, Framingham, Hodges }

public static class Qtc
{
    public static double HeartRate(double rrMs) => rrMs > 0 ? 60000.0 / rrMs : double.NaN;

    /// <summary>Corrected QT in msec. QT and RR in msec.</summary>
    public static double Compute(QtcFormula formula, double qtMs, double rrMs)
    {
        if (qtMs <= 0 || rrMs <= 0) return double.NaN;
        double rrSec = rrMs / 1000.0;
        return formula switch
        {
            QtcFormula.Bazett => qtMs / Math.Sqrt(rrSec),
            QtcFormula.Fridericia => qtMs / Math.Cbrt(rrSec),
            QtcFormula.Framingham => qtMs + 154.0 * (1.0 - rrSec),
            QtcFormula.Hodges => qtMs + 1.75 * (HeartRate(rrMs) - 60.0),
            _ => double.NaN,
        };
    }

    public static string Abbrev(QtcFormula f) => f switch
    {
        QtcFormula.Bazett => "QTcB",
        QtcFormula.Fridericia => "QTcF",
        QtcFormula.Framingham => "QTcFr",
        QtcFormula.Hodges => "QTcH",
        _ => "QTc",
    };
}

/// <summary>Everything the live QTc panel shows, computed from an RR and a QT caliper.</summary>
public sealed record QtcReadout(double RrMs, int Beats, double QtMs)
{
    /// <summary>Set when the full interval set is on screen.</summary>
    public double? PrMs { get; init; }
    public double? QrsMs { get; init; }

    public double HeartRate => Qtc.HeartRate(RrMs);
    public double Bazett => Qtc.Compute(QtcFormula.Bazett, QtMs, RrMs);
    public double Fridericia => Qtc.Compute(QtcFormula.Fridericia, QtMs, RrMs);
    public double Framingham => Qtc.Compute(QtcFormula.Framingham, QtMs, RrMs);
    public double Hodges => Qtc.Compute(QtcFormula.Hodges, QtMs, RrMs);

    public double Get(QtcFormula f) => Qtc.Compute(f, QtMs, RrMs);

    /// <summary>One line for pasting into a report, e.g. "QT 340, RR 850, HR 71, QTcB 369 msec".</summary>
    public string ToClipboardText(QtcFormula preferred)
    {
        string rr = Beats > 1 ? $"RR {RrMs:0} (mean of {Beats})" : $"RR {RrMs:0}";
        if (PrMs is not null || QrsMs is not null)
        {
            // Full interval set, in reading order.
            var parts = new List<string> { $"HR {HeartRate:0}", rr };
            if (PrMs is { } pr) parts.Add($"PR {pr:0}");
            if (QrsMs is { } qrs) parts.Add($"QRS {qrs:0}");
            parts.Add($"QT {QtMs:0}");
            parts.Add($"{Qtc.Abbrev(preferred)} {Get(preferred):0} msec");
            return string.Join(", ", parts);
        }
        return $"QT {QtMs:0}, {rr}, HR {HeartRate:0}, {Qtc.Abbrev(preferred)} {Get(preferred):0} msec";
    }

    public static QtcReadout? From(Caliper? rr, Caliper? qt, Calibration cal, Caliper? pr = null, Caliper? qrs = null)
    {
        if (rr is null || qt is null || !cal.HasTime) return null;
        return new QtcReadout(rr.IntervalMs(cal), rr.Beats, qt.IntervalMs(cal))
        {
            PrMs = pr?.IntervalMs(cal),
            QrsMs = qrs?.IntervalMs(cal),
        };
    }
}
