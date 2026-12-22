using LogLens.Core.Documents;

namespace LogLens.Gui.ViewModels;

/// <summary>The Format Line panel of a tab: it formats the payload of the current line and follows the selection. A
/// switch between the plain and the formatted view carries the panel over, on the line matching the one it showed.</summary>
public partial class DocumentViewModel
{
    /// <summary>The Format Line panel of this tab.</summary>
    public FormatLineViewModel FormatLine { get; }

    /// <summary>UI thread: the document line of the caret, or of the selection's first row; -1 when there are no rows.</summary>
    private long CurrentFormatLine()
    {
        var rows = Rows;
        long row = SelectionAnchor == SelectionCaret ? SelectionCaret.Row : Math.Min(SelectionAnchor.Row, SelectionCaret.Row);
        return row >= 0 && row < rows.RowCount ? rows.DocumentLine(row) : -1;
    }

    /// <summary>Opens <paramref name="tab"/>'s panel on the line matching the one this tab's panel shows (through the
    /// source line), when it is open; else closes it. This tab's panel is closed.</summary>
    internal void CarryFormatLineTo(DocumentViewModel tab)
    {
        if (!FormatLine.IsOpen)
        {
            tab.FormatLine.CloseCommand.Execute(null);
            return;
        }
        long sourceLine = FormatLineSourceLine();
        var options = FormatLine.Options;
        FormatLine.CloseCommand.Execute(null);
        tab.FormatLine.OpenAt(options, tab.FormatLineTarget(sourceLine), sourceLine);
    }

    /// <summary>The source line of the panel's line (the one it shows, else the caret's; while it waits, the one it
    /// waits for).</summary>
    private long FormatLineSourceLine()
    {
        if (FormatLine.PendingSourceLine is { } pending) return pending;
        long line = FormatLine.Line >= 0 ? FormatLine.Line : CurrentFormatLine();
        if (line < 0) return 0;
        return FormattedFrom is null ? line : SourceLineOf(line);
    }

    /// <summary>The panel's target for <paramref name="sourceLine"/> in this tab: the line itself in a plain tab; in a
    /// formatted tab the first line of its record (JSON Lines), else the formatted line holding the source line's first
    /// token (its offset is read on the thread pool), through the same exact maps as the top line. It gives the line
    /// once the copy has it whole (the next line started, or formatting ended).</summary>
    private Func<bool, long?> FormatLineTarget(long sourceLine)
    {
        Func<long?> map;
        if (FormattedFrom is not { } source) map = () => sourceLine;
        else if (CopyRecords is not null) map = MapRecordOfSourceLine(sourceLine);
        else
        {
            var offset = Task.Run(() => FirstTokenOffset(source.Document, sourceLine));
            // Ask the maps again once the offset is known (a complete copy raises no more session updates).
            _ = offset.ContinueWith(_ => _dispatcher.Post(() => FormatLine.Retry(resolve: true)), TaskScheduler.Default);
            Func<long?>? byOffset = null;
            map = () =>
            {
                if (!offset.IsCompleted) return null;
                byOffset ??= MapSourceOffset(offset.IsCompletedSuccessfully ? offset.Result : 0);
                return byOffset();
            };
        }
        long? line = null;
        return resolve =>
        {
            if (line is null && resolve) line = map();
            return line is { } l && LineWritten(l) ? l : null;
        };
    }

    /// <summary>Thread pool: the byte offset of the first non-blank char of <paramref name="line"/> (its start when blank
    /// or unknown; the line is read up to 64 KiB).</summary>
    internal static long FirstTokenOffset(ITextDocument doc, long line)
    {
        if (!doc.TryGetLine(Math.Max(0, line), out var text)) return 0;
        int blanks = 0;
        while (blanks < text.Text.Length && char.IsWhiteSpace(text.Text[blanks])) blanks++;
        if (blanks == text.Text.Length) blanks = 0;
        return Math.Max(0, text.StartOffset) + (long)blanks * doc.Encoding.CodeUnitSize;
    }

    /// <summary>Whether the document has <paramref name="line"/> whole: a formatted copy still being written only once the
    /// next line started.</summary>
    private bool LineWritten(long line)
    {
        long count = Document.LineCount;
        if (Session is { } session && !FormattingEnded(session)) return line < count - 1;
        return line < count || line == 0;
    }
}
