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
/// <see cref="MaxScanChars"/> chars: JSON brackets are matched aware of strings and escapes, XML tags are balanced
/// (names matched) aware of quoted attribute values, comments, CDATA and processing instructions. One scan resolves
/// every candidate it meets outside strings/markup (their scans would run in step with it: same matches, same
/// failure), so only candidates hidden in strings, attribute values or comments start a scan of their own, and those
/// inside the longest extent found so far are skipped. At most <see cref="MaxScans"/> scans run, which bounds the work
/// on pathological lines (e.g. a megabyte of <c>{}</c> pairs). The real formatter then runs on the longest extents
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

    /// <summary>The most extents handed to the real formatter, longest first.</summary>
    internal const int MaxAttempts = 4;

    private static readonly UTF8Encoding Utf8 = new(false);

    /// <summary>The longest JSON value / XML element in <paramref name="line"/>, formatted; null when none.</summary>
    public static FormattedPayload? TryFormat(string line, FormatOptions options)
    {
        ArgumentNullException.ThrowIfNull(line);
        ArgumentNullException.ThrowIfNull(options);
        ReadOnlySpan<char> text = line.AsSpan(0, Math.Min(line.Length, MaxScanChars));
        var best = new Longest(MaxAttempts);
        new JsonScanner(best).Run(text);
        new XmlScanner(best).Run(text);
        foreach (Extent extent in best.Extents)
        {
            List<string>? lines = Format(line.AsSpan(extent.Start, extent.Length), extent.Format, options);
            if (lines is not null) return new FormattedPayload(extent.Format, extent.Start, extent.Length, lines);
        }
        return null;
    }

    private static List<string>? Format(ReadOnlySpan<char> payload, DocumentFormat format, FormatOptions options)
    {
        var source = SourceText.FromUtf8(Utf8.GetBytes(payload.ToArray()));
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

    /// <summary>Runs scans from the unresolved candidates left to right, within <see cref="MaxScans"/>.</summary>
    private abstract class Scanner(Longest best)
    {
        protected Longest Best { get; } = best;

        /// <summary>Candidates already met by a scan (their outcome is known).</summary>
        protected BitArray Resolved { get; private set; } = new(0);

        public void Run(ReadOnlySpan<char> text)
        {
            Resolved = new BitArray(text.Length);
            int scans = 0;
            for (int i = 0; i < text.Length && scans < MaxScans; i++)
            {
                if (Resolved[i] || !IsCandidate(text, i)) continue;
                if (Best.InLongest(i)) continue;   // inside the longest extent so far
                scans++;
                Scan(text, i);
            }
        }

        protected abstract bool IsCandidate(ReadOnlySpan<char> text, int i);

        /// <summary>Scans from candidate <paramref name="start"/> until it closes or fails; offers every extent closed
        /// on the way and marks every candidate met.</summary>
        protected abstract void Scan(ReadOnlySpan<char> text, int start);
    }

    private sealed class JsonScanner(Longest best) : Scanner(best)
    {
        private readonly List<int> _open = [];

        protected override bool IsCandidate(ReadOnlySpan<char> text, int i) => text[i] is '{' or '[';

        protected override void Scan(ReadOnlySpan<char> text, int start)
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
                        if (text[open] != (c == '}' ? '{' : '[')) return;   // mismatch: every open candidate fails
                        _open.RemoveAt(_open.Count - 1);
                        Best.Offer(DocumentFormat.Json, open, i + 1);
                        if (_open.Count == 0) return;
                        break;
                }
            }
        }
    }

    private sealed class XmlScanner(Longest best) : Scanner(best)
    {
        private readonly List<(int Start, int NameStart, int NameLength)> _open = [];

        protected override bool IsCandidate(ReadOnlySpan<char> text, int i) =>
            text[i] == '<' && i + 1 < text.Length && IsNameStart(text[i + 1]);

        protected override void Scan(ReadOnlySpan<char> text, int start)
        {
            _open.Clear();
            int i = start;
            while (true)
            {
                int lt = text[i..].IndexOf('<');
                if (lt < 0) return;                                   // unclosed
                i += lt;
                ReadOnlySpan<char> rest = text[i..];
                if (rest.StartsWith("<!--")) { if (!Skip(text, ref i, 4, "-->")) return; continue; }
                if (rest.StartsWith("<![CDATA[")) { if (!Skip(text, ref i, 9, "]]>")) return; continue; }
                if (rest.StartsWith("<?")) { if (!Skip(text, ref i, 2, "?>")) return; continue; }
                if (rest.StartsWith("</"))
                {
                    int nameStart = i + 2, nameEnd = NameEnd(text, nameStart);
                    var top = _open[^1];
                    if (!text.Slice(nameStart, nameEnd - nameStart).SequenceEqual(text.Slice(top.NameStart, top.NameLength)))
                        return;                                       // mismatch: every open candidate fails
                    int gt = nameEnd;
                    while (gt < text.Length && char.IsWhiteSpace(text[gt])) gt++;
                    if (gt >= text.Length || text[gt] != '>') return;
                    _open.RemoveAt(_open.Count - 1);
                    Best.Offer(DocumentFormat.Xml, top.Start, gt + 1);
                    if (_open.Count == 0) return;
                    i = gt + 1;
                    continue;
                }
                if (!IsCandidate(text, i)) return;                    // a lone '<' or a DOCTYPE: not an element
                Resolved[i] = true;
                int tagStart = i, nameFrom = i + 1, nameTo = NameEnd(text, nameFrom);
                int end = TagEnd(text, nameTo, out bool empty);
                if (end < 0) return;
                if (empty)
                {
                    Best.Offer(DocumentFormat.Xml, tagStart, end);
                    if (_open.Count == 0) return;
                }
                else
                {
                    _open.Add((tagStart, nameFrom, nameTo - nameFrom));
                }
                i = end;
            }
        }

        /// <summary>Moves past <paramref name="closer"/> searched from <c>i + skip</c>; false when it is missing.</summary>
        private static bool Skip(ReadOnlySpan<char> text, ref int i, int skip, string closer)
        {
            int at = text[(i + skip)..].IndexOf(closer, StringComparison.Ordinal);
            if (at < 0) return false;
            i += skip + at + closer.Length;
            return true;
        }

        /// <summary>The index just past the tag's <c>&gt;</c> (quoted values skipped), -1 when the tag does not end
        /// or holds a <c>&lt;</c>; <paramref name="empty"/>: it ends with <c>/&gt;</c>.</summary>
        private static int TagEnd(ReadOnlySpan<char> text, int i, out bool empty)
        {
            empty = false;
            for (; i < text.Length; i++)
            {
                char c = text[i];
                if (c is '"' or '\'')
                {
                    int close = text[(i + 1)..].IndexOf(c);
                    if (close < 0) return -1;
                    i += close + 1;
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
