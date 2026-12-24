using System.Diagnostics;
using System.Collections.ObjectModel;
using LogLens.Gui.Settings;

namespace LogLens.Gui.ViewModels;

/// <summary>The settings of the main window: the recent files list and their saving. Saves run one after the other on
/// the thread pool (never on the UI thread); a failure is shown in the status bar.</summary>
public partial class MainWindowViewModel
{
    private AppSettings _settings = new();
    private Task _saving = Task.CompletedTask;

    /// <summary>Files opened lately, most recent first (at most <see cref="RecentFileList.MaxCount"/>, full paths).</summary>
    public ObservableCollection<string> RecentFiles { get; } = [];

    /// <summary>Completes when every settings save queued so far has ended (tests).</summary>
    internal Task SettingsSaved => _saving;

    /// <summary>Waits for the queued saves, at most <paramref name="bound"/>; true when they all ended.</summary>
    public async Task<bool> FlushSettingsAsync(TimeSpan bound)
    {
        var saving = _saving;
        if (saving.IsCompleted) return true;
        return await Task.WhenAny(saving, Task.Delay(bound)) == saving;   // the chain never faults
    }

    private void LoadSettings(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;
        ShowLineNumbers = settings.ShowLineNumbers;
        RecentFiles.Clear();
        foreach (var path in RecentFileList.Normalize(settings.RecentFiles)) RecentFiles.Add(path);
        OnPropertyChanged(nameof(Settings));
        OnPropertyChanged(nameof(IsFormattedViewEnabled));
    }

    /// <summary>Replaces the settings and saves them.</summary>
    private void UpdateSettings(AppSettings settings)
    {
        settings = PruneBookmarks(PruneFormatOverrides(settings));
        _settings = settings;
        OnPropertyChanged(nameof(Settings));
        OnPropertyChanged(nameof(IsFormattedViewEnabled));
        Save(settings);
    }

    /// <summary>Keeps the Format Line panel's height (dragged in a tab) for every tab and the next start: rounded to
    /// whole pixels and clamped to <see cref="AppSettings.MinFormatLineHeight"/>–<see cref="AppSettings.MaxFormatLineHeight"/>;
    /// not finite = ignored.</summary>
    public void SetFormatLineHeight(double height)
    {
        if (!double.IsFinite(height)) return;
        height = Math.Round(Math.Clamp(height, AppSettings.MinFormatLineHeight, AppSettings.MaxFormatLineHeight));
        if (height == Settings.FormatLineHeight) return;
        UpdateSettings(Settings with { FormatLineHeight = height });
    }

    private void AddRecent(string fullPath) => SetRecent(RecentFileList.Add(RecentFiles, fullPath));

    private void RemoveRecent(string fullPath) => SetRecent(RecentFileList.Remove(RecentFiles, fullPath));

    private void SetRecent(List<string> list)
    {
        if (list.SequenceEqual(RecentFiles)) return;
        RecentFiles.Clear();
        foreach (var path in list) RecentFiles.Add(path);
        UpdateSettings(Settings with { RecentFiles = list });
    }

    private void Save(AppSettings settings)
    {
        if (Store is not { } store) return;
        _saving = SaveAfterAsync(_saving, store, settings);
    }

    private async Task SaveAfterAsync(Task previous, SettingsStore store, AppSettings settings)
    {
        await previous;   // never faults: every failure is caught below
        try
        {
            await Task.Run(() => store.Save(settings));
        }
        catch (Exception ex)
        {
            // Any failure (I/O, access, an unusable path…) is reported and ends here: the chain never faults, so later
            // saves still run.
            Trace.TraceWarning($"LogLens: saving settings failed: {ex}");
            StatusMessage = $"Could not save settings: {ex.Message}";
        }
    }
}
