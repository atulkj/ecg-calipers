using System.Windows;
using System.Windows.Threading;

namespace EcgCalipers.App;

public static class Program
{
    /// <summary>
    ///   EcgCalipers.exe                         normal use
    ///   EcgCalipers.exe --selftest [sec] [dir]  open over a test ECG, stress it, write a report (used by the build)
    /// </summary>
    [STAThread]
    public static int Main(string[] args)
    {
        bool selfTest = args.Contains("--selftest");
        int seconds = 90;
        string outDir = "selftest";
        if (selfTest)
        {
            var rest = args.SkipWhile(a => a != "--selftest").Skip(1).Where(a => !a.StartsWith("--")).ToList();
            if (rest.Count > 0 && int.TryParse(rest[0], out int s)) seconds = s;
            if (rest.Count > 1) outDir = rest[1];
        }

        // One instance only: a second launch just exits (Ctrl+Alt+E brings the first one back).
        using var mutex = selfTest ? null : new Mutex(true, "EcgCalipers.SingleInstance", out _);
        // After an automatic restart, give the previous copy a few seconds to finish closing.
        try { if (mutex is not null && !mutex.WaitOne(args.Contains("--restarted") ? 5000 : 0)) return 0; }
        catch (AbandonedMutexException) { /* the previous copy died without releasing it: we own it now */ }

        var settings = selfTest ? new AppSettings { Left = 120, Top = 90, Width = 760, Height = 500 } : AppSettings.Load();
        // Software rendering everywhere: this app draws very little, and it keeps see-through windows off the
        // GPU path that WPF documents as fragile. (It was not the cause of the early out-of-memory crashes;
        // that was an unbounded loop in the grid detector.)
        System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;

        var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        app.DispatcherUnhandledException += (_, e) => OnUiException(app, e, selfTest);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => CrashLog.Write(e.ExceptionObject as Exception, "unhandled");
        TaskScheduler.UnobservedTaskException += (_, e) => { CrashLog.Write(e.Exception, "background task"); e.SetObserved(); };

        var window = new OverlayWindow(settings, persistSettings: !selfTest);
        if (selfTest)
        {
            var test = new SelfTest(app, window, seconds, outDir);
            test.Start();
        }
        return app.Run(window);
    }

    private static void OnUiException(Application app, DispatcherUnhandledExceptionEventArgs e, bool selfTest)
    {
        e.Handled = true;
        bool fatal = CrashLog.IsFatal(e.Exception);
        string log = CrashLog.Write(e.Exception, fatal ? "fatal UI error" : "UI error");
        if (selfTest)
        {
            SelfTest.Current?.Fail($"Unhandled UI error: {e.Exception}");
            if (fatal) { SelfTest.Current?.FinishNow(); app.Shutdown(3); }
            return;
        }

        // Show where it happened in the dialog itself, and put the full details on the clipboard,
        // so a screenshot or a paste is enough to diagnose it.
        string where = string.Join("\n", (e.Exception.StackTrace ?? "").Split('\n')
            .Select(l => l.Trim()).Where(l => l.StartsWith("at ")).Take(5)
            .Select(l => "  " + (l.Length > 110 ? l[..110] + "…" : l)));
        bool copied = false;
        try { Clipboard.SetText($"{CrashLog.Describe()}\n{e.Exception}"); copied = true; } catch { }

        string text = (fatal ? "ECG Calipers hit a serious error and will restart.\n\n" : "ECG Calipers hit an error:\n\n")
            + $"{e.Exception.GetType().Name}: {e.Exception.Message}\n{where}\n\n"
            + (copied ? "The full details are on the clipboard: paste them to whoever supports this app.\n" : "")
            + $"They are also saved to {log}\n(technical details only, no patient data).";
        try { MessageBox.Show(text, "ECG Calipers", MessageBoxButton.OK, MessageBoxImage.Warning); }
        catch { /* the UI may be unusable after a render failure */ }
        if (!fatal) return;

        // Restart, unless it has only just started (don't loop on a failure that happens at launch).
        try
        {
            using var me = System.Diagnostics.Process.GetCurrentProcess();
            if ((DateTime.Now - me.StartTime).TotalSeconds > 20 && Environment.ProcessPath is { } exe)
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, "--restarted") { UseShellExecute = false });
        }
        catch { }
        app.Shutdown(1);
    }
}
