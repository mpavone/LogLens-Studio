using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MLogPad.Core.IO;
using MLogPad.Gui.Settings;

namespace MLogPad.Gui.ViewModels;

public partial class MainWindowViewModel : ObservableObject
{
    public ObservableCollection<DocumentViewModel> Tabs { get; } = [];

    public AppSettings Settings { get; init; } = new();

    /// <summary>Asks and tells the user (dialogs); set by the main window. Tabs use it through <see cref="TabPrompt"/>,
    /// so they reach the current one. Without it, messages only go to <see cref="StatusMessage"/> and
    /// confirmations are declined.</summary>
    public IUserPrompt? Prompt { get; set; }

    /// <summary>Test seam: replaces <see cref="DocumentViewModel.OpenAsync(string, LockMode, AppSettings, CancellationToken, IUserPrompt?)"/>.</summary>
    internal Func<string, LockMode, CancellationToken, Task<DocumentViewModel>>? OpenOverride { get; set; }

    public MainWindowViewModel() => TabPrompt = new ForwardingPrompt(this);

    /// <summary>The prompt given to tabs: forwards to <see cref="Prompt"/> at the time of the call.</summary>
    internal IUserPrompt TabPrompt { get; }

    [ObservableProperty]
    private DocumentViewModel? _selectedTab;

    [ObservableProperty]
    private string? _statusMessage;

    /// <summary>The lock mode new tabs open with (<see cref="AppSettings.DefaultLockMode"/>; None when unknown).</summary>
    public LockMode DefaultLockMode =>
        Enum.TryParse<LockMode>(Settings.DefaultLockMode, ignoreCase: true, out var mode) && Enum.IsDefined(mode)
            ? mode : LockMode.None;

    /// <summary>Opens <paramref name="path"/> in a new, selected tab. An open failure is reported (the CLI's message;
    /// any other exception as an unexpected error) and adds no tab; returns null then. Only cancellation throws.</summary>
    public async Task<DocumentViewModel?> OpenFileAsync(string path, LockMode? mode = null, CancellationToken ct = default)
    {
        DocumentViewModel tab;
        try
        {
            var lockMode = mode ?? DefaultLockMode;
            tab = await (OpenOverride is { } open
                ? open(path, lockMode, ct)
                : DocumentViewModel.OpenAsync(path, lockMode, Settings, ct, TabPrompt));
        }
        catch (Exception ex) when (OpenErrorMessage.IsOpenFailure(ex))
        {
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
        SelectedTab = tab;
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

    /// <summary>Closes <paramref name="tab"/> (the selected one when null), selects its neighbour and disposes the document.</summary>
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
        await tab.DisposeAsync();
    }

    /// <summary>Disposes every open document (window closing).</summary>
    public async Task CloseAllAsync()
    {
        var tabs = Tabs.ToList();
        Tabs.Clear();
        SelectedTab = null;
        foreach (var tab in tabs) await tab.DisposeAsync();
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
