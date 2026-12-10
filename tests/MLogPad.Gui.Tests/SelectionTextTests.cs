using System.Text;
using MLogPad.Core.Documents;
using MLogPad.Core.Text;
using MLogPad.Gui.TextView;

namespace MLogPad.Gui.Tests;

/// <summary>Copy text building off the UI thread: cheap size pre-check, cancellation, row changes.</summary>
public sealed class SelectionTextTests
{
    /// <summary>Lines of <paramref name="lineBytes"/> bytes each (offset = line × lineBytes); the text is the first
    /// <c>min(maxBytes, lineBytes)</c> 'x' chars. Counts reads and calls <see cref="OnRead"/> after each one.</summary>
    private sealed class ScriptedDocument(long lineCount, long lineBytes) : ITextDocument
    {
        public int Reads;
        public Action<int>? OnRead;
        public DetectedEncoding Encoding { get; } = new(TextEncodingKind.Utf8, new UTF8Encoding(false), 0);
        public long ByteLength => lineCount * lineBytes;
        public long LineCount => lineCount;
        public long IndexedBytes => ByteLength;
        public bool IsIndexComplete => true;
        public LineEnding DominantLineEnding => LineEnding.Lf;
        public long LfCount => lineCount;
        public long CrLfCount => 0;
        public (long Line, long Bytes) LongestLine => (0, lineBytes);

        public LineText GetLine(long line, int maxBytes = LineText.DefaultMaxBytes) =>
            TryGetLine(line, out var t, maxBytes) ? t : throw new ArgumentOutOfRangeException(nameof(line));

        public bool TryGetLine(long line, out LineText text, int maxBytes = LineText.DefaultMaxBytes)
        {
            int n = Interlocked.Increment(ref Reads);
            text = default;
            if (line < 0 || line >= lineCount) return false;
            long start = line * lineBytes, content = lineBytes - 1;
            int chars = (int)Math.Min(maxBytes, content);
            text = new LineText(line, start, start + content, start + lineBytes, new string('x', chars), content > maxBytes);
            OnRead?.Invoke(n);
            return true;
        }

        public LineText ReadLineAt(long startOffset, int maxBytes = LineText.DefaultMaxBytes) => GetLine(startOffset / lineBytes, maxBytes);
        public long FindNextLineStart(long byteOffset) => byteOffset;
        public long LineAtOffset(long byteOffset) => byteOffset / lineBytes;
        public int ReadBytes(long offset, Span<byte> destination) => 0;
        public Task WaitForIndexAsync(CancellationToken ct = default) => Task.CompletedTask;
        public event EventHandler<DocumentChangedEventArgs>? Changed { add { } remove { } }
    }

    /// <summary>Rows mapping to document lines <c>row × step</c> (step 1 = identity, 2 = a filtered view).</summary>
    private sealed class Rows(long count, long step = 1) : IRowSource
    {
        public long VersionValue;
        public long RowCount => count;
        public long Version => Interlocked.Read(ref VersionValue);
        public long DocumentLine(long row) => row * step;
        public long RowOfLine(long documentLine) => documentLine / step;
        public event EventHandler? Changed { add { } remove { } }
    }

    private static readonly TextPosition Start = new(0, 0);

    [Fact]
    public void HugeContiguousSelection_IsRefusedWithoutReadingTheLines()
    {
        // 100 lines of 4 MB: 400 MB, at least 100 M chars, over the 33.5 M char limit.
        var doc = new ScriptedDocument(100, 4_000_000);
        var rows = new Rows(100);
        var r = SelectionText.Build(doc, rows, 0, Start, new TextPosition(99, TextPosition.LineEnd),
            SelectionText.MaxClipboardChars, null, CancellationToken.None);
        Assert.True(r.TooLarge);
        Assert.Null(r.Text);
        Assert.True(doc.Reads <= 2, $"{doc.Reads} reads");
    }

    [Fact]
    public void FilteredRows_SkipThePreCheck_ButStillRefuse()
    {
        // Every other line: the byte span is not a lower bound, so the rows are read until the limit is hit.
        var doc = new ScriptedDocument(200, 1_000);
        var rows = new Rows(100, step: 2);
        var r = SelectionText.Build(doc, rows, 0, Start, new TextPosition(99, TextPosition.LineEnd),
            maxChars: 50_000, null, CancellationToken.None);
        Assert.True(r.TooLarge);
        Assert.True(doc.Reads > 2);
    }

    [Fact]
    public void SmallContiguousSelection_PassesThePreCheck()
    {
        var doc = new ScriptedDocument(10, 11);   // 10 chars + LF
        var r = SelectionText.Build(doc, new Rows(10), 0, Start, new TextPosition(9, TextPosition.LineEnd),
            SelectionText.MaxClipboardChars, null, CancellationToken.None);
        Assert.False(r.TooLarge);
        Assert.Equal(string.Join("\n", Enumerable.Repeat(new string('x', 10), 10)), r.Text);
    }

    [Fact]
    public void CancellationMidBuild_Throws()
    {
        var doc = new ScriptedDocument(1_000, 11);
        using var cts = new CancellationTokenSource();
        doc.OnRead = n => { if (n == 10) cts.Cancel(); };
        Assert.Throws<OperationCanceledException>(() => SelectionText.Build(doc, new Rows(1_000), 0, Start,
            new TextPosition(999, TextPosition.LineEnd), SelectionText.MaxClipboardChars, null, cts.Token));
        Assert.True(doc.Reads < 100);
    }

    [Fact]
    public void RowsVersionChangeMidBuild_Aborts()
    {
        var doc = new ScriptedDocument(1_000, 11);
        var rows = new Rows(1_000);
        doc.OnRead = n => { if (n == 10) Interlocked.Increment(ref rows.VersionValue); };
        var r = SelectionText.Build(doc, rows, 0, Start, new TextPosition(999, TextPosition.LineEnd),
            SelectionText.MaxClipboardChars, null, CancellationToken.None);
        Assert.Null(r.Text);
        Assert.False(r.TooLarge);
        Assert.True(doc.Reads < 100);
    }

    [Fact]
    public void Progress_IsReported_ForLongBuilds()
    {
        var doc = new ScriptedDocument(200_000, 11);
        var reports = new List<double>();
        var progress = new SyncProgress(reports.Add);
        var r = SelectionText.Build(doc, new Rows(200_000), 0, Start, new TextPosition(199_999, TextPosition.LineEnd),
            SelectionText.MaxClipboardChars, progress, CancellationToken.None, progressInterval: TimeSpan.Zero);
        Assert.NotNull(r.Text);
        Assert.NotEmpty(reports);
        Assert.All(reports, p => Assert.InRange(p, 0, 1));
        Assert.Equal(reports.OrderBy(p => p), reports);
    }

    private sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
