using LogLens.Core.Viewing;
using System.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LogLens.Gui.TextView;

namespace LogLens.Gui.ViewModels;

/// <summary>
/// Find all and the filtered view of a tab: <see cref="RunFindAllCommand"/> searches with the search bar's query,
/// <see cref="FilterEnabled"/> swaps <see cref="Rows"/> between all lines and the matching lines (the gutter keeps the
/// real line numbers; a JSON Lines formatted view shows the whole records of the matching lines), keeping the current
/// line in view and the selection where its line is shown.
/// </summary>
public partial class DocumentViewModel
{
    private bool _filterEnabled;

    /// <summary>The find-all panel of this tab.</summary>
    public FindAllViewModel FindAll { get; }

    /// <summary>Shows only the find-all results (<see cref="FindAllViewModel.Results"/>); cannot be set without results,
    /// and turns off when a find-all ends without any.
    /// The filter is a snapshot: lines appended later (follow) are not added; a reload or rotation turns it off.</summary>
    public bool FilterEnabled
    {
        get => _filterEnabled;
        set
        {
            // Nothing to show (no run, or a finished run without results): refused, never a blank view.
            if (value && (FindAll.Results is null || (FindAll.Results.RowCount == 0 && !FindAll.IsSearching))) value = false;
            if (_filterEnabled == value)
            {
                OnPropertyChanged();   // a refused change: the toggle shows the real state again
                return;
            }
            _filterEnabled = value;
            OnPropertyChanged();
            ShowRows(value ? FilterRows(FindAll.Results!) : _documentRows);
            UpdateCanExport();
        }
    }

    /// <summary>View › Filtered View: toggles <see cref="FilterEnabled"/> (refused without results).</summary>
    [RelayCommand(CanExecute = nameof(IsTextView))]
    private void ToggleFilter() => FilterEnabled = !FilterEnabled;

    /// <summary>Find all with the search bar's query (Alt+Enter, the bar's "Find all" button); an empty pattern opens
    /// the bar instead.</summary>
    [RelayCommand(CanExecute = nameof(IsTextView), AllowConcurrentExecutions = true)]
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
    /// start of the current line (or the nearest shown line after it). Leaving an empty row source (a find-all that is
    /// still searching, or found nothing) uses the position held when it was entered.</summary>
    private void ShowRows(IRowSource next)
    {
        var old = Rows;
        if (ReferenceEquals(old, next)) return;
        var place = old.RowCount == 0 && _heldPlace is { } held ? held : PlaceIn(old);
        _heldPlace = next.RowCount == 0 ? place : null;

        Rows = next;   // resets the view state; the view takes the new rows
        Release(old);

        var anchor = RowPosition(next, place.Anchor);
        var caret = RowPosition(next, place.Caret);
        if (place.CaretOnPage && anchor is { } a && caret is { } c)
        {
            SelectCentered(a, c);
            return;
        }
        long count = next.RowCount;
        if (count == 0) return;
        long row = place.Line < 0 ? 0 : next.RowOfLine(place.Line);
        if (row < 0) row = count - 1;
        SelectCentered(new TextPosition(row, 0), new TextPosition(row, 0));
    }

    /// <summary>A position as a document line and char (-1: no line).</summary>
    private readonly record struct LinePosition(long Line, int CharIndex);

    /// <summary>Where the user is, in document lines: the selection, whether the caret is on the page, the current line.</summary>
    private readonly record struct Place(LinePosition Anchor, LinePosition Caret, bool CaretOnPage, long Line);

    /// <summary>The place kept while an empty row source is shown.</summary>
    private Place? _heldPlace;

    private Place PlaceIn(IRowSource rows)
    {
        long top = Math.Max(0, Math.Min(TopRow, rows.RowCount - 1));
        var caret = SelectionCaret;
        bool caretOnPage = _visibleRows <= 0 || (caret.Row >= top && caret.Row < top + _visibleRows);
        return new Place(
            new LinePosition(rows.DocumentLine(SelectionAnchor.Row), SelectionAnchor.CharIndex),
            new LinePosition(rows.DocumentLine(caret.Row), caret.CharIndex),
            caretOnPage,
            rows.DocumentLine(caretOnPage ? caret.Row : top));
    }

    /// <summary>The position in <paramref name="rows"/> showing the same line and char; null when that line is hidden.</summary>
    private static TextPosition? RowPosition(IRowSource rows, LinePosition p)
    {
        if (p.Line < 0) return null;
        long row = rows.RowOfLine(p.Line);
        return row >= 0 && rows.DocumentLine(row) == p.Line ? new TextPosition(row, p.CharIndex) : null;
    }

    /// <summary>Reload or rotation: the results' line numbers mean nothing now. The view goes back to all lines
    /// (the position kept across the reload is then the top of the file).</summary>
    private void DropFindAllResults()
    {
        _heldPlace = null;
        if (_filterEnabled)
        {
            _filterEnabled = false;
            OnPropertyChanged(nameof(FilterEnabled));
            var old = Rows;
            Rows = _documentRows;
            Release(old);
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
        UpdateCanExport();   // filtered rows may have arrived
        switch (e.PropertyName)
        {
            case nameof(FindAllViewModel.Results) when _filterEnabled:
                // New results replace the filtered rows (a new numbering); none: back to all lines.
                if (FindAll.Results is { } results) ShowRows(FilterRows(results));
                else FilterEnabled = false;
                break;
            case nameof(FindAllViewModel.IsOpen) when !FindAll.IsOpen:
                FilterEnabled = false;   // the panel holds the filter toggle
                break;
            case nameof(FindAllViewModel.IsSearching) when _filterEnabled && !FindAll.IsSearching
                                                          && FindAll.Results is { RowCount: 0 }:
                FilterEnabled = false;   // no results, no filter (spec): never a blank view
                break;
        }
    }
}
