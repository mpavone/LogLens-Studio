using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using LogLens.Core.Formatting;
using LogLens.Core.Settings;
using LogLens.Gui.Settings;
using LogLens.Gui.ViewModels;
using LogLens.Gui.Views;

namespace LogLens.Gui;

public sealed class App : Application
{
    /// <summary>Settings loaded at startup (defaults when missing or invalid).</summary>
    public AppSettings Settings { get; private set; } = new();

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Migrate (settings from before the rename, first start only) and load off the UI thread.
            var (store, settings, warning) = Task.Run(() =>
            {
                var s = new SettingsStore(ConfigDirectory.ResolveAndMigrate());
                var (loaded, w) = s.Load();
                return (s, loaded, w);
            }).GetAwaiter().GetResult();
            Settings = settings;
            // Copies left by a crash (older than 24 h) are deleted, off the UI thread; never throws.
            _ = Task.Run(FormattingSession.RemoveStaleCopies);
            var vm = new MainWindowViewModel { Settings = settings, Store = store, StatusMessage = warning };
            desktop.MainWindow = new MainWindow { DataContext = vm };
            // Files open off the UI thread; each failure (even an unexpected one) is reported per file in a dialog
            // once the window is visible, and the remaining files still open.
            _ = vm.OpenFilesAsync(desktop.Args ?? []);
        }

        base.OnFrameworkInitializationCompleted();
    }
}
