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

    /// <summary>Shows a message to the user (title, text); set by the main window (a <c>MessageDialog</c>).
    /// Without it, messages only go to <see cref="StatusMessage"/>.</summary>
    public Func<string, string, Task>? ShowMessage { get; set; }

    [ObservableProperty]
    private DocumentViewModel? _selectedTab;

    [ObservableProperty]
    private string? _statusMessage;

    /// <summary>The lock mode new tabs open with (<see cref="AppSettings.DefaultLockMode"/>; None when unknown).</summary>
    public LockMode DefaultLockMode =>
        Enum.TryParse<LockMode>(Settings.DefaultLockMode, ignoreCase: true, out var mode) && Enum.IsDefined(mode)
            ? mode : LockMode.None;

    /// <summary>Opens <paramref name="path"/> in a new, selected tab. An open failure is reported (the CLI's message)
    /// and adds no tab; returns null then.</summary>
    public async Task<DocumentViewModel?> OpenFileAsync(string path, LockMode? mode = null, CancellationToken ct = default)
    {
        DocumentViewModel tab;
        try
        {
            tab = await DocumentViewModel.OpenAsync(path, mode ?? DefaultLockMode, Settings, ct);
        }
        catch (Exception ex) when (OpenErrorMessage.IsOpenFailure(ex))
        {
            string message = $"{path}: {OpenErrorMessage.Describe(ex)}";
            StatusMessage = message;
            if (ShowMessage is { } show) await show("Cannot open file", message);
            return null;
        }
        Tabs.Add(tab);
        SelectedTab = tab;
        return tab;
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
}
