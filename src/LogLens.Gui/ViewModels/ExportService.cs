using LogLens.Core.Csv;
using LogLens.Core.Viewing;
using System.Diagnostics;
using System.Text;
using LogLens.Core.Documents;
using LogLens.Gui.Settings;
using LogLens.Gui.TextView;

namespace LogLens.Gui.ViewModels;

/// <summary>An export refused or aborted for a reason the user is told (the target is the open document, the lines
/// changed meanwhile, a line too long to decode).</summary>
public sealed class ExportException(string message) : Exception(message);

/// <summary>
/// Writes rows of a view (a selection, the filtered lines) to a new file, on the thread pool. The text is the decoded
/// line content (as copy takes it): UTF-8 without BOM, every written line ended with <c>\n</c> — so a non-empty
/// export always ends with <c>\n</c>, also when the selection ends inside its last row (the copy text plus a final
/// <c>\n</c>); a selection ending at the start of its last row writes nothing for that row. Char indexes on the first and last row refer to the display text, as
/// in <see cref="SelectionText"/>: a line truncated for display is written whole (re-read with no cap), and an index at
/// or beyond its displayed end stands for the end of the full line.
/// The text goes to a temporary file next to the target (so the final move is a rename on the same volume), moved
/// over the target when complete. Cancellation, an I/O error or a change of the rows (reload, rotation, another
/// filter: <see cref="IRowSource.Version"/> or the document generation) deletes the temporary file and leaves the
/// target untouched. The open document itself is never a valid target (compared as full paths).
/// Folded rows are written as the contiguous lines they stand for, as copy takes them
/// (<see cref="SelectionText.Unfold"/>): a collapsed row writes its whole node.
/// </summary>
public static class ExportService
{
    internal const string SameFileMessage = "Cannot export to the open document itself — choose another file.";
    internal const string ChangedMessage =
        "The lines changed during the export (the file was reloaded or the view changed). Nothing was written.";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>Exports rows <paramref name="firstRow"/>..<paramref name="lastRow"/> (whole lines, each ended with
    /// <c>\n</c>) of the rows' current version.</summary>
    /// <returns>The number of lines written.</returns>
    public static Task<long> ExportAsync(ITextDocument doc, IRowSource rows, long firstRow, long lastRow,
        string targetPath, IProgress<double>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rows);
        return ExportAsync(doc, rows, rows.Version, new TextPosition(firstRow, 0),
            new TextPosition(lastRow, TextPosition.LineEnd), targetPath, progress, ct);
    }

