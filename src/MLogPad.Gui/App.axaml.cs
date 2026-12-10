using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using MLogPad.Gui.Settings;
using MLogPad.Gui.ViewModels;
using MLogPad.Gui.Views;

namespace MLogPad.Gui;

public sealed class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var (_, warning) = new SettingsStore(ConfigDirectory.Resolve()).Load();
            var vm = new MainWindowViewModel { StatusMessage = warning };
            vm.OpenFiles(desktop.Args ?? []);
            desktop.MainWindow = new MainWindow { DataContext = vm };
        }

        base.OnFrameworkInitializationCompleted();
    }
}
