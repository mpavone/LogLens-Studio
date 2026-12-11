using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LogLens.Core.Files;
using LogLens.Core.Search;
using LogLens.Gui.TextView;

namespace LogLens.Gui.ViewModels;

/// <summary>A row of the Find in Files results: a file (<see cref="IsFile"/>: its matching-line count or why it was
/// skipped) or one of its matching lines (1-based number and preview).</summary>
public sealed record FindInFilesItem(string Path, string Text, bool IsFile, long Line = 0, int MatchStart = 0, int MatchLength = 0);

/// <summary>
/// The Find in Files tab of the sidebar: searches the files of <see cref="Folder"/> whose names match
/// <see cref="Patterns"/> (with its subfolders when <see cref="IncludeSubfolders"/>) for <see cref="Pattern"/>, with
/// <see cref="FolderSearch"/>. Results arrive file by file, grouped (a file row, then its lines); at most
/// <see cref="FolderSearch.DefaultMaxMatches"/> lines. <see cref="ActivateCommand"/> opens a file and selects a match.
/// </summary>
public sealed partial class FindInFilesViewModel(
    Func<string, Task<DocumentViewModel?>> openFile, Func<string, Task<string?>> pickFolder) : ObservableObject
{
    public const string NoFolderMessage = "Choose a folder to search";
    public const string NoTextMessage = "Enter the text to find";
    public const string StoppedPrefix = "Stopped: ";
    public const string CappedNote = "Showing the first 100,000 matching lines";

    private readonly Func<string, Task<DocumentViewModel?>> _openFile = openFile ?? throw new ArgumentNullException(nameof(openFile));
    private readonly Func<string, Task<string?>> _pickFolder = pickFolder ?? throw new ArgumentNullException(nameof(pickFolder));
    private CancellationTokenSource? _cts;

    [ObservableProperty] private string _folder = "";
    [ObservableProperty] private string _patterns = "*";
    [ObservableProperty] private bool _includeSubfolders = true;
    [ObservableProperty] private string _pattern = "";
    [ObservableProperty] private bool _regex;
    [ObservableProperty] private bool _matchCase;
    [ObservableProperty] private bool _wholeWord;

    /// <summary>Why the search cannot run (no folder or text, missing folder, invalid regex); null otherwise.</summary>
    [ObservableProperty] private string? _error;

    /// <summary>Progress while searching, then the summary.</summary>
    [ObservableProperty] private string? _status;

    /// <summary><see cref="CappedNote"/> when the results stopped at the cap.</summary>
    [ObservableProperty] private string? _note;

    [ObservableProperty] private bool _isSearching;

    public ObservableCollection<FindInFilesItem> Items { get; } = [];

    /// <summary>Search (Enter in the form): replaces the results; a running search is stopped first.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task Search()
    {
        Stop();
        Items.Clear();
        Note = null;
        Status = null;
        Error = null;
        string folder = Folder.Trim();
        if (folder.Length == 0) { Error = NoFolderMessage; return; }
        if (Pattern.Length == 0) { Error = NoTextMessage; return; }
        var query = new SearchQuery(Pattern, Regex ? SearchMode.Regex : SearchMode.Literal, MatchCase, WholeWord);

        var cts = new CancellationTokenSource();
        _cts = cts;
        IsSearching = true;
        int searched = 0, started = 0, skipped = 0, files = 0, lines = 0;
        string root = "";
        try
        {
            root = Path.GetFullPath(folder);
            bool subfolders = IncludeSubfolders;
            string patterns = Patterns;
            Status = "Listing files…";
            var list = await Task.Run(() => FileFinder.Find(root, patterns, subfolders).ToList(), cts.Token);
            var progress = new Progress<FolderSearchProgress>(p =>
            {
                if (_cts != cts) return;
                started = Math.Max(started, p.FileNumber);
                Status = string.Create(CultureInfo.InvariantCulture,
                    $"Searching {p.FileNumber:N0} of {p.FileCount:N0}: {Path.GetFileName(p.Path)}");
            });
            await foreach (var result in new FolderSearch().SearchAsync(list, query, progress, cts.Token))
            {
                if (_cts != cts) return;
                searched = list.IndexOf(result.Path) + 1;   // files are searched in list order
                string name = Path.GetRelativePath(root, result.Path).Replace(Path.DirectorySeparatorChar, '/');
                if (result.Skipped is { } reason)
                {
                    skipped++;
                    Items.Add(new FindInFilesItem(result.Path, $"{name} — skipped: {reason}", true));
                    continue;
                }
                files++;
                lines += result.Matches.Count;
                Items.Add(new FindInFilesItem(result.Path,
                    string.Create(CultureInfo.InvariantCulture, $"{name} ({result.Matches.Count:N0})"), true));
                foreach (var m in result.Matches) Items.Add(LineItem(result.Path, m));
                if (result.Capped) Note = CappedNote;
            }
            if (Note is null) searched = list.Count;
            Status = Summary(lines, files, searched, skipped);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // The file being searched when stopped does not count; the progress may lag behind the results.
            if (_cts == cts || _cts is null) Status = StoppedPrefix + Summary(lines, files, Math.Max(searched, started - 1), skipped);
        }
        catch (InvalidSearchPatternException ex)
        {
            Error = ex.Message;
            Status = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException or System.Security.SecurityException)
        {
            Error = ex.Message;   // the folder itself: missing, not readable, invalid path
            Status = null;
        }
        finally
        {
            if (_cts == cts) _cts = null;
            if (_cts is null) IsSearching = false;
            cts.Dispose();
        }
    }

    /// <summary>A matching line's row; the match is kept only when within the line text (cut at the display cap).</summary>
    private static FindInFilesItem LineItem(string path, FileMatch m)
    {
        int start = m.MatchStart, length = m.MatchLength;
        if (start + length > m.LineText.Length) (start, length) = (0, 0);
        // Leading indentation is dropped: the preview shows where the line's text starts.
        string preview = FindAllViewModel.MakePreview(DisplayText.ForDisplay(m.LineText), start, length).TrimStart();
        return new FindInFilesItem(path, string.Create(CultureInfo.InvariantCulture, $"{m.Line + 1}: {preview}"), false,
            m.Line, start, length);
    }

    private static string Summary(int lines, int files, int searched, int skipped) => string.Create(CultureInfo.InvariantCulture,
        $"{lines:N0} matching {(lines == 1 ? "line" : "lines")} in {files:N0} {(files == 1 ? "file" : "files")} " +
        $"({searched:N0} files searched, {skipped:N0} skipped)");

    /// <summary>Stops the running search (the results so far stay).</summary>
    [RelayCommand]
    private void Stop()
    {
        var cts = _cts;
        if (cts is null) return;
        _cts = null;
        cts.Cancel();
        IsSearching = false;
    }

    /// <summary>Click on a result: opens its file (or selects its tab); a line also selects its match, centered.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task Activate(FindInFilesItem? item)
    {
        if (item is null) return;
        var tab = await _openFile(item.Path);
        if (tab is null || item.IsFile) return;
        await tab.GoToMatch(item.Line, item.MatchStart, item.MatchLength);
    }

    /// <summary>Browse…: picks the folder to search.</summary>
    [RelayCommand]
    private async Task Browse()
    {
        if (await _pickFolder("Find in Files") is { } folder) Folder = folder;
    }
}
