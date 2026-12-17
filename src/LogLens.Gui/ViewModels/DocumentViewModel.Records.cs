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
    /// <paramref name="oneBasedLine"/>'s record. A source line without a record (empty or blank) moves nothing and says
    /// so; a line the formatter has not reached yet is gone to once it has (the status says "Waiting for formatting…";
    /// Esc, another go-to or scrolling cancel the wait). A line past the end of a fully read source goes to the last
    /// record, as a plain view goes to the last line.</summary>
    private Task<bool> GoToRecord(RecordMap records, long oneBasedLine)
    {
        CancelGoToLine();
        long sourceLine = Math.Max(1, oneBasedLine) - 1;
        long first = RecordFirstLine(records, sourceLine);
        if (first >= 0 && first < Document.LineCount) return GoTo(first, 0, 0);
        if (first == NotARecord) return Task.FromResult(SayNotARecord(sourceLine));
        var pending = new PendingGoTo(0, recordSourceLine: sourceLine);
        _pendingGoTo = pending;
        Status.Navigation = WaitingForFormattingNotice;
        if (first >= 0) ContinueGoToLine();   // formatted, not in the copy document yet: waits for it
        return pending.Done.Task;
    }

    public const string WaitingForFormattingNotice = "Waiting for formatting… (Esc to cancel)";

    private const long NotARecord = -1;
    private const long NotFormattedYet = -2;

    /// <summary>The first formatted line of <paramref name="sourceLine"/>'s record; <see cref="NotARecord"/> when the
    /// line is known to make no record (below the last record, blank, or formatting ended); <see cref="NotFormattedYet"/>
    /// while the formatter may still reach it.</summary>
    private long RecordFirstLine(RecordMap records, long sourceLine)
    {
        long first = records.FirstLineOfSourceLine(sourceLine);
        if (first >= 0) return first;
        long count = records.Count;
        long lastFirst = count > 0 ? records.RangeOf(count - 1).First : -1;
        if (count > 0 && sourceLine < records.SourceLineOf(lastFirst)) return NotARecord;   // records come in source order
        var session = Session!;
        if (session.StopReason is not null || session.Completion.IsCompleted) return NotARecord;   // formatting ended
        if (!session.IsComplete) return NotFormattedYet;   // the first pass goes on
        // Following the source: the line is a record to come unless it is blank or past the end.
        var source = FormattedFrom!.Document;
        if (sourceLine >= source.LineCount) return !source.IsIndexComplete ? NotFormattedYet : count > 0 ? lastFirst : NotARecord;
        if (!source.TryGetLine(sourceLine, out var text, maxBytes: 4096)) return NotFormattedYet;
        return !text.IsTruncated && string.IsNullOrWhiteSpace(text.Text) ? NotARecord : NotFormattedYet;
    }

    /// <summary>A go-to waiting for its record: true once the record's first line is known (the go-to goes on as one of
    /// that line); a line known to make no record ends the go-to, and so does a tab without records (cancelled: it
    /// cannot know the record's line).</summary>
    private bool ContinueRecordGoTo(PendingGoTo pending)
    {
        if (CopyRecords is not { } records)
        {
            CancelGoToLine();
            return false;
        }
        long first = RecordFirstLine(records, pending.RecordSourceLine);
        if (first == NotFormattedYet) return false;
        if (first == NotARecord)
        {
            _pendingGoTo = null;
            pending.Done.TrySetResult(SayNotARecord(pending.RecordSourceLine));
            return false;
        }
        pending.Line = first;
        pending.RecordSourceLine = -1;
        pending.AwaitCopy = true;
        Status.Navigation = WaitingForIndexNotice;   // until the copy document has the line
        return true;
    }

    private bool SayNotARecord(long sourceLine)
    {
        Status.Navigation = string.Create(CultureInfo.InvariantCulture, $"Line {sourceLine + 1:N0} is not a record");
        return false;
    }

    /// <summary>The user scrolled: a go-to still waiting for its record gives up (like the formatted view's pending top).</summary>
    private void CancelRecordGoTo()
    {
        if (_pendingGoTo is { RecordSourceLine: >= 0 }) CancelGoToLine();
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
