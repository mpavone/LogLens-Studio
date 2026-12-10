using System.Text;
using MLogPad.Core.Documents;
using MLogPad.Core.Tests.TestSupport;

namespace MLogPad.Core.Tests;

public class LineStreamerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<LogDocument> OpenIndexed(string path)
    {
        var doc = LogDocument.Open(path, new LogDocumentOptions { MonitorChanges = false });
        await doc.WaitForIndexAsync(Ct);
        return doc;
    }

    private static List<(long Line, string Text)> Stream(ITextDocument doc, long first, long count, int bufferSize,
        int stopAfter = int.MaxValue)
    {
        var lines = new List<(long, string)>();
        long returned = LineStreamer.ReadLines(doc, first, count, (line, text) =>
        {
            lines.Add((line, text.ToString()));
            return lines.Count < stopAfter;
        }, bufferSize, Ct);
        Assert.Equal(lines.Count, returned);
        return lines;
    }

    private static List<(long Line, string Text)> ExpectedFromGetLine(ITextDocument doc, long first, long count)
    {
        var lines = new List<(long, string)>();
        for (long i = first; i < Math.Min(doc.LineCount, first + count); i++) lines.Add((i, doc.GetLine(i, int.MaxValue).Text));
        return lines;
    }

    public static TheoryData<string, string> Contents => new()
    {
        { "one\r\ntwo\nthree", "utf-8" },
        { "a\n\nb\n", "utf-8" },
        { "", "utf-8" },
        { "\n", "utf-8" },
        { "x\r\n", "utf-8" },
        { "a\rb\nc\r", "utf-8" },
        { "é\r\nü\n€ end", "utf-8-bom" },
        { "α\r\nβ\n\nγ", "utf-16le" },
        { "α\r\nβ\n\nγ", "utf-16be" },
    };

    private static Encoding EncodingNamed(string name) => name switch
    {
        "utf-8" => new UTF8Encoding(false),
        "utf-8-bom" => new UTF8Encoding(true),
        "utf-16le" => new UnicodeEncoding(false, true),
        _ => new UnicodeEncoding(true, true),
    };

    [Theory]
    [MemberData(nameof(Contents))]
    public async Task WholeDocument_MatchesGetLine_ForEveryBufferSize(string content, string encoding)
    {
        using var f = TempFile.WithText(content, EncodingNamed(encoding));
        using var doc = await OpenIndexed(f.Path);
        var expected = ExpectedFromGetLine(doc, 0, long.MaxValue);

        foreach (int bufferSize in new[] { 4, 7, 64, LineStreamer.DefaultBufferSize })
            Assert.Equal(expected, Stream(doc, 0, long.MaxValue, bufferSize));
    }

    [Fact]
    public async Task OddUtf16Tail_MatchesGetLine()
    {
        var bytes = new UnicodeEncoding(false, true).GetPreamble().Concat(Encoding.Unicode.GetBytes("ab\ncd")).Append((byte)'x').ToArray();
        using var f = TempFile.WithBytes(bytes);
        using var doc = await OpenIndexed(f.Path);

        Assert.Equal(ExpectedFromGetLine(doc, 0, long.MaxValue), Stream(doc, 0, long.MaxValue, 64));
    }

    [Fact]
    public async Task Range_DeliversOnlyThoseLinesWithTheirNumbers()
    {
        using var f = TempFile.WithText("l0\nl1\nl2\nl3\nl4\n");
        using var doc = await OpenIndexed(f.Path);

        Assert.Equal([(1L, "l1"), (2L, "l2")], Stream(doc, 1, 2, LineStreamer.DefaultBufferSize));
        Assert.Equal([(3L, "l3"), (4L, "l4")], Stream(doc, 3, 100, 4));
        Assert.Empty(Stream(doc, doc.LineCount, 1, 64));
        Assert.Empty(Stream(doc, 0, 0, 64));
    }

    [Fact]
    public async Task LinesLongerThanTheBuffer_AreDeliveredWhole()
    {
        var longLine = new string('x', 100_000);
        using var f = TempFile.WithText($"short\n{longLine}\r\nafter\n{longLine}");
        using var doc = await OpenIndexed(f.Path);

        var lines = Stream(doc, 0, long.MaxValue, 64);

        Assert.Equal([(0L, "short"), (1L, longLine), (2L, "after"), (3L, longLine)], lines);
    }

    [Fact]
    public async Task ReturningFalse_Stops()
    {
        using var f = TempFile.WithText("a\nb\nc\nd\n");
        using var doc = await OpenIndexed(f.Path);

        Assert.Equal([(0L, "a"), (1L, "b")], Stream(doc, 0, long.MaxValue, 64, stopAfter: 2));
    }

    [Fact]
    public async Task Cancellation_Throws()
    {
        using var f = TempFile.WithText("a\nb\n");
        using var doc = await OpenIndexed(f.Path);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() => LineStreamer.ReadLines(doc, 0, 2, (_, _) => true, cts.Token));
    }
}
