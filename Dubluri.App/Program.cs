using Avalonia;
using Dubluri.Platform.Windows;

namespace Dubluri.App;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (!OperatingSystem.IsWindows())
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
            return;
        }

        // repornirea ca administrator (--settings-dir): instanta veche inca se inchide, asteptam putin
        bool restarting = Array.IndexOf(args, "--settings-dir") >= 0;
        using var instance = SingleInstance.TryAcquire(waitMs: restarting ? 15000 : 0);
        if (instance == null)
        {
            if (!SingleInstance.ActivateExisting()) SingleInstance.ShowAlreadyRunning();
            return;
        }
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
}
