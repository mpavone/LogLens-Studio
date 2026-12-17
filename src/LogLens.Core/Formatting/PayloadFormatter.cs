using System.Collections;
using System.Text;

namespace LogLens.Core.Formatting;

/// <summary>A JSON or XML payload found in a line: <see cref="Start"/> and <see cref="Length"/> are char indexes
/// into the line; <see cref="Lines"/> is the formatter's output for it (no errors: only complete payloads qualify).</summary>
public sealed record FormattedPayload(DocumentFormat Format, int Start, int Length, IReadOnlyList<string> Lines);

/// <summary>
/// "Format line": finds the longest complete JSON object/array or XML element inside one line and formats it.
/// <para>
/// Cheap extent scanners run first, from each <c>{</c>, <c>[</c> and element-starting <c>&lt;</c> within the first
/// <see cref="MaxScanChars"/> chars: JSON brackets are matched aware of strings, escapes and comments, and a bracket
/// pair holding a char outside strings and comments that JSON cannot hold there (e.g. a letter other than those of
/// <c>true</c>/<c>false</c>/<c>null</c>, as in log tags like <c>[pool-1]</c>) is rejected with every pair around it;
/// XML tags are balanced
/// (names matched) aware of quoted attribute values, comments, CDATA and processing instructions. One scan resolves
/// every candidate it meets outside strings/markup (their scans would run in step with it: same matches, same
/// failure), so only candidates hidden in strings, attribute values or comments start a scan of their own, and those
/// inside the longest extent found so far are skipped. A search for a closer (<c>*/</c>, <c>--&gt;</c>, <c>]]&gt;</c>,
/// <c>?&gt;</c>, a quote) that found none is remembered for the run, so a later scan reaching it from further on fails
/// at once instead of searching to the end of the line again. Candidates inside a range an XML scan skips as opaque (a
/// comment, CDATA section, processing instruction or quoted attribute value) are marked as met and never start a scan.
/// Two safety nets bound the work on shapes nobody thought of: at most <see cref="MaxScans"/> scans run (e.g. a
/// megabyte of <c>{}</c> pairs), and the chars examined by all scans and closer searches together are capped at
/// <see cref="WorkPerChar"/> × the scanned length + <see cref="WorkSlack"/>; when either is hit the search stops and
/// keeps the extents found so far. The real formatter then runs on the longest extents
/// only, at most <see cref="MaxAttempts"/> of them, longest first (ties: leftmost); the first that formats without
/// error wins.
/// </para>
/// </summary>
public static class PayloadFormatter
{
    /// <summary>Only the first this many chars of a line are searched.</summary>
    public const int MaxScanChars = 16 * 1024 * 1024;

    /// <summary>The most extent scans started per line (see the class remarks).</summary>
    internal const int MaxScans = 10_000;

    /// <summary>Chars the scans may examine per scanned char (see the class remarks).</summary>
    internal const int WorkPerChar = 8;

    /// <summary>Chars the scans may examine on top of <see cref="WorkPerChar"/> × the scanned length.</summary>
    internal const int WorkSlack = 64 * 1024;

    /// <summary>The most extents handed to the real formatter, longest first.</summary>
    internal const int MaxAttempts = 4;

    private static readonly UTF8Encoding Utf8 = new(false);

    /// <summary>The longest JSON value / XML element in <paramref name="line"/>, formatted; null when none.
    /// <b>Call it off the UI thread:</b> on a long line it scans up to <see cref="MaxScanChars"/> chars and runs the
    /// formatter synchronously.</summary>
    public static FormattedPayload? TryFormat(string line, FormatOptions options)
    {
        ArgumentNullException.ThrowIfNull(line);
        ArgumentNullException.ThrowIfNull(options);
        ReadOnlySpan<char> text = line.AsSpan(0, Math.Min(line.Length, MaxScanChars));
        var best = new Longest(MaxAttempts);
        var budget = new WorkBudget((long)WorkPerChar * text.Length + WorkSlack);
        new JsonScanner(best, budget).Run(text);
        new XmlScanner(best, budget).Run(text);
        foreach (Extent extent in best.Extents)
        {
            List<string>? lines = Format(line.AsSpan(extent.Start, extent.Length), extent.Format, options);
            if (lines is not null) return new FormattedPayload(extent.Format, extent.Start, extent.Length, lines);
        }
        return null;
    }

