using System.Collections.Immutable;
using System.Globalization;
using LogLens.Core.Formatting;
using LogLens.Core.Viewing;

namespace LogLens.Gui.ViewModels;

/// <summary>
/// The JSON Lines formatted view works per record (spec "JSON Lines records"): the gutter labels each record's first line
/// with its source line number, the status shows the top line's record, go to line takes source lines, the filter keeps
/// whole records, find all lists one item per record and bookmarks are records, kept by source line. Plain JSON and XML
/// formatted views and ordinary tabs work per line (<see cref="CopyRecords"/> is null).
/// </summary>
public partial class DocumentViewModel
{
    private ImmutableSortedSet<long> _recordBookmarks = ImmutableSortedSet<long>.Empty;   // source lines

    /// <summary>The gutter labels: the records of a JSON Lines formatted view; null (line numbers) otherwise.</summary>
    public ILineLabels? LineLabels => CopyRecords;

    /// <summary>The rows of the filter: the find-all results, expanded to whole records in a JSON Lines formatted view.</summary>
    private IRowSource FilterRows(FilteredRowSource results) =>
        CopyRecords is { } records ? new RecordRowSource(results, records) : results;

    /// <summary>Status "record N / M": N the source line (1-based) of the top line's record, M the records so far.</summary>
    private void UpdateRecordStatus()
    {
        if (CopyRecords is not { } records) return;
        long sourceLine = records.SourceLineOf(TopLine);
        Status.Record = string.Create(CultureInfo.InvariantCulture,
            $"record {(sourceLine < 0 ? 0 : sourceLine + 1):N0} / {records.Count:N0}");
    }

    /// <summary>Go to line on a JSON Lines formatted view: the first line of 1-based source line
    /// <paramref name="oneBasedLine"/>'s record; a source line without a record (empty or blank) moves nothing.</summary>
    private Task<bool> GoToRecord(RecordMap records, long oneBasedLine)
    {
        CancelGoToLine();
        long line = Math.Max(1, oneBasedLine);
        long first = records.FirstLineOfSourceLine(line - 1);
        if (first < 0)
        {
            Status.Navigation = string.Create(CultureInfo.InvariantCulture, $"Line {line:N0} is not a record");
            return Task.FromResult(false);
        }
        return GoTo(first, 0, 0);
    }

    /// <summary>Bookmarks the caret's record (by its source line), or removes its bookmark.</summary>
    private void ToggleRecordBookmark(RecordMap records, long line)
    {
        long sourceLine = records.SourceLineOf(line);
        if (sourceLine < 0) return;
        SetRecordBookmarks(_recordBookmarks.Contains(sourceLine) ? _recordBookmarks.Remove(sourceLine) : _recordBookmarks.Add(sourceLine));
    }

    private void SetRecordBookmarks(ImmutableSortedSet<long> sourceLines)
    {
        _recordBookmarks = sourceLines;
        ShowRecordBookmarks();
    }

    /// <summary>Shows the record bookmarks on the first lines of their records (those formatted so far).</summary>
    private void ShowRecordBookmarks()
    {
        if (CopyRecords is not { } records) return;
        var lines = ImmutableSortedSet.CreateBuilder<long>();
        foreach (long sourceLine in _recordBookmarks)
        {
            long first = records.FirstLineOfSourceLine(sourceLine);
            if (first >= 0) lines.Add(first);
        }
        if (!lines.SetEquals(_bookmarks)) SetBookmarks(lines.ToImmutable());
    }

    /// <summary>The line bookmark navigation starts from: the first line of the caret line's record.</summary>
    private long BookmarkOrigin(long caretLine)
    {
        if (CopyRecords is not { } records || caretLine < 0) return caretLine;
        long record = records.RecordIndexOf(caretLine);
        return record < 0 ? caretLine : records.RangeOf(record).First;
    }

    /// <summary>The row source is no longer shown: a record filter stops following its find-all.</summary>
    private static void Release(IRowSource rows) => (rows as RecordRowSource)?.Dispose();
}
