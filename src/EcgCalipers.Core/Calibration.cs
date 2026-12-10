namespace EcgCalipers.Core;

public enum CalibrationSource { None, Auto, Manual }

/// <summary>Paper settings. Standard is 25 mm/s and 10 mm/mV; one large box is 5 mm.</summary>
public sealed record PaperSettings(double SpeedMmPerSec = 25, double GainMmPerMv = 10)
{
    public double MsPerLargeBox => 5.0 / SpeedMmPerSec * 1000.0; // 200 ms at 25 mm/s
    public double MvPerLargeBox => 5.0 / GainMmPerMv;            // 0.5 mV at 10 mm/mV
}

/// <summary>
/// Converts screen units (WPF device-independent "points") to msec and mV.
/// Time and amplitude are calibrated independently so a manual time calibration
/// doesn't disturb an auto amplitude calibration and vice versa.
/// </summary>
public sealed record Calibration(
    double MsPerUnit, CalibrationSource TimeSource,
    double MvPerUnit, CalibrationSource AmpSource)
{
    public static readonly Calibration None = new(0, CalibrationSource.None, 0, CalibrationSource.None);

    public bool HasTime => MsPerUnit > 0 && TimeSource != CalibrationSource.None;
    public bool HasAmplitude => MvPerUnit > 0 && AmpSource != CalibrationSource.None;

    /// <summary>The number EP Calipers shows: how many points span 1000 msec.</summary>
    public double UnitsPer1000Ms => HasTime ? 1000.0 / MsPerUnit : double.NaN;

    public static Calibration FromGrid(double largeBoxUnitsX, double largeBoxUnitsY, PaperSettings paper) =>
        new(paper.MsPerLargeBox / largeBoxUnitsX, CalibrationSource.Auto,
            paper.MvPerLargeBox / largeBoxUnitsY, CalibrationSource.Auto);

    /// <summary>Manual: the caliper spans <paramref name="spanUnits"/> and the user says that is <paramref name="ms"/> msec.</summary>
    public Calibration WithManualTime(double spanUnits, double ms, PaperSettings paper)
    {
        if (spanUnits <= 0 || ms <= 0) return this;
        double msPerUnit = ms / spanUnits;
        // If amplitude has never been calibrated, derive it assuming a square grid.
        double mvPerUnit = MvPerUnit;
        var ampSource = AmpSource;
        if (!HasAmplitude)
        {
            double unitsPerLargeBox = paper.MsPerLargeBox / msPerUnit;
            mvPerUnit = paper.MvPerLargeBox / unitsPerLargeBox;
            ampSource = CalibrationSource.Manual;
        }
        return new Calibration(msPerUnit, CalibrationSource.Manual, mvPerUnit, ampSource);
    }

    public Calibration WithManualAmplitude(double spanUnits, double mv)
    {
        if (spanUnits <= 0 || mv <= 0) return this;
        return this with { MvPerUnit = mv / spanUnits, AmpSource = CalibrationSource.Manual };
    }

    public string Describe()
    {
        if (!HasTime) return "Not calibrated";
        string src = TimeSource == CalibrationSource.Auto ? "Auto" : "Manual";
        return $"{src}: {UnitsPer1000Ms:0.#} pts = 1000 msec";
    }
}
