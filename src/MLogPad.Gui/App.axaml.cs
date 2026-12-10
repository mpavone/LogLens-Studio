using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using MLogPad.Gui.Settings;
using MLogPad.Gui.ViewModels;
using MLogPad.Gui.Views;

namespace MLogPad.Gui;

public sealed class App : Application
{
    /// <summary>Settings loaded at startup (defaults when missing or invalid).</summary>
    public AppSettings Settings { get; private set; } = new();

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var store = new SettingsStore(ConfigDirectory.Resolve());
            // Load off the UI thread; startup does not block on disk.
            var (settings, warning) = Task.Run(store.Load).GetAwaiter().GetResult();
            Settings = settings;
            var vm = new MainWindowViewModel { Settings = settings, Store = store, StatusMessage = warning };
            desktop.MainWindow = new MainWindow { DataContext = vm };
            // Files open off the UI thread; each failure (even an unexpected one) is reported per file in a dialog
            // once the window is visible, and the remaining files still open.
            _ = vm.OpenFilesAsync(desktop.Args ?? []);
        }

        base.OnFrameworkInitializationCompleted();
    }
}