    private static List<string>? Format(ReadOnlySpan<char> payload, DocumentFormat format, FormatOptions options)
    {
        byte[] utf8 = new byte[Utf8.GetByteCount(payload)];
        Utf8.GetBytes(payload, utf8);
        var source = SourceText.FromUtf8(utf8);
        var sink = new PayloadSink();
        Task run = format == DocumentFormat.Json
            ? new JsonFormatter().FormatAsync(source, sink, options, null, CancellationToken.None)
            : new XmlFormatter().FormatAsync(source, sink, options, null, CancellationToken.None);
        run.GetAwaiter().GetResult();
        return sink.Failed ? null : sink.Lines;
    }

    private readonly record struct Extent(DocumentFormat Format, int Start, int Length);

    /// <summary>The longest extents offered (length descending, then start ascending), at most a fixed count.</summary>
    private sealed class Longest(int capacity)
    {
        private readonly List<Extent> _extents = new(capacity + 1);

        public IReadOnlyList<Extent> Extents => _extents;

        /// <summary>True when <paramref name="index"/> lies inside the longest extent so far.</summary>
        public bool InLongest(int index) =>
            _extents.Count > 0 && index >= _extents[0].Start && index < _extents[0].Start + _extents[0].Length;

        public void Offer(DocumentFormat format, int start, int end)
        {
            var extent = new Extent(format, start, end - start);
            int at = _extents.Count;
            while (at > 0 && Before(extent, _extents[at - 1])) at--;
            if (at >= capacity) return;
            _extents.Insert(at, extent);
            if (_extents.Count > capacity) _extents.RemoveAt(capacity);
        }

        private static bool Before(Extent a, Extent b) => a.Length > b.Length || a.Length == b.Length && a.Start < b.Start;
    }

    /// <summary>The chars the scans may still examine, shared by both scanners of one call.</summary>
    private sealed class WorkBudget(long chars)
    {
        public long Remaining { get; private set; } = chars;

        public bool Exhausted => Remaining <= 0;

        public void Spend(long chars) => Remaining -= chars;
    }

    /// <summary>Runs scans from the unresolved candidates left to right, within <see cref="MaxScans"/> and the
    /// <see cref="WorkBudget"/>.</summary>
    private abstract class Scanner(Longest best, WorkBudget budget)
    {
        protected Longest Best { get; } = best;

        /// <summary>Candidates already met by a scan (their outcome is known).</summary>
        protected BitArray Resolved { get; private set; } = new(0);

        /// <summary>Per closer, the lowest index a search for it started from and found none (this run).</summary>
        private readonly Dictionary<string, int> _noCloserFrom = new(StringComparer.Ordinal);

        public void Run(ReadOnlySpan<char> text)
        {
            Resolved = new BitArray(text.Length);
            _noCloserFrom.Clear();
            int scans = 0;
            for (int i = 0; i < text.Length && scans < MaxScans && !budget.Exhausted; i++)
            {
                if (Resolved[i] || !IsCandidate(text, i)) continue;
                if (Best.InLongest(i)) continue;   // inside the longest extent so far
                scans++;
                int stop = Scan(text, i);
                budget.Spend(Math.Max(1, stop - i));
            }
        }

        protected abstract bool IsCandidate(ReadOnlySpan<char> text, int i);

        /// <summary>The index of the first <paramref name="closer"/> at or after <paramref name="from"/>, -1 when
        /// none; a failed search is remembered, so searches from there on fail without scanning.</summary>
        protected int FindCloser(ReadOnlySpan<char> text, int from, string closer)
        {
            if (_noCloserFrom.TryGetValue(closer, out int none) && from >= none) return -1;
            int at = from >= text.Length ? -1 : text[from..].IndexOf(closer, StringComparison.Ordinal);
            budget.Spend(at >= 0 ? at : text.Length - from);
            if (at >= 0) return from + at;
            _noCloserFrom[closer] = _noCloserFrom.TryGetValue(closer, out none) ? Math.Min(none, from) : from;
            return -1;
        }

