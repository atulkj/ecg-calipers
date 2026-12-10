using System.Windows;
using System.Windows.Threading;

namespace EcgCalipers.App;

public static class Program
{
    /// <summary>
    ///   EcgCalipers.exe                         normal use
    ///   EcgCalipers.exe --gpu                   draw with the graphics card (the setup that crashed in 0.1)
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
        if (mutex is not null && !mutex.WaitOne(0)) return 0;

        var settings = selfTest ? new AppSettings { Left = 120, Top = 90, Width = 760, Height = 500 } : AppSettings.Load();
        bool gpu = args.Contains("--gpu") || (!selfTest && settings.GpuRendering);
        CrashLog.DisplayMode = gpu ? "GPU rendering" : "software rendering";
        if (!gpu) System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;

        var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        app.DispatcherUnhandledException += (_, e) => OnUiException(app, e, selfTest);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => CrashLog.Write(e.ExceptionObject as Exception, "unhandled");
        TaskScheduler.UnobservedTaskException += (_, e) => { CrashLog.Write(e.Exception, "background task"); e.SetObserved(); };

        var window = new OverlayWindow(settings, persistSettings: !selfTest, gpuRendering: gpu);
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
            SelfTest.Current?.Fail($"{e.Exception.GetType().Name}: {e.Exception.Message}");
            if (fatal) app.Shutdown(3);
            return;
        }
        string text = fatal
            ? "ECG Calipers hit a display error and needs to close. Please reopen it.\n\n"
            : "ECG Calipers hit an error:\n\n";
        text += $"{e.Exception.GetType().Name}: {e.Exception.Message}\n\n" +
                $"Details were saved to:\n{log}\n(technical details only, no patient data). Please send that file.";
        try { MessageBox.Show(text, "ECG Calipers", MessageBoxButton.OK, MessageBoxImage.Warning); }
        catch { /* the UI may be unusable after a render failure */ }
        if (fatal) app.Shutdown(1);
    }
}
