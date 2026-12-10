using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using MLogPad.Gui.Settings;

namespace MLogPad.Gui.ViewModels;

public partial class MainWindowViewModel : ObservableObject
{
    public ObservableCollection<DocumentViewModel> Tabs { get; } = [];

    public AppSettings Settings { get; init; } = new();

    [ObservableProperty]
    private DocumentViewModel? _selectedTab;

    [ObservableProperty]
    private string? _statusMessage;

    /// <summary>Opens each path in a new tab (placeholder documents until Task 7); selects the last.</summary>
    public void OpenFiles(IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            var tab = new DocumentViewModel(path);
            Tabs.Add(tab);
            SelectedTab = tab;
        }
    }
}
