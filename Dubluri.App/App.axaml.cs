using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Dubluri.App.ViewModels;
using Dubluri.Core.Localization;
using Dubluri.Core.Settings;

namespace Dubluri.App;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var store = new SettingsStore(SettingsDirectoryArgument(desktop.Args));
            var viewModel = new MainViewModel(PlatformServices.Create(), store);
            var window = new MainWindow { DataContext = viewModel };
            viewModel.Dialogs = window;
            desktop.MainWindow = window;
            bool allowClose = false;
            bool confirmingClose = false;
            window.Closing += async (_, e) =>
            {
                if (allowClose || !viewModel.IsBusy)
                {
                    viewModel.CleanupOnClose();
                    viewModel.Dispose();
                    return;
                }
                e.Cancel = true;
                if (confirmingClose) return;
                confirmingClose = true;
                try
                {
                    bool stop = await window.ConfirmAsync(
                        Loc.Get("Close_BusyTitle"),
                        Loc.Get("Close_BusyMessage"),
                        Loc.Get("Close_BusyYes"),
                        Loc.Get("Close_BusyNo"),
                        danger: true);
                    if (!stop) return;
                    viewModel.CancelCommand.Execute(null);
                    await viewModel.WaitWorkFinishedAsync();
                    allowClose = true;
                    window.Close();
                }
                finally
                {
                    confirmingClose = false;
                }
            };
        }
        base.OnFrameworkInitializationCompleted();
    }

    // la repornirea ca administrator, folderul de setari se transmite explicit
    private static string? SettingsDirectoryArgument(string[]? args)
    {
        if (args == null) return null;
        int index = Array.IndexOf(args, "--settings-dir");
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }
}
