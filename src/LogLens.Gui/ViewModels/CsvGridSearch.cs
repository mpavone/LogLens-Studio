using System.Globalization;
using System.Text;
using LogLens.Core.Csv;
using LogLens.Core.Documents;
using LogLens.Core.Search;
using LogLens.Core.Viewing;
using LogLens.Gui.Grid;

namespace LogLens.Gui.ViewModels;

/// <summary>What a grid search works on, captured on the UI thread (<see cref="CsvGridViewModel.Scope"/>) and used on
/// the thread pool: the document, its record index, the rows shown (all the data records, or the filter's) and the
/// header choice.</summary>
internal readonly record struct GridScope(ITextDocument Document, CsvRecordIndex Index, IRowSource Rows, bool HasHeader);

/// <summary>
/// The search bar, find all and the filter on the CSV grid (Task 9): <see cref="CsvCellSearch"/> applied to a
/// <see cref="GridScope"/>. Find next moves cell by cell (a matching cell is selected, not the match inside it) and
/// skips the records the rows do not show; find all and the filter collect the matching records. Every member reads
/// the document: thread pool only.
/// </summary>
internal static class CsvGridSearch
{
    /// <summary>The column chooser's first choice: every column is searched.</summary>
    public const string AllColumns = "All columns";

    /// <summary>Between the cells of a find-all preview.</summary>
    public const string PreviewSeparator = " │ ";

    /// <summary>Bytes of a record read to find its first match, as <see cref="CsvCellSearch"/> searches it (the
    /// scanner's 16 MiB record limit: a longer record is malformed).</summary>
    private const int MaxRecordBytes = 16 * 1024 * 1024;

    /// <summary>Chars read of each cell for a find-all preview (the preview keeps far fewer).</summary>
    private const int PreviewCellChars = 1024;

    /// <summary>The outcome of a find next: the hit and its view row (null, -1: none), whether the search wrapped,
    /// and the highlighter of the query.</summary>
    public sealed record FindOutcome(CsvCellHit? Hit, long Row, bool Wrapped, TextMatcher Highlighter);

    /// <summary>
    /// The next matching cell after cell (<paramref name="fromRecord"/>, <paramref name="fromColumn"/>) — forward from
    /// that cell's start (pass the caret's column + 1 to leave the caret cell), backward before it — on a record the
    /// rows show, else wrapped around once. <paramref name="fromRecord"/> -1 (no rows) starts at the start or the end.
    /// A <paramref name="highlighter"/> made for the query is reused, else made (validating the query).
    /// </summary>
    /// <exception cref="InvalidSearchPatternException">The query is not usable, or a regex match timed out.</exception>
    public static async Task<FindOutcome> FindAsync(GridScope scope, SearchQuery query, TextMatcher? highlighter, int? column,
        long fromRecord, int fromColumn, bool backward, CancellationToken ct)
    {
        highlighter ??= TextMatcher.Create(query with { RegexTimeout = SearchViewModel.HighlightRegexTimeout });
        if (scope.Rows is SortedRowSource sorted)
            return FindInRowOrder(scope, sorted, highlighter, column, fromRecord, fromColumn, backward, ct);
        // Under a filter only the shown records are searched: one pass, not a search per hidden hit.
        var search = new CsvCellSearch(scope.Document, scope.Index, query, column, scope.HasHeader)
        {
            RecordFilter = scope.Rows is FilteredRowSource rows ? record => Shows(rows, record) : null,
        };
        var found = fromRecord < 0 ? null : await NextShownAsync(search, scope.Rows, fromRecord, fromColumn, backward, ct).ConfigureAwait(false);
        bool wrapped = found is null && fromRecord >= 0;
        found ??= await NextShownAsync(search, scope.Rows, backward ? long.MaxValue : 0, 0, backward, ct).ConfigureAwait(false);
        return found is { } f
            ? new FindOutcome(f.Hit, f.Row, wrapped, highlighter)
            : new FindOutcome(null, -1, wrapped, highlighter);
    }

    /// <summary>Sorted rows: the next matching cell in row order (the rows are not in file order), record by record from
    /// the row of <paramref name="fromRecord"/>, wrapping around once. The sorted rows are few enough to be read one by
    /// one (<see cref="CsvSort.MaxRows"/>).</summary>
    private static FindOutcome FindInRowOrder(GridScope scope, SortedRowSource rows, TextMatcher matcher, int? column,
        long fromRecord, int fromColumn, bool backward, CancellationToken ct)
    {
        long count = rows.RowCount;
        if (count == 0) return new FindOutcome(null, -1, false, matcher);
        long fromRow = fromRecord < 0 ? -1 : rows.RowOfLine(fromRecord);
        if (fromRow >= 0 && rows.DocumentLine(fromRow) != fromRecord) fromRow = -1;   // not shown: from an end
        if (fromRow < 0) (fromRow, fromColumn) = backward ? (count - 1, int.MaxValue) : (0, 0);
        int step = backward ? -1 : 1;
        // The caret row from its column, the other rows, then (wrapped) the rest of the caret row.
        for (long i = 0; i <= count; i++)
        {
            ct.ThrowIfCancellationRequested();
            long row = ((fromRow + step * i) % count + count) % count;
            long record = rows.DocumentLine(row);
            if (record < 0) continue;
            bool wrapped = backward ? row > fromRow || i == count : row < fromRow || i == count;
            var cells = CsvRecordReader.Read(scope.Document, scope.Index, record, CsvCellSearch.MaxCellChars, MaxRecordBytes);
            var hits = CsvCellSearch.Matches(cells, matcher, column);
            CsvCellHit? hit = null;
            foreach (var h in hits)
            {
                bool wanted = i == 0 ? (backward ? h.Column < fromColumn : h.Column >= fromColumn)
                    : i == count ? (backward ? h.Column >= fromColumn : h.Column < fromColumn)
                    : true;
                if (!wanted) continue;
                if (!backward) { hit = h; break; }
                hit = h;   // backward: the last one
            }
            if (hit is { } found) return new FindOutcome(found, row, wrapped && fromRecord >= 0, matcher);
        }
        return new FindOutcome(null, -1, fromRecord >= 0, matcher);
    }

