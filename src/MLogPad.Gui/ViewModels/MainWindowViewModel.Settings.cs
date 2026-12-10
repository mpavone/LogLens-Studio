using System.Collections.ObjectModel;
using MLogPad.Gui.Settings;

namespace MLogPad.Gui.ViewModels;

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

    private void LoadSettings(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;
        RecentFiles.Clear();
        foreach (var path in RecentFileList.Normalize(settings.RecentFiles)) RecentFiles.Add(path);
        OnPropertyChanged(nameof(Settings));
    }

    /// <summary>Replaces the settings and saves them.</summary>
    private void UpdateSettings(AppSettings settings)
    {
        _settings = settings;
        OnPropertyChanged(nameof(Settings));
        Save(settings);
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
        await previous;   // never faults: failures are reported below
        try
        {
            await Task.Run(() => store.Save(settings));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusMessage = $"Could not save settings: {ex.Message}";
        }
    }
}
