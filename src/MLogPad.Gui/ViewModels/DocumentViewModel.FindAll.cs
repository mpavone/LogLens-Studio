using System.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MLogPad.Gui.TextView;

namespace MLogPad.Gui.ViewModels;

/// <summary>
/// Find all and the filtered view of a tab: <see cref="RunFindAllCommand"/> searches with the search bar's query,
/// <see cref="FilterEnabled"/> swaps <see cref="Rows"/> between all lines and the matching lines (the gutter keeps the
/// real line numbers), keeping the current line in view and the selection where its line is shown.
/// </summary>
public partial class DocumentViewModel
{
    private bool _filterEnabled;

    /// <summary>The find-all panel of this tab.</summary>
    public FindAllViewModel FindAll { get; }

    /// <summary>Shows only the find-all results (<see cref="FindAllViewModel.Results"/>); cannot be set without results.
    /// The filter is a snapshot: lines appended later (follow) are not added; a reload or rotation turns it off.</summary>
    public bool FilterEnabled
    {
        get => _filterEnabled;
        set
        {
            if (value && FindAll.Results is null) value = false;
            if (_filterEnabled == value)
            {
                OnPropertyChanged();   // a refused change: the toggle shows the real state again
                return;
            }
            _filterEnabled = value;
            OnPropertyChanged();
            ShowRows(value ? FindAll.Results! : _documentRows);
        }
    }

    /// <summary>Find all with the search bar's query (Alt+Enter, the bar's "Find all" button); an empty pattern opens
    /// the bar instead.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task RunFindAll()
    {
        if (Search.CurrentQuery() is not { } query)
        {
            Search.OpenCommand.Execute(null);
            return Task.CompletedTask;
        }
        return FindAll.RunAsync(query);
    }

    /// <summary>Swaps the rows shown. The current line — the caret's when it is on the page, else the top row's — stays
    /// in view (centered); the selection is kept when both its ends are on shown lines, else the caret goes to the
    /// start of the current line (or the nearest shown line after it).</summary>
    private void ShowRows(IRowSource next)
    {
        var old = Rows;
        if (ReferenceEquals(old, next)) return;
        long top = Math.Max(0, Math.Min(TopRow, old.RowCount - 1));
        var anchor = SelectionAnchor;
        var caret = SelectionCaret;
        bool caretOnPage = _visibleRows <= 0 || (caret.Row >= top && caret.Row < top + _visibleRows);
        long line = old.DocumentLine(caretOnPage ? caret.Row : top);
        var mappedAnchor = Map(old, next, anchor);
        var mappedCaret = Map(old, next, caret);

        Rows = next;   // resets the view state; the view takes the new rows

        if (caretOnPage && mappedAnchor is { } a && mappedCaret is { } c)
        {
            SelectCentered(a, c);
            return;
        }
        long count = next.RowCount;
        if (count == 0) return;
        long row = line < 0 ? 0 : next.RowOfLine(line);
        if (row < 0) row = count - 1;
        SelectCentered(new TextPosition(row, 0), new TextPosition(row, 0));
    }

    /// <summary>The position in <paramref name="to"/> showing the same line and char; null when that line is hidden.</summary>
    private static TextPosition? Map(IRowSource from, IRowSource to, TextPosition p)
    {
        long line = from.DocumentLine(p.Row);
        if (line < 0) return null;
        long row = to.RowOfLine(line);
        return row >= 0 && to.DocumentLine(row) == line ? new TextPosition(row, p.CharIndex) : null;
    }

    /// <summary>Reload or rotation: the results' line numbers mean nothing now. The view goes back to all lines
    /// (the position kept across the reload is then the top of the file).</summary>
    private void DropFindAllResults()
    {
        if (_filterEnabled)
        {
            _filterEnabled = false;
            OnPropertyChanged(nameof(FilterEnabled));
            Rows = _documentRows;
        }
        FindAll.Clear();
    }

    /// <summary>A new search-bar query cancels a running find-all (its results stay until the next run).</summary>
    private void OnSearchPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SearchViewModel.Pattern) or nameof(SearchViewModel.Regex)
            or nameof(SearchViewModel.MatchCase) or nameof(SearchViewModel.WholeWord))
            FindAll.Cancel();
    }

    private void OnFindAllPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(FindAllViewModel.Results) when _filterEnabled:
                // New results replace the filtered rows (a new numbering); none: back to all lines.
                if (FindAll.Results is { } results) ShowRows(results);
                else FilterEnabled = false;
                break;
            case nameof(FindAllViewModel.IsOpen) when !FindAll.IsOpen:
                FilterEnabled = false;   // the panel holds the filter toggle
                break;
        }
    }
}
