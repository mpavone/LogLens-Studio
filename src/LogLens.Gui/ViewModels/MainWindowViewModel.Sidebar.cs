using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace LogLens.Gui.ViewModels;

/// <summary>The two pages of the sidebar.</summary>
public enum SidebarPage
{
    Folder = 0,
    FindInFiles = 1,
}

/// <summary>The sidebar on the left of the main window: the Folder tab (File › Open Folder…) and the Find in Files
/// tab (Search › Find in Files…). Hidden until one of them is used.</summary>
public partial class MainWindowViewModel
{
    private FolderViewModel? _folder;

    /// <summary>The Folder tab; clicking a file opens it here.</summary>
    public FolderViewModel Folder => _folder ??= new FolderViewModel(path => OpenFileAsync(path));

    [ObservableProperty]
    private bool _isSidebarOpen;

    /// <summary>The sidebar tab shown (bound as an index by the view).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SidebarIndex))]
    private SidebarPage _sidebarPage;

    /// <summary><see cref="SidebarPage"/> as the sidebar's tab index.</summary>
    public int SidebarIndex
    {
        get => (int)SidebarPage;
        set => SidebarPage = Enum.IsDefined((SidebarPage)value) ? (SidebarPage)value : SidebarPage.Folder;
    }

    /// <summary>File › Open Folder… (Ctrl+Shift+O): picks a folder and shows it in the sidebar.</summary>
    [RelayCommand]
    private async Task OpenFolder()
    {
        if (Dialogs is not { } dialogs) return;
        string? folder;
        try
        {
            folder = await dialogs.PickFolderAsync("Open Folder");
        }
        catch (Exception ex)
        {
            await ReportDialogFailureAsync($"Cannot show the folder picker: {ex.Message}");
            return;
        }
        if (folder is null) return;
        await Folder.ShowAsync(folder);
        SidebarPage = SidebarPage.Folder;
        IsSidebarOpen = true;
    }

    /// <summary>The sidebar's ✕.</summary>
    [RelayCommand]
    private void CloseSidebar() => IsSidebarOpen = false;
}
