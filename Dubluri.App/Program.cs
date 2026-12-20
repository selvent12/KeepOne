using Avalonia;

namespace Dubluri.App;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // repornirea ca administrator (--settings-dir): instanta veche inca se inchide, asteptam putin
        bool restarting = Array.IndexOf(args, "--settings-dir") >= 0;
        using var instance = PlatformServices.TryAcquireSingleInstance(restarting);
        if (instance == null) return;
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
}
