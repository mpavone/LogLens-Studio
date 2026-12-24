using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LogLens.Core.IO;
using LogLens.Gui.Settings;

namespace LogLens.Gui.ViewModels;

public partial class MainWindowViewModel : ObservableObject
{
    public ObservableCollection<DocumentViewModel> Tabs { get; } = [];

    /// <summary>The user settings: set at startup; the recent files and the font change them, and every change is
    /// saved to <see cref="Store"/> (see <see cref="SettingsSaved"/>).</summary>
    public AppSettings Settings
    {
        get => _settings;
        init => LoadSettings(value);
    }

    /// <summary>Where <see cref="Settings"/> are saved; null = not saved (tests).</summary>
    public SettingsStore? Store { get; init; }

    /// <summary>The open-file, go-to-line and font dialogs; set by the main window. Without it those commands do nothing.</summary>
    public IAppDialogs? Dialogs { get; set; }

    /// <summary>Asks and tells the user (dialogs); set by the main window and used through <see cref="TabPrompt"/>,
    /// so the current one is reached. Without it, messages only go to <see cref="StatusMessage"/> and
    /// confirmations are declined.</summary>
    public IUserPrompt? Prompt { get; set; }

    /// <summary>Test seam: replaces <see cref="DocumentViewModel.OpenAsync(string, LockMode, AppSettings, CancellationToken)"/>.</summary>
    internal Func<string, LockMode, CancellationToken, Task<DocumentViewModel>>? OpenOverride { get; set; }

    private readonly Dictionary<string, Task<DocumentViewModel?>> _opening = new(RecentFileList.PathComparer);

    public MainWindowViewModel() => TabPrompt = new ForwardingPrompt(this);