    /// <summary>The next hit on a record the rows show, with its row; hits on hidden records are skipped (the search's
    /// <see cref="CsvCellSearch.RecordFilter"/> already leaves a filter's hidden records out).</summary>
    private static async Task<(CsvCellHit Hit, long Row)?> NextShownAsync(CsvCellSearch search, IRowSource rows, long record,
        int column, bool backward, CancellationToken ct)
    {
        while (true)
        {
            var hit = await search.FindNextAsync(record, column, 0, backward, ct).ConfigureAwait(false);
            if (hit is not { } h) return null;
            long row = rows.RowOfLine(h.Record);
            if (row >= 0 && rows.DocumentLine(row) == h.Record) return (h, row);
            // Not shown: continue past the record (backward: before its first cell).
            (record, column) = backward ? (h.Record, 0) : (h.Record + 1, 0);
        }
    }

    private static bool Shows(IRowSource rows, long record)
    {
        long row = rows.RowOfLine(record);
        return row >= 0 && rows.DocumentLine(row) == record;
    }

    /// <summary>Appends the records with a match (in <paramref name="column"/> when given) to
    /// <paramref name="results"/> in order, up to <paramref name="maxRecords"/>; true when capped.</summary>
    /// <exception cref="InvalidSearchPatternException">The query is not usable, or a regex match timed out.</exception>
    public static Task<bool> CollectAsync(GridScope scope, SearchQuery query, int? column, FilteredRowSource results,
        IProgress<double>? progress, long maxRecords, CancellationToken ct) =>
        new CsvCellSearch(scope.Document, scope.Index, query, column, scope.HasHeader)
            .CollectAsync(results, progress, ct, maxRecords);

    /// <summary>The first matching cell of <paramref name="record"/> (in <paramref name="column"/> when given); null
    /// when none (the record changed, or the regex was too slow on it).</summary>
    public static CsvCellHit? FirstHit(GridScope scope, long record, TextMatcher matcher, int? column)
    {
        var cells = CsvRecordReader.Read(scope.Document, scope.Index, record, CsvCellSearch.MaxCellChars, MaxRecordBytes);
        try
        {
            var hits = CsvCellSearch.Matches(cells, matcher, column);
            return hits.Count > 0 ? hits[0] : null;
        }
        catch (InvalidSearchPatternException)
        {
            return null;
        }
    }

    /// <summary>A find-all preview: the record's cells (as the grid shows them) joined with
    /// <see cref="PreviewSeparator"/>, cut to <see cref="FindAllViewModel.MaxPreviewChars"/> around the first hit. The
    /// joining stops once <see cref="FindAllViewModel.MaxPreviewChars"/> chars follow the first hit (or, without one,
    /// <see cref="MaxPreviewJoinChars"/> were joined): a wide record is not joined whole.</summary>
    public static string Preview(GridScope scope, long record, TextMatcher? matcher)
    {
        var cells = CsvRecordReader.Read(scope.Document, scope.Index, record, PreviewCellChars).Cells;
        var text = new StringBuilder();
        var hits = new List<SearchHit>();
        int start = -1, length = 0;
        for (int c = 0; c < cells.Count; c++)
        {
            if (c > 0) text.Append(PreviewSeparator);
            string cell = CsvColumns.Display(cells[c].Text);
            if (start < 0 && matcher is not null && FirstMatch(matcher, cell, record, hits) is { } hit)
                (start, length) = (text.Length + hit.MatchStart, hit.MatchLength);
            text.Append(cell);
            int enough = start >= 0 ? start + length + FindAllViewModel.MaxPreviewChars : MaxPreviewJoinChars;
            if (text.Length >= enough) break;
        }
        return FindAllViewModel.MakePreview(text.ToString(), Math.Max(0, start), length);
    }

    /// <summary>Chars of a record joined for a preview when no cell has a hit.</summary>
    private const int MaxPreviewJoinChars = 4 * FindAllViewModel.MaxPreviewChars;

    private static SearchHit? FirstMatch(TextMatcher matcher, string cell, long record, List<SearchHit> hits)
    {
        hits.Clear();
        try
        {
            matcher.Matches(cell, hits, record);
        }
        catch (InvalidSearchPatternException)
        {
            return null;   // regex too slow on this cell: no hit to centre on
        }
        return hits.Count > 0 ? hits[0] : null;
    }

    /// <summary>A find-all item's label: "Record {n}", n the data row number (M4/M10).</summary>
    public static string Label(long record, bool hasHeader) =>
        string.Create(CultureInfo.InvariantCulture, $"Record {CsvGridView.DataRowOfRecord(record, hasHeader):N0}");
}
