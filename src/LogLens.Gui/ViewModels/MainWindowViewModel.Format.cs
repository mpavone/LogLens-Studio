using CommunityToolkit.Mvvm.Input;
using LogLens.Core.Formatting;
using LogLens.Gui.Settings;

namespace LogLens.Gui.ViewModels;

/// <summary>The formatted-view settings, format detection and View As; the switching itself is in
/// MainWindowViewModel.Formatted.cs.</summary>
public partial class MainWindowViewModel
{
    /// <summary>View › Enable Formatted View: <c>formattedView.enabled</c>. When false the other formatted-view items are
    /// hidden and no detection runs.</summary>
    public bool IsFormattedViewEnabled => Settings.FormattedView.Enabled;

    [RelayCommand]
    private async Task ToggleFormattedViewEnabled()
    {
        bool enabled = !IsFormattedViewEnabled;
        UpdateSettings(Settings with { FormattedView = Settings.FormattedView with { Enabled = enabled } });
        // Switched off: no Format Line panel either, and every grid tab shows its text again.
        if (!enabled)
            foreach (var tab in Tabs)
            {
                tab.FormatLine.CloseCommand.Execute(null);
                tab.FormattedFrom?.FormatLine.CloseCommand.Execute(null);
                tab.CloseGrid();
            }
        // Switched off: every formatted tab shows its source again; its copy and every kept one are deleted.
        List<Task> switching = enabled
            ? []
            : Tabs.Where(t => t.FormattedFrom is not null).ToList().Select(t => SwitchToSourceAsync(t, keepForReuse: false)).ToList();
        foreach (var tab in Tabs) ConfigureFormat(tab);
        NotifyFormatCommands();
        await Task.WhenAll(switching);
        if (!enabled) FormattingSession.DiscardKeptCopies();
    }

    /// <summary>Starts (or, when the feature is off, clears) the format detection of <paramref name="tab"/>.</summary>
    private void ConfigureFormat(DocumentViewModel tab)
    {
        if (tab.FormattedFrom is not null) return;   // shows a copy: its format is the source's
        DocumentFormat? chosen = null;
        string full = RecentFileList.FullPath(tab.Path);
        foreach (var (path, name) in Settings.FormatOverrides)
        {
            if (!RecentFileList.PathComparer.Equals(path, full)) continue;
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
        NextFormatErrorCommand.NotifyCanExecuteChanged();
        ReformatCommand.NotifyCanExecuteChanged();
        SaveFormattedAsCommand.NotifyCanExecuteChanged();
    }

    /// <summary>View › View As ▸: chooses the format of the selected tab and remembers it for the file.</summary>
    [RelayCommand(CanExecute = nameof(CanViewAs))]
    private void ViewAs(DocumentFormat format)
    {
        if (SelectedTab is not { } tab) return;
        if (format != DocumentFormat.Yaml) tab.CloseYamlView();   // before the format changes
        tab.SetFormatOverride(format);
        string full = RecentFileList.FullPath(tab.Path);
        var overrides = Settings.FormatOverrides
            .Where(kv => !RecentFileList.PathComparer.Equals(kv.Key, full))
            .ToDictionary(kv => kv.Key, kv => kv.Value);
        overrides[full] = format.ToString();
        UpdateSettings(Settings with { FormatOverrides = overrides });
    }

    private bool CanViewAs() => IsFormattedViewEnabled && SelectedTab is { FormattedFrom: null };

    /// <summary>View › Format Line (Ctrl+Shift+J, the text's context menu): opens the selected tab's Format Line panel on
    /// the current line, in any view (plain or formatted) and any format.</summary>
    [RelayCommand(CanExecute = nameof(CanFormatLine))]
    private void FormatLine()
    {
        if (CanFormatLine()) SelectedTab!.FormatLine.Open(new FormatOptions(Settings.FormattedView.Indent));
    }

    private bool CanFormatLine() => IsFormattedViewEnabled && SelectedTab is not null;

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