    /// <summary>Forwards to <see cref="Prompt"/> at the time of the call.</summary>
    internal IUserPrompt TabPrompt { get; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ExportCommand))]
    private DocumentViewModel? _selectedTab;

    [ObservableProperty]
    private string? _statusMessage;

    /// <summary>The gutter with line numbers is shown in every tab (View › Line Numbers; kept in the settings).</summary>
    [ObservableProperty]
    private bool _showLineNumbers = true;

    partial void OnShowLineNumbersChanged(bool value)
    {
        if (value != Settings.ShowLineNumbers) UpdateSettings(Settings with { ShowLineNumbers = value });
    }

    /// <summary>The read mode new tabs open with (<see cref="AppSettings.DefaultLockMode"/>; None when unknown).</summary>
    public LockMode DefaultLockMode =>
        Enum.TryParse<LockMode>(Settings.DefaultLockMode, ignoreCase: true, out var mode) && Enum.IsDefined(mode)
            ? mode : LockMode.None;

    /// <summary>Opens <paramref name="path"/> in a new, selected tab; a path already open (or being opened) selects its
    /// tab instead (paths are compared in full form; symbolic links are not resolved, so a link and its target open
    /// two tabs). A success puts the file at the top of <see cref="RecentFiles"/>. An open failure is reported (the
    /// CLI's message; any other exception as an unexpected error) and adds no tab; returns null then — a file that does
    /// not exist is also removed from the recent files. Only cancellation throws.</summary>
    public async Task<DocumentViewModel?> OpenFileAsync(string path, LockMode? mode = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        string full = RecentFileList.FullPath(path);
        if (Tabs.FirstOrDefault(t => RecentFileList.PathComparer.Equals(RecentFileList.FullPath(t.Path), full)) is { } open)
        {
            SelectedTab = open;
            AddRecent(full);
            return open;
        }
        if (_opening.TryGetValue(full, out var pending))
        {
            var tab = await pending;
            if (tab is not null && Tabs.Contains(tab)) SelectedTab = tab;
            return tab;
        }
        var opening = OpenNewAsync(path, full, mode, ct);
        _opening[full] = opening;
        try
        {
            return await opening;
        }
        finally
        {
            _opening.Remove(full);
        }
    }

    private async Task<DocumentViewModel?> OpenNewAsync(string path, string full, LockMode? mode, CancellationToken ct)
    {
        DocumentViewModel tab;
        try
        {
            var lockMode = mode ?? DefaultLockMode;
            tab = await (OpenOverride is { } open
                ? open(path, lockMode, ct)
                : DocumentViewModel.OpenAsync(path, lockMode, Settings, ct));
        }
        catch (Exception ex) when (OpenErrorMessage.IsOpenFailure(ex))
        {
            if (ex is FileNotFoundException or DirectoryNotFoundException) RemoveRecent(full);
            await ReportOpenFailureAsync($"{path}: {OpenErrorMessage.Describe(ex)}");
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A bug, not a file problem: still reported per file, so the other files open.
            await ReportOpenFailureAsync($"{path}: Unexpected error: {ex.Message}");
            return null;
        }
        Tabs.Add(tab);
        TrackBookmarks(tab, full);
        ConfigureFormat(tab);
        SelectedTab = tab;
        AddRecent(full);
        return tab;
    }

    private async Task ReportOpenFailureAsync(string message)
    {
        StatusMessage = message;
        await TabPrompt.ShowMessageAsync("Cannot open file", message);
    }

    /// <summary>Opens each path in turn (tabs keep the order); the last opened is selected.</summary>
    public async Task OpenFilesAsync(IEnumerable<string> paths)
    {
        foreach (var path in paths) await OpenFileAsync(path);
    }

    /// <summary>File › Open… (Ctrl+O): picks files and opens each in a tab.</summary>
    [RelayCommand]
    private async Task Open()
    {
        if (Dialogs is not { } dialogs) return;
        IReadOnlyList<string> paths;
        try
        {
            paths = await dialogs.PickFilesToOpenAsync();
        }
        catch (Exception ex)
        {
            await ReportDialogFailureAsync($"Cannot show the file picker: {ex.Message}");
            return;
        }
        await OpenFilesAsync(paths);
    }

    /// <summary>File › Open Recent.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task OpenRecent(string? path) => path is null ? Task.CompletedTask : OpenFileAsync(path);

    /// <summary>Go › Go to Line… (Ctrl+G): asks the 1-based line and goes there in the selected tab (a JSON Lines
    /// formatted view asks a source line; the CSV grid a data row, see <see cref="GoToGridRowAsync"/>).</summary>
    [RelayCommand]
    private async Task GoToLine()
    {
        if (SelectedTab is not { } tab || Dialogs is not { } dialogs) return;
        if (tab is { IsGridView: true, Grid: not null })
        {
            await GoToGridRowAsync(tab, dialogs);
            return;
        }
        var doc = tab is { CopyRecords: not null, FormattedFrom: { } source } ? source.Document : tab.Document;
        long? line = await dialogs.AskLineNumberAsync(doc.LineCount, !doc.IsIndexComplete);
        if (line is { } n && ReferenceEquals(tab, SelectedTab) && !tab.IsDisposed) await tab.GoToLine(n);
    }

    /// <summary>A dialog failed to show (e.g. no file-picker portal): told to the user, never left unobserved.</summary>
    private async Task ReportDialogFailureAsync(string message)
    {
        StatusMessage = message;
        await TabPrompt.ShowMessageAsync("LogLens Studio", message);
    }

    [RelayCommand]
    private void ToggleLineNumbers() => ShowLineNumbers = !ShowLineNumbers;

    /// <summary>View › Font…: asks the font and applies it to every tab (saved in the settings).</summary>
    [RelayCommand]
    private async Task ChangeFont()
    {
        if (Dialogs is not { } dialogs) return;
        FontChoice? chosen;
        try
        {
            chosen = await dialogs.AskFontAsync(new FontChoice(Settings.FontFamily, Settings.FontSize));
        }
        catch (Exception ex)
        {
            await ReportDialogFailureAsync($"Cannot show the font dialog: {ex.Message}");
            return;
        }
        if (chosen is not { } font) return;
        string? family = string.IsNullOrWhiteSpace(font.Family) ? null : font.Family.Trim();
        double size = double.IsFinite(font.Size) ? Math.Clamp(font.Size, 6, 72) : Settings.FontSize;
        UpdateSettings(Settings with { FontFamily = family, FontSize = size });
    }

    /// <summary>Closes <paramref name="tab"/> (the selected one when null), selects its neighbour and disposes the document
    /// (a formatted tab: also its source tab, and its copy is deleted).</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task CloseTabAsync(DocumentViewModel? tab)
    {
        tab ??= SelectedTab;
        if (tab is null) return;
        int index = Tabs.IndexOf(tab);
        if (index < 0) return;
        bool wasSelected = ReferenceEquals(SelectedTab, tab);
        Tabs.RemoveAt(index);
        if (wasSelected || SelectedTab is null)
            SelectedTab = Tabs.Count == 0 ? null : Tabs[Math.Min(index, Tabs.Count - 1)];
        await DisposeTabAsync(tab);
    }

    /// <summary>Disposes every open document (window closing).</summary>
    public async Task CloseAllAsync()
    {
        FindInFiles.StopCommand.Execute(null);
        var tabs = Tabs.ToList();
        Tabs.Clear();
        SelectedTab = null;
        foreach (var tab in tabs) await DisposeTabAsync(tab);
    }

    private sealed class ForwardingPrompt(MainWindowViewModel owner) : IUserPrompt
    {
        public Task ShowMessageAsync(string title, string message)
        {
            if (owner.Prompt is { } prompt) return prompt.ShowMessageAsync(title, message);
            owner.StatusMessage = message;
            return Task.CompletedTask;
        }

        public Task<bool> ConfirmAsync(string title, string message) =>
            owner.Prompt?.ConfirmAsync(title, message) ?? Task.FromResult(false);
    }
}
