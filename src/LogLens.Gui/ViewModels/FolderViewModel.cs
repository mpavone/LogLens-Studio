using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LogLens.Core.Files;

namespace LogLens.Gui.ViewModels;

/// <summary>One row of the Folder tab: the parent folder (<c>..</c>), a subfolder or a file.</summary>
public sealed record FolderEntry(string Name, string FullPath, bool IsDirectory, bool IsParent, long Size, DateTime Modified)
{
    /// <summary>"..", "name/" for a folder, the name for a file.</summary>
    public string DisplayName => IsParent ? ".." : IsDirectory ? Name + "/" : Name;

    /// <summary>The size of a file (1024-based units), empty for a folder.</summary>
    public string SizeText => IsDirectory ? "" : Core.Files.SizeText.Human(Size);

    /// <summary>Last-modified local time of a file, empty for a folder.</summary>
    public string ModifiedText => IsDirectory ? "" : Modified.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
}

/// <summary>
/// The Folder tab of the sidebar (File › Open Folder…): the entries of one folder — <c>..</c> (unless a root), its
/// subfolders, then its files, each sorted by name ignoring case; hidden and system entries are not listed. A click on
/// a file opens it (<see cref="OpenEntryCommand"/>); a double-click or Enter (<see cref="EnterEntryCommand"/>) also
/// shows a folder. Listing runs on the thread pool; an unreadable folder shows <see cref="Error"/> and no entries.
/// </summary>
public sealed partial class FolderViewModel(Func<string, Task> openFile) : ObservableObject
{
    private readonly Func<string, Task> _openFile = openFile ?? throw new ArgumentNullException(nameof(openFile));
    private int _listing;   // the latest listing wins

    /// <summary>The folder shown; null before a folder is opened.</summary>
    [ObservableProperty]
    private string? _path;

    /// <summary>Why the folder cannot be listed; null when it was.</summary>
    [ObservableProperty]
    private string? _error;

    public ObservableCollection<FolderEntry> Entries { get; } = [];

    /// <summary>Lists <paramref name="folder"/> (full path).</summary>
    public async Task ShowAsync(string folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        string full = System.IO.Path.GetFullPath(folder);
        int listing = ++_listing;
        List<FolderEntry>? entries = null;
        string? error = null;
        try
        {
            entries = await Task.Run(() => List(full));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            error = ex.Message;
        }
        if (listing != _listing) return;
        Path = full;
        Error = error;
        Entries.Clear();
        foreach (var e in entries ?? []) Entries.Add(e);
    }

    private static List<FolderEntry> List(string folder)
    {
        var dir = new DirectoryInfo(folder);
        FileFinder.CheckReadable(folder);   // missing or unreadable: an error, not an empty list
        var options = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = false };
        var children = dir.EnumerateFileSystemInfos("*", options).ToList();
        var list = new List<FolderEntry>();
        if (dir.Parent is { } parent) list.Add(new FolderEntry("..", parent.FullName, true, true, 0, default));
        list.AddRange(children.OfType<DirectoryInfo>()
            .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .Select(d => new FolderEntry(d.Name, d.FullName, true, false, 0, default)));
        list.AddRange(children.OfType<FileInfo>()
            .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .Select(f => new FolderEntry(f.Name, f.FullName, false, false, f.Length, f.LastWriteTime)));
        return list;
    }

    /// <summary>Click: opens a file in a tab; a folder is only selected.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task OpenEntry(FolderEntry? entry) =>
        entry is { IsDirectory: false } ? _openFile(entry.FullPath) : Task.CompletedTask;

    /// <summary>Double-click or Enter: shows a folder, opens a file.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task EnterEntry(FolderEntry? entry) => entry switch
    {
        null => Task.CompletedTask,
        { IsDirectory: true } => ShowAsync(entry.FullPath),
        _ => _openFile(entry.FullPath),
    };

    /// <summary>Lists the folder again.</summary>
    [RelayCommand]
    private Task Refresh() => Path is { } p ? ShowAsync(p) : Task.CompletedTask;
}
