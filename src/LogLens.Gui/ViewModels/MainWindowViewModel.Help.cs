using CommunityToolkit.Mvvm.Input;
using LogLens.Gui.Help;

namespace LogLens.Gui.ViewModels;

/// <summary>The Help menu.</summary>
public partial class MainWindowViewModel
{
    /// <summary>Help › User Guide (F1): this version's guide, in the browser.</summary>
    [RelayCommand]
    private Task OpenGuide() => OpenUrlAsync(AppInfo.GuideUrl);

    /// <summary>Help › Report a Bug…: a new bug report on GitHub, with this version filled in.</summary>
    [RelayCommand]
    private Task ReportBug() => OpenUrlAsync(AppInfo.BugReportUrl);

    /// <summary>Help › Request a Feature…: a new feature request on GitHub.</summary>
    [RelayCommand]
    private Task RequestFeature() => OpenUrlAsync(AppInfo.FeatureRequestUrl);

    /// <summary>Help › View Issues: the reported bugs and requests on GitHub, to read, search and follow.</summary>
    [RelayCommand]
    private Task ViewIssues() => OpenUrlAsync(AppInfo.IssuesUrl);

    /// <summary>Help › LogLens on GitHub: the project's page, in the browser.</summary>
    [RelayCommand]
    private Task OpenProjectPage() => OpenUrlAsync(AppInfo.RepositoryUrl);

    /// <summary>Help › Keyboard Shortcuts.</summary>
    [RelayCommand]
    private Task ShowShortcuts() => ShowHelpDialogAsync(d => d.ShowShortcutsAsync(), "keyboard shortcuts");

    /// <summary>Help › About LogLens Studio.</summary>
    [RelayCommand]
    private Task ShowAbout() => ShowHelpDialogAsync(d => d.ShowAboutAsync(), "About dialog");

    private async Task ShowHelpDialogAsync(Func<IAppDialogs, Task> show, string what)
    {
        if (Dialogs is not { } dialogs) return;
        try
        {
            await show(dialogs);
        }
        catch (Exception ex)
        {
            await ReportDialogFailureAsync($"Cannot show the {what}: {ex.Message}");
        }
    }

    /// <summary>Opens <paramref name="url"/> in the browser; when it cannot, the status bar says so and gives the
    /// address, so it can be opened by hand.</summary>
    private async Task OpenUrlAsync(string url)
    {
        if (Dialogs is not { } dialogs) return;
        bool opened;
        try
        {
            opened = await dialogs.OpenUrlAsync(url);
        }
        catch (Exception)
        {
            opened = false;
        }
        if (!opened) StatusMessage = $"Could not open the browser: {url}";
    }
}