        /// <summary>Scans from candidate <paramref name="start"/> until it closes or fails; offers every extent closed
        /// on the way and marks every candidate met. Returns the index it stopped at (closer searches are counted
        /// separately).</summary>
        protected abstract int Scan(ReadOnlySpan<char> text, int start);
    }

    private sealed class JsonScanner(Longest best, WorkBudget budget) : Scanner(best, budget)
    {
        private readonly List<int> _open = [];

        protected override bool IsCandidate(ReadOnlySpan<char> text, int i) => text[i] is '{' or '[';

        protected override int Scan(ReadOnlySpan<char> text, int start)
        {
            _open.Clear();
            bool inString = false;
            for (int i = start; i < text.Length; i++)
            {
                char c = text[i];
                if (inString)
                {
                    if (c == '\\') i++;
                    else if (c == '"') inString = false;
                    continue;
                }
                switch (c)
                {
                    case '"':
                        inString = true;
                        break;
                    case '{' or '[':
                        _open.Add(i);
                        Resolved[i] = true;
                        break;
                    case '}' or ']':
                        int open = _open[^1];
                        if (text[open] != (c == '}' ? '{' : '[')) return i;   // mismatch: every open candidate fails
                        _open.RemoveAt(_open.Count - 1);
                        Best.Offer(DocumentFormat.Json, open, i + 1);
                        if (_open.Count == 0) return i;
                        break;
                    case '/':
                        if (i + 1 >= text.Length || text[i + 1] != '*') return i;   // "//" runs to the line end
                        int close = FindCloser(text, i + 2, "*/");
                        if (close < 0) return i;
                        i = close + 1;
                        break;
                    default:
                        if (!IsJsonChar(c)) return i;   // not JSON: every open pair fails
                        break;
                }
            }
            return text.Length;
        }

        /// <summary>A char JSON can hold outside strings and comments besides brackets and quotes.</summary>
        private static bool IsJsonChar(char c) =>
            c is ',' or ':' or '-' or '+' or '.' or 'E' or 't' or 'r' or 'u' or 'e' or 'f' or 'a' or 'l' or 's' or 'n'
            || char.IsAsciiDigit(c) || char.IsWhiteSpace(c);
    }

    private sealed class XmlScanner(Longest best, WorkBudget budget) : Scanner(best, budget)
    {
        private readonly List<(int Start, int NameStart, int NameLength)> _open = [];

        protected override bool IsCandidate(ReadOnlySpan<char> text, int i) =>
            text[i] == '<' && i + 1 < text.Length && IsNameStart(text[i + 1]);

        protected override int Scan(ReadOnlySpan<char> text, int start)
        {
            _open.Clear();
            int i = start;
            while (true)
            {
                int lt = text[i..].IndexOf('<');
                if (lt < 0) return text.Length;                       // unclosed
                i += lt;
                ReadOnlySpan<char> rest = text[i..];
                if (rest.StartsWith("<!--")) { if (!Skip(text, ref i, 4, "-->")) return i; continue; }
                if (rest.StartsWith("<![CDATA[")) { if (!Skip(text, ref i, 9, "]]>")) return i; continue; }
                if (rest.StartsWith("<?")) { if (!Skip(text, ref i, 2, "?>")) return i; continue; }
                if (rest.StartsWith("</"))
                {
                    int nameStart = i + 2, nameEnd = NameEnd(text, nameStart);
                    var top = _open[^1];
                    if (!text.Slice(nameStart, nameEnd - nameStart).SequenceEqual(text.Slice(top.NameStart, top.NameLength)))
                        return i;                                     // mismatch: every open candidate fails
                    int gt = nameEnd;
                    while (gt < text.Length && char.IsWhiteSpace(text[gt])) gt++;
                    if (gt >= text.Length || text[gt] != '>') return i;
                    _open.RemoveAt(_open.Count - 1);
                    Best.Offer(DocumentFormat.Xml, top.Start, gt + 1);
                    if (_open.Count == 0) return gt;
                    i = gt + 1;
                    continue;
                }
                if (!IsCandidate(text, i)) return i;                  // a lone '<' or a DOCTYPE: not an element
                Resolved[i] = true;
                int tagStart = i, nameFrom = i + 1, nameTo = NameEnd(text, nameFrom);
                int end = TagEnd(text, nameTo, out bool empty);
                if (end < 0) return i;
                if (empty)
                {
                    Best.Offer(DocumentFormat.Xml, tagStart, end);
                    if (_open.Count == 0) return end;
                }
                else
                {
                    _open.Add((tagStart, nameFrom, nameTo - nameFrom));
                }
                i = end;
            }
        }

