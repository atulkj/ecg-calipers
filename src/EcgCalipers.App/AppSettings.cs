using System.IO;
using System.Text.Json;
using EcgCalipers.Core;

namespace EcgCalipers.App;

/// <summary>
/// Preferences only (window position, paper speed, formula...). No images or measurements are ever saved.
/// Stored in %APPDATA%\EcgCalipers\settings.json.
/// </summary>
public sealed class AppSettings
{
    public double Left { get; set; } = double.NaN;
    public double Top { get; set; } = double.NaN;
    public double Width { get; set; } = 900;
    public double Height { get; set; } = 560;
    public double SpeedMmPerSec { get; set; } = 25;
    public double GainMmPerMv { get; set; } = 10;
    public QtcFormula Formula { get; set; } = QtcFormula.Bazett;
    public bool ShowTicks { get; set; } = true;
    public bool WatchZoom { get; set; } = true;
    /// <summary>Keep the overlay out of screenshots and screen sharing (also lets it measure without flicker).</summary>
    public bool HideFromScreenshots { get; set; } = true;
    /// <summary>Render the overlay on the GPU. Off by default: GPU rendering of layered windows is a known
    /// cause of WPF "Insufficient memory" render failures.</summary>
    public bool GpuRendering { get; set; }

    public PaperSettings Paper => new(SpeedMmPerSec, GainMmPerMv);

    private static string PathName => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "EcgCalipers", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(PathName))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(PathName)) ?? new AppSettings();
        }
        catch { /* corrupt or unreadable settings: start fresh */ }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(PathName)!);
            File.WriteAllText(PathName, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { /* not critical */ }
    }
}
