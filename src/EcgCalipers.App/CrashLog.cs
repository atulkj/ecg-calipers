using System.Diagnostics;
using System.IO;

namespace EcgCalipers.App;

/// <summary>
/// Writes full error details to %LOCALAPPDATA%\EcgCalipers\error.log so problems can be diagnosed.
/// Contains only technical details (exception, stack trace, memory and handle counts), never screen contents.
/// </summary>
internal static class CrashLog
{
    public static string PathName { get; } = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EcgCalipers", "error.log");

    public static string Write(Exception? ex, string context)
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(PathName)!);
            if (File.Exists(PathName) && new FileInfo(PathName).Length > 512 * 1024) File.Delete(PathName);
            File.AppendAllText(PathName,
                $"===== {DateTime.Now:yyyy-MM-dd HH:mm:ss}  ({context})\n" +
                $"{Environment()}\n" +
                $"{ex}\n\n");
        }
        catch { /* never let logging itself crash the app */ }
        return PathName;
    }

    public static string Environment()
    {
        using var p = Process.GetCurrentProcess();
        uint gdi = NativeMethods.GetGuiResources(p.Handle, NativeMethods.GR_GDIOBJECTS);
        uint user = NativeMethods.GetGuiResources(p.Handle, NativeMethods.GR_USEROBJECTS);
        string version = typeof(CrashLog).Assembly.GetName().Version?.ToString() ?? "?";
        return $"ECG Calipers {version} ({DisplayMode}), {System.Runtime.InteropServices.RuntimeInformation.OSDescription}, " +
               $"private {p.PrivateMemorySize64 >> 20} MB, managed {GC.GetTotalMemory(false) >> 20} MB, " +
               $"GDI {gdi}, USER {user}, handles {p.HandleCount}";
    }

    public static string DisplayMode { get; set; } = "standard";

    /// <summary>WPF reports render-thread failures (GPU/GDI resources) as OutOfMemoryException; the window can't recover.</summary>
    public static bool IsFatal(Exception ex) =>
        ex is OutOfMemoryException || ex.StackTrace?.Contains("System.Windows.Media.Composition") == true
        || ex is System.Runtime.InteropServices.COMException { HResult: unchecked((int)0x88980406) }; // UCEERR_RENDERTHREADFAILURE
}
