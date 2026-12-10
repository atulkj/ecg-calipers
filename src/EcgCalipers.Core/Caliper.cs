namespace EcgCalipers.Core;

public enum CaliperKind { Time, Amplitude }

/// <summary>Plain calipers are free-standing; RR, QT, PR and QRS calipers feed the live intervals panel.</summary>
public enum CaliperRole { Plain, RR, QT, PR, QRS }

/// <summary>
/// A caliper in screen units. For a time caliper the bars are vertical lines at x = Bar1 and x = Bar2,
/// joined by a crossbar at y = Cross. For an amplitude caliper the bars are horizontal (y) and the crossbar is at x.
/// </summary>
public sealed class Caliper
{
    public CaliperKind Kind { get; init; } = CaliperKind.Time;
    public CaliperRole Role { get; set; } = CaliperRole.Plain;
    public double Bar1 { get; set; }
    public double Bar2 { get; set; }
    public double Cross { get; set; }

    private int _beats = 1;
    /// <summary>Number of intervals the caliper spans (RR over several beats). The interval is the mean.</summary>
    public int Beats { get => _beats; set => _beats = Math.Clamp(value, 1, 20); }

    public bool MarchOut { get; set; }

    public double Span => Math.Abs(Bar2 - Bar1);
    public double Low => Math.Min(Bar1, Bar2);
    public double High => Math.Max(Bar1, Bar2);

    /// <summary>Mean interval in msec (span divided by beats).</summary>
    public double IntervalMs(Calibration c) => c.HasTime ? Span * c.MsPerUnit / Beats : double.NaN;

    public double Millivolts(Calibration c) => c.HasAmplitude ? Span * c.MvPerUnit : double.NaN;

    public void Move(double dBars, double dCross)
    {
        Bar1 += dBars; Bar2 += dBars; Cross += dCross;
    }

    public string Label(Calibration c)
    {
        if (Kind == CaliperKind.Amplitude)
            return c.HasAmplitude ? $"{Millivolts(c):0.00} mV" : $"{Span:0.0} pts";

        if (!c.HasTime) return $"{Span:0.0} pts";
        double ms = IntervalMs(c);
        string beats = Beats > 1 ? $" (mean of {Beats})" : "";
        return Role switch
        {
            CaliperRole.RR => $"RR {ms:0} ms{beats} · {Qtc.HeartRate(ms):0} bpm",
            CaliperRole.QT => $"QT {ms:0} ms",
            CaliperRole.PR => $"PR {ms:0} ms",
            CaliperRole.QRS => $"QRS {ms:0} ms",
            _ => $"{ms:0} ms{beats} · {Qtc.HeartRate(ms):0} bpm",
        };
    }
}