    /// <summary>Exports the text between <paramref name="start"/> and <paramref name="end"/> (in either order) of rows
    /// numbered by <paramref name="version"/>. Progress (rows done / rows, 0..1) is reported at most once per
    /// <paramref name="progressInterval"/> (default 100 ms). <paramref name="wrapStream"/> (test seam) wraps the
    /// temporary file's stream.</summary>
    /// <returns>The number of lines written (a last row contributing nothing is not counted).</returns>
    /// <exception cref="ExportException">The target is the document; the rows changed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public static Task<long> ExportAsync(ITextDocument doc, IRowSource rows, long version, TextPosition start,
        TextPosition end, string targetPath, IProgress<double>? progress, CancellationToken ct,
        TimeSpan? progressInterval = null, Func<Stream, Stream>? wrapStream = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        if (start > end) (start, end) = (end, start);
        string target = RecentFileList.FullPath(targetPath);
        if (doc is LogDocument ld && RecentFileList.PathComparer.Equals(target, RecentFileList.FullPath(ld.Path)))
            return Task.FromException<long>(new ExportException(SameFileMessage));
        var interval = progressInterval ?? TimeSpan.FromMilliseconds(100);
        return Task.Run(() => Export(doc, rows, version, start, end, target, progress, interval, wrapStream, ct), ct);
    }

    private static long Export(ITextDocument doc, IRowSource rows, long version, TextPosition start, TextPosition end,
        string target, IProgress<double>? progress, TimeSpan interval, Func<Stream, Stream>? wrapStream,
        CancellationToken ct)
    {
        Func<long> generation = doc is LogDocument ld ? () => ld.Generation : static () => 0;
        long gen = generation();
        rows = SelectionText.Unfold(doc, rows, ref start, ref end);   // folded rows: the lines they stand for, as copy
        if (rows.Version != version) throw new ExportException(ChangedMessage);
        var (temp, stream) = CreateTemp(target);
        try
        {
            long lines;
            using (stream)
            {
                // The writer is the only buffer (the stream has none), so a failed write leaves nothing to flush.
                var writer = new StreamWriter(wrapStream?.Invoke(stream) ?? stream, Utf8NoBom, 1 << 16);
                lines = WriteRows(doc, rows, version, start, end, writer, progress, interval, ct);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }
            if (rows.Version != version || generation() != gen) throw new ExportException(ChangedMessage);
            ct.ThrowIfCancellationRequested();
            File.Move(temp, target, overwrite: true);
            return lines;
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    private static long WriteRows(ITextDocument doc, IRowSource rows, long version, TextPosition start,
        TextPosition end, StreamWriter writer, IProgress<double>? progress, TimeSpan interval, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var nextReport = interval;
        double total = end.Row - start.Row + 1;
        long written = 0;
        for (long row = start.Row; row <= end.Row; row++)
        {
            ct.ThrowIfCancellationRequested();
            if (rows.Version != version || row >= rows.RowCount) throw new ExportException(ChangedMessage);
            if (progress is not null && ((row - start.Row) & 255) == 0 && row > start.Row && clock.Elapsed >= nextReport)
            {
                progress.Report((row - start.Row) / total);
                nextReport = clock.Elapsed + interval;
            }
            if (row == end.Row && row > start.Row && end.CharIndex == 0) break;   // the selection ends at its start
            long docLine = rows.DocumentLine(row);
            if (docLine < 0 || !doc.TryGetLine(docLine, out var shown, VisibleLineCache.MaxDisplayBytes))
                throw new ExportException(ChangedMessage);

            int from = row == start.Row ? start.CharIndex : 0;
            int to = row == end.Row ? end.CharIndex : TextPosition.LineEnd;
            string text = shown.Text;
            if (shown.IsTruncated)
            {
                // Indexes at the end of the displayed part mean the end of the full line.
                if (from >= text.Length) from = TextPosition.LineEnd;
                if (to >= text.Length) to = TextPosition.LineEnd;
                if (to == TextPosition.LineEnd && from != TextPosition.LineEnd)
                {
                    if (!doc.TryGetLine(docLine, out var full, int.MaxValue)) throw new ExportException(ChangedMessage);
                    if (full.IsTruncated)
                        throw new ExportException($"Line {docLine + 1:N0} is too long to export (over 2 GB).");
                    text = full.Text;
                }
            }
            from = Math.Min(from, text.Length);
            int length = Math.Max(0, Math.Min(to, text.Length) - from);
            writer.Write(text.AsSpan(from, length));
            writer.Write('\n');
            written++;
        }
        return written;
    }

    /// <summary>
    /// Exports the raw record text of the grid rows <paramref name="firstRow"/>..<paramref name="lastRow"/> of
    /// <paramref name="rows"/> (numbered by <paramref name="version"/>; <see cref="IRowSource.DocumentLine"/> is a record
    /// index of <paramref name="index"/>), the header record first when <paramref name="includeHeader"/> (the
    /// caller passes whether the grid's dialect has a header: the index may be shared with a dialect that differs
    /// only in that). Each record's bytes (its own line ending included) are decoded with the index's
    /// encoding and written as UTF-8 without BOM, streamed through a bounded buffer; a last record without a line
    /// ending gets one (the file's own: the last break seen, <c>\n</c> by default) only when another record follows. Written to a temporary file, moved over the target when
    /// complete, as <see cref="ExportAsync(ITextDocument, IRowSource, long, TextPosition, TextPosition, string, IProgress{double}?, CancellationToken, TimeSpan?, Func{Stream, Stream}?)"/>.
    /// </summary>
    /// <returns>The number of data rows written (the header record not counted).</returns>
    /// <exception cref="ExportException">The target is the document; the rows or the index changed.</exception>
    public static Task<long> ExportRecordsAsync(ITextDocument doc, CsvRecordIndex index, IRowSource rows, long version,
        long firstRow, long lastRow, bool includeHeader, string target, IProgress<double>? progress,
        CancellationToken ct, Func<Stream, Stream>? wrapStream = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        if (firstRow > lastRow) (firstRow, lastRow) = (lastRow, firstRow);
        string full = RecentFileList.FullPath(target);
        if (doc is LogDocument ld && RecentFileList.PathComparer.Equals(full, RecentFileList.FullPath(ld.Path)))
            return Task.FromException<long>(new ExportException(SameFileMessage));
        return Task.Run(() => ExportRecords(doc, index, rows, version, firstRow, lastRow, includeHeader, full,
            progress, wrapStream, ct), ct);
    }

    private static long ExportRecords(ITextDocument doc, CsvRecordIndex index, IRowSource rows, long version,
        long firstRow, long lastRow, bool includeHeader, string target, IProgress<double>? progress,
        Func<Stream, Stream>? wrapStream, CancellationToken ct)
    {
        Func<long> generation = doc is LogDocument ld ? () => ld.Generation : static () => 0;
        long gen = generation();
        if (rows.Version != version) throw new ExportException(ChangedMessage);
        var (temp, stream) = CreateTemp(target);
        try
        {
            long written;
            using (stream)
            {
                var writer = new StreamWriter(wrapStream?.Invoke(stream) ?? stream, Utf8NoBom, 1 << 16);
                try
                {
                    written = WriteRecords(doc, index, rows, version, firstRow, lastRow,
                        includeHeader, writer, progress, ct);
                }
                catch (Exception e) when (e is ObjectDisposedException or ArgumentOutOfRangeException)
                {
                    throw new ExportException(ChangedMessage);   // the index was replaced and disposed meanwhile
                }
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }
            if (rows.Version != version || generation() != gen) throw new ExportException(ChangedMessage);
            ct.ThrowIfCancellationRequested();
            File.Move(temp, target, overwrite: true);
            return written;
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    private static long WriteRecords(ITextDocument doc, CsvRecordIndex index, IRowSource rows, long version,
        long firstRow, long lastRow, bool header, StreamWriter writer, IProgress<double>? progress, CancellationToken ct)
    {
        var decoder = index.Encoding.Encoding.GetDecoder();
        var bytes = new byte[1 << 16];
        var chars = new char[index.Encoding.Encoding.GetMaxCharCount(bytes.Length)];
        var clock = Stopwatch.StartNew();
        var nextReport = TimeSpan.FromMilliseconds(100);
        double total = lastRow - firstRow + 1;
        long written = 0;
        bool endsInBreak = true;   // nothing written yet: nothing to terminate
        string lineBreak = "\n";    // the file's own, as last seen
        char previous = '\0';

        void WriteRecord(long record)
        {
            if (!endsInBreak) writer.Write(lineBreak);
            long start = index.RecordStart(record), end = index.RecordEnd(record);
            if (start < 0 || end < start) throw new ExportException(ChangedMessage);
            decoder.Reset();
            for (long offset = start; offset < end;)
            {
                ct.ThrowIfCancellationRequested();
                int want = (int)Math.Min(bytes.Length, end - offset);
                if (doc.ReadBytes(offset, bytes.AsSpan(0, want)) != want) throw new ExportException(ChangedMessage);
                offset += want;
                int n = decoder.GetChars(bytes, 0, want, chars, 0, flush: offset >= end);
                if (n == 0) continue;
                writer.Write(chars, 0, n);
                char last = chars[n - 1];
                char before = n > 1 ? chars[n - 2] : previous;
                endsInBreak = last is '\n' or '\r';
                if (last == '\n') lineBreak = before == '\r' ? "\r\n" : "\n";
                else if (last == '\r') lineBreak = "\r";
                previous = last;
            }
        }

        if (header)
        {
            if (rows.Version != version || index.RecordCount == 0) throw new ExportException(ChangedMessage);
            WriteRecord(0);
        }
        for (long row = firstRow; row <= lastRow; row++)
        {
            ct.ThrowIfCancellationRequested();
            if (rows.Version != version || row >= rows.RowCount) throw new ExportException(ChangedMessage);
            if (progress is not null && ((row - firstRow) & 63) == 0 && row > firstRow && clock.Elapsed >= nextReport)
            {
                progress.Report(written / total);
                nextReport = clock.Elapsed + TimeSpan.FromMilliseconds(100);
            }
            long record = rows.DocumentLine(row);
            if (record < 0) throw new ExportException(ChangedMessage);
            WriteRecord(record);
            written++;
        }
        return written;
    }

    /// <summary>Copies <paramref name="from"/> (which another handle may still write) to <paramref name="target"/> the
    /// way exports are written: into a temporary file next to the target, moved over it once complete. A failure
    /// leaves an existing target as it was, and a target that is a link to another file replaces the link, never
    /// writing through it.</summary>
    internal static void CopyFile(string from, string target, Func<Stream, Stream>? wrapStream = null)
    {
        var (temp, stream) = CreateTemp(target);
        try
        {
            using (stream)
            {
                using var input = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
                input.CopyTo(wrapStream?.Invoke(stream) ?? stream, 1 << 16);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, target, overwrite: true);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    /// <summary><c>&lt;target&gt;.tmp</c>, or a unique name next to it when that file exists (never overwritten).</summary>
    private static (string Path, FileStream Stream) CreateTemp(string target)
    {
        string path = target + ".tmp";
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return (path, new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 0));
            }
            catch (IOException) when (attempt < 10 && File.Exists(path))
            {
                path = $"{target}.{Guid.NewGuid():N}.tmp";
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine($"ExportService: cannot delete {path}: {e.Message}");
        }
    }
}
