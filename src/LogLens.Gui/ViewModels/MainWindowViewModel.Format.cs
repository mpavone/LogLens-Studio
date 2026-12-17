using CommunityToolkit.Mvvm.Input;
using LogLens.Core.Formatting;
using LogLens.Gui.Settings;

namespace LogLens.Gui.ViewModels;

/// <summary>The formatted-view menu items. Task 9 fills in the toggle, format line, error navigation, reformat and
/// save; here they exist and are enabled or disabled by the tab's format.</summary>
public partial class MainWindowViewModel
{
    /// <summary>View › Enable Formatted View: <c>formattedView.enabled</c>. When false the other formatted-view items are
    /// hidden and no detection runs.</summary>
    public bool IsFormattedViewEnabled => Settings.FormattedView.Enabled;

    [RelayCommand]
    private void ToggleFormattedViewEnabled()
    {
        bool enabled = !IsFormattedViewEnabled;
        UpdateSettings(Settings with { FormattedView = Settings.FormattedView with { Enabled = enabled } });
        foreach (var tab in Tabs) ConfigureFormat(tab);
        NotifyFormatCommands();
    }

    /// <summary>Starts (or, when the feature is off, clears) the format detection of <paramref name="tab"/>.</summary>
    private void ConfigureFormat(DocumentViewModel tab)
    {
        DocumentFormat? chosen = null;
        foreach (var (path, name) in Settings.FormatOverrides)
        {
            if (!RecentFileList.PathComparer.Equals(path, RecentFileList.FullPath(tab.Path))) continue;
            if (Enum.TryParse<DocumentFormat>(name, out var f) && Enum.IsDefined(f)) chosen = f;
            break;
        }
        tab.ConfigureFormat(IsFormattedViewEnabled, chosen);
    }

    private void NotifyFormatCommands()
    {
        ToggleFormattedViewCommand.NotifyCanExecuteChanged();
        ViewAsCommand.NotifyCanExecuteChanged();
        FormatLineCommand.NotifyCanExecuteChanged();
    }

    /// <summary>View › Formatted View (Ctrl+Shift+B, the status bar label): enabled for JSON, JSON Lines and XML.</summary>
    [RelayCommand(CanExecute = nameof(CanToggleFormattedView))]
    private void ToggleFormattedView()
    {
    }

    private bool CanToggleFormattedView() =>
        SelectedTab?.Format?.Format is DocumentFormat.Json or DocumentFormat.JsonLines or DocumentFormat.Xml;

    /// <summary>View › View As ▸: chooses the format of the selected tab and remembers it for the file.</summary>
    [RelayCommand(CanExecute = nameof(CanViewAs))]
    private void ViewAs(DocumentFormat format)
    {
        if (SelectedTab is not { } tab) return;
        tab.SetFormatOverride(format);
        string full = RecentFileList.FullPath(tab.Path);
        var overrides = Settings.FormatOverrides
            .Where(kv => !RecentFileList.PathComparer.Equals(kv.Key, full))
            .ToDictionary(kv => kv.Key, kv => kv.Value);
        overrides[full] = format.ToString();
        UpdateSettings(Settings with { FormatOverrides = overrides });
    }

    private bool CanViewAs() => IsFormattedViewEnabled && SelectedTab is not null;

    /// <summary>View › Format Line (Ctrl+Shift+J).</summary>
    [RelayCommand(CanExecute = nameof(CanFormatLine))]
    private void FormatLine()
    {
    }

    private bool CanFormatLine() => IsFormattedViewEnabled && SelectedTab is not null;

    /// <summary>Go › Next Format Error (F8).</summary>
    [RelayCommand(CanExecute = nameof(Never))]
    private void NextFormatError()
    {
    }

    /// <summary>View › Reformat (F5).</summary>
    [RelayCommand(CanExecute = nameof(Never))]
    private void Reformat()
    {
    }

    /// <summary>File › Save Formatted As….</summary>
    [RelayCommand(CanExecute = nameof(Never))]
    private void SaveFormattedAs()
    {
    }

    private static bool Never() => false;

    /// <summary>Keeps the overrides of the recent files only.</summary>
    private AppSettings PruneFormatOverrides(AppSettings settings)
    {
        if (settings.FormatOverrides is not { Count: > 0 } overrides) return settings;
        var kept = overrides.Where(kv => RecentFiles.Any(r => RecentFileList.PathComparer.Equals(r, kv.Key))).ToList();
        return kept.Count == overrides.Count
            ? settings
            : settings with { FormatOverrides = kept.ToDictionary(kv => kv.Key, kv => kv.Value) };
    }
}
