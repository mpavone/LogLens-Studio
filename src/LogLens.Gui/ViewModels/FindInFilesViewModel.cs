using LogLens.Core.Viewing;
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

    // Counters of the running search, for its summary (also written by Stop).
    private int _searched, _started, _skipped, _files, _lines;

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
        try
        {
            FolderSearch.Validate(query);
        }
        catch (InvalidSearchPatternException ex)
        {
            Error = ex.Message;
            return;
        }

        var cts = new CancellationTokenSource();
        _cts = cts;
        IsSearching = true;
        _searched = _started = _skipped = _files = _lines = 0;
        try
        {
            string root = Path.GetFullPath(folder);
            bool subfolders = IncludeSubfolders;
            string patterns = Patterns;
            var token = cts.Token;
            Status = "Listing files…";
            var list = await Task.Run(() => FileFinder.Find(root, patterns, subfolders, token), token);
            if (_cts != cts) return;
            var progress = new Progress<FolderSearchProgress>(p =>
            {
                if (_cts != cts) return;
                _started = Math.Max(_started, p.FileNumber);
                Status = string.Create(CultureInfo.InvariantCulture,
                    $"Searching {p.FileNumber:N0} of {p.FileCount:N0}: {Path.GetFileName(p.Path)} ({(int)(p.Fraction * 100)}%)");
            });
            int fileRow = -1, fileRowNumber = 0, fileRowCount = 0;
            await foreach (var result in new FolderSearch().SearchAsync(list, query, progress, token))
            {
                if (_cts != cts) return;
                _searched = result.FileNumber - 1;   // this file may have more results to come
                string name = Path.GetRelativePath(root, result.Path).Replace(Path.DirectorySeparatorChar, '/');
                if (result.Skipped is { } reason)
                {
                    _skipped++;
                    if (fileRowNumber == result.FileNumber) _files--;   // matches before a failure: the row stays
                    Items.Add(new FindInFilesItem(result.Path, $"{name} — skipped: {reason}", true));
                    fileRowNumber = 0;
                    continue;
                }
                if (fileRowNumber != result.FileNumber)
                {
                    // A new file: its row, updated as its next batches arrive.
                    _files++;
                    fileRowNumber = result.FileNumber;
                    fileRowCount = 0;
                    fileRow = Items.Count;
                    Items.Add(new FindInFilesItem(result.Path, "", true));
                }
                fileRowCount += result.Matches.Count;
                _lines += result.Matches.Count;
                Items[fileRow] = Items[fileRow] with
                {
                    Text = string.Create(CultureInfo.InvariantCulture, $"{name} ({fileRowCount:N0})"),
                };
                foreach (var m in result.Matches) Items.Add(LineItem(result.Path, m));
                if (result.Capped) Note = CappedNote;
            }
            _searched = Note is null ? list.Count : _started;
            Status = Summary(_lines, _files, _searched, _skipped);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Stop wrote the summary.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException or System.Security.SecurityException)
        {
            if (_cts == cts)
            {
                Error = ex.Message;   // the folder itself: missing, not readable, invalid path
                Status = null;
            }
        }
        finally
        {
            if (_cts == cts)
            {
                _cts = null;
                IsSearching = false;
            }
            cts.Dispose();
        }
    }

    /// <summary>A matching line's row: its number and preview; the match columns select it when opened.</summary>
    private static FindInFilesItem LineItem(string path, FileMatch m)
    {
        // Leading indentation is dropped: the preview shows where the line's text starts.
        string preview = DisplayText.ForDisplay(m.Preview).Replace('\t', ' ').TrimStart();
        return new FindInFilesItem(path, string.Create(CultureInfo.InvariantCulture, $"{m.Line + 1}: {preview}"), false,
            m.Line, m.MatchStart, m.MatchLength);
    }

    private static string Summary(int lines, int files, int searched, int skipped) => string.Create(CultureInfo.InvariantCulture,
        $"{lines:N0} matching {(lines == 1 ? "line" : "lines")} in {files:N0} {(files == 1 ? "file" : "files")} " +
        $"({searched:N0} files searched, {skipped:N0} skipped)");

    /// <summary>Stops the running search (the results so far stay) and shows what was searched.</summary>
    [RelayCommand]
    private void Stop()
    {
        var cts = _cts;
        if (cts is null) return;
        _cts = null;
        cts.Cancel();
        IsSearching = false;
        // The file being searched when stopped does not count.
        Status = StoppedPrefix + Summary(_lines, _files, Math.Max(_searched, _started - 1), _skipped);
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
