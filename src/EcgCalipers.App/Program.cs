using System.Windows;

namespace EcgCalipers.App;

public static class Program
{
    [STAThread]
    public static void Main()
    {
        // One instance only: a second launch just exits (the global hotkey brings the first one back).
        using var mutex = new Mutex(true, "EcgCalipers.SingleInstance", out bool first);
        if (!first) return;

        var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        app.DispatcherUnhandledException += (_, e) =>
        {
            MessageBox.Show(e.Exception.Message, "ECG Calipers", MessageBoxButton.OK, MessageBoxImage.Warning);
            e.Handled = true;
        };
        var window = new OverlayWindow();
        app.Run(window);
    }
}