        /// <summary>Moves past <paramref name="closer"/> searched from <c>i + skip</c>; false when it is missing.</summary>
        private bool Skip(ReadOnlySpan<char> text, ref int i, int skip, string closer)
        {
            int at = FindCloser(text, i + skip, closer);
            if (at < 0) return false;
            MarkOpaque(text, i + skip, at);
            i = at + closer.Length;
            return true;
        }

        /// <summary>The index just past the tag's <c>&gt;</c> (quoted values skipped), -1 when the tag does not end
        /// or holds a <c>&lt;</c>; <paramref name="empty"/>: it ends with <c>/&gt;</c>.</summary>
        private int TagEnd(ReadOnlySpan<char> text, int i, out bool empty)
        {
            empty = false;
            for (; i < text.Length; i++)
            {
                char c = text[i];
                if (c is '"' or '\'')
                {
                    int close = FindCloser(text, i + 1, c == '"' ? "\"" : "'");
                    if (close < 0) return -1;
                    MarkOpaque(text, i + 1, close);
                    i = close;
                }
                else if (c == '<')
                {
                    return -1;
                }
                else if (c == '>')
                {
                    empty = text[i - 1] == '/';
                    return i + 1;
                }
            }
            return -1;
        }

        /// <summary>Marks the candidates in <c>text[from..to)</c>, an opaque range a scan skipped, as met: they never
        /// start a scan of their own.</summary>
        private void MarkOpaque(ReadOnlySpan<char> text, int from, int to)
        {
            for (int i = from; i < to; i++)
            {
                int lt = text[i..to].IndexOf('<');
                if (lt < 0) return;
                i += lt;
                Resolved[i] = true;
            }
        }

        private static int NameEnd(ReadOnlySpan<char> text, int i)
        {
            while (i < text.Length && (IsNameStart(text[i]) || char.IsAsciiDigit(text[i]) || text[i] is '-' or '.')) i++;
            return i;
        }

        private static bool IsNameStart(char c) => char.IsAsciiLetter(c) || c is '_' or ':' || c > 0x7F;
    }

    /// <summary>Collects the formatter's lines in memory; any error disqualifies the payload.</summary>
    private sealed class PayloadSink : IFormatSink
    {
        private readonly MemoryStream _part = new();

        public List<string> Lines { get; } = [];

        public bool Failed { get; private set; }

        public long LinesWritten => Lines.Count;

        public void WriteLine(ReadOnlySpan<byte> utf8, int depth, long sourceOffset) => Lines.Add(Utf8.GetString(utf8));

        public void WriteLinePart(ReadOnlySpan<byte> utf8) => _part.Write(utf8);

        public void EndLine(int depth, long sourceOffset)
        {
            Lines.Add(Utf8.GetString(_part.GetBuffer(), 0, (int)_part.Length));
            _part.SetLength(0);
        }

        public void BeginRecord(long sourceLine)
        {
        }

        public void WriteError(FormatError error, string formatName) => Failed = true;

        public void CopyRaw(ReadOnlySpan<byte> utf8, long sourceOffset) => Failed = true;   // only after an error
    }
}
