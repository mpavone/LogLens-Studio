using System.Collections.Concurrent;
using System.Text;
using LogLens.Core.Documents;
using LogLens.Core.Formatting;
using LogLens.Core.Tests.TestSupport;

namespace LogLens.Core.Tests.Formatting;

public class JsonLinesFormatterTests
{
    private static readonly LogDocumentOptions Manual = new() { MonitorChanges = false };
    private static readonly LogDocumentOptions Monitored = new()
    {
        MonitorChanges = true,
        PollInterval = TimeSpan.FromMilliseconds(50),
    };
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<ListSink> Format(string text, Encoding? encoding = null,
        int windowBytes = SourceText.WindowBytes, IProgress<double>? progress = null)
    {
        using var file = TempFile.WithText(text, encoding);
        using var doc = LogDocument.Open(file.Path, Manual);
        var sink = new ListSink();
        await new JsonLinesFormatter().FormatAsync(doc, sink, new FormatOptions(), progress, windowBytes, Ct);
        return sink;
    }

    private static string[] Labels(ListSink sink) =>
        Enumerable.Range(0, sink.Lines.Count).Select(i => sink.Records.Label(i) ?? "").ToArray();

    [Fact]
    public void FormatName_IsJson() => Assert.Equal("JSON", new JsonLinesFormatter().FormatName);

    [Fact]
    public async Task Records_SeparatedByBlankLine()
    {
        var sink = await Format("{\"a\":1}\n{\"b\":2}\n");

        Assert.Equal(["{", "  \"a\": 1", "}", "", "{", "  \"b\": 2", "}"], sink.Lines);
        Assert.Equal(2, sink.Records.Count);
        Assert.Equal("1", sink.Records.Label(0));
        Assert.Equal("2", sink.Records.Label(4));
        Assert.Equal(["1", "", "", "", "2", "", ""], Labels(sink));
        Assert.Equal((0, 4), sink.Records.RangeOf(0));   // the separator belongs to the record before it
        Assert.Equal((4, 3), sink.Records.RangeOf(1));
        Assert.Empty(sink.Errors);
    }

    [Fact]
    public async Task BadLine_MarkedAndCopied_ContinuesWithNext()
    {
        var sink = await Format("{\"a\":1}\nnot json\n{\"c\":3}\n");

        var error = Assert.Single(sink.Errors);
        Assert.Equal(1, error.SourceLine);
        Assert.Equal(9, error.SourceOffset);   // the 'o' of "not"
        // What the writer produced before the error stays (the "n" of the expected literal), as in JsonFormatter.
        Assert.Equal(["{", "  \"a\": 1", "}", "", "n", "⚠ JSON error at line 2, byte 9: unexpected 'o', expected 'null'",
            "not json", "", "{", "  \"c\": 3", "}"], sink.Lines);
        Assert.Equal(3, sink.Records.Count);
        Assert.Equal(["1", "", "", "", "2", "", "", "", "3", "", ""], Labels(sink));
    }

    [Fact]
    public async Task BadLine_KeepsWhatWasWrittenBeforeTheError()
    {
        var sink = await Format("{\"a\":[1, 2 x]}\n");

        Assert.Equal(new FormatError(0, 11, "unexpected 'x', expected ',' or ']'"), Assert.Single(sink.Errors));
        Assert.Equal(["{", "  \"a\": [", "    1,", "    2", sink.Lines[4], "{\"a\":[1, 2 x]}"], sink.Lines);
        Assert.Equal("⚠ JSON error at line 1, byte 11: unexpected 'x', expected ',' or ']'", sink.Lines[4]);
    }

    [Fact]
    public async Task IncompleteLine_ErrorAtItsEnd_CopiedUnchanged()
    {
        var sink = await Format("{\"a\":\r\n[1]\n");

        Assert.Equal(new FormatError(0, 6, "unexpected end of input, expected a value"), sink.Errors[0]);
        Assert.Equal(["{", "  \"a\": ", "⚠ JSON error at line 1, byte 6: unexpected end of input, expected a value",
            "{\"a\":", "", "[", "  1", "]"], sink.Lines);
    }

    [Fact]
    public async Task BlankAndWhitespaceLines_AreSkipped()
    {
        var sink = await Format("\n  \t\r\n{\"a\":1}\n\n \n[2]\n\n");

        Assert.Equal(["{", "  \"a\": 1", "}", "", "[", "  2", "]"], sink.Lines);
        Assert.Equal(["3", "", "", "", "6", "", ""], Labels(sink));
    }

    [Fact]
    public async Task CrLf_AndTrailingLineComment_CrDropped()
    {
        var sink = await Format("{\"a\":1} // note\r\n  [true]\r\n");

        Assert.Equal(["{", "  \"a\": 1", "} // note", "", "[", "  true", "]"], sink.Lines);
        Assert.Empty(sink.Errors);
    }

    [Fact]
    public async Task LastLineWithoutLf_IsARecord()
    {
        var sink = await Format("1\n{\"b\":2}");

        Assert.Equal(["1", "", "{", "  \"b\": 2", "}"], sink.Lines);
        Assert.Equal(2, sink.Records.Count);
    }

    [Fact]
    public async Task LastLineWithoutLf_Incomplete_ErrorAndCopy()
    {
        var sink = await Format("1\n{\"b\":");

        Assert.Equal(new FormatError(1, 7, "unexpected end of input, expected a value"), Assert.Single(sink.Errors));
        Assert.Equal(["1", "", "{", "  \"b\": ", "⚠ JSON error at line 2, byte 7: unexpected end of input, expected a value",
            "{\"b\":"], sink.Lines);
    }

    [Fact]
    public async Task EmptySource_NoRecords()
    {
        var sink = await Format("");
        Assert.Empty(sink.Lines);
        Assert.Equal(0, sink.Records.Count);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(7)]
    public async Task RecordsSpanningWindows_SameOutput(int windowBytes)
    {
        const string text = "{\"a\":[1,2]}\n  \n{\"b\":\"xyz\"}\r\n";
        var whole = await Format(text);
        var split = await Format(text, windowBytes: windowBytes);

        Assert.Equal(whole.Lines, split.Lines);
        Assert.Equal(Labels(whole), Labels(split));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(SourceText.WindowBytes)]
    public async Task BadLineSpanningWindows_CopiedWhole(int windowBytes)
    {
        string bad = "  {\"k\": \"" + new string('v', 40) + "\" oops, \"t\": 1}";
        var sink = await Format("[1]\n" + bad + "\r\n{\"z\":0}", windowBytes: windowBytes);

        Assert.Equal(new FormatError(1, 4 + 51, "unexpected 'o', expected ',' or '}'"), Assert.Single(sink.Errors));
        int copy = sink.Lines.IndexOf(bad);
        Assert.True(copy > 0, "the bad line is copied unchanged");
        Assert.Equal(["", "{", "  \"z\": 0", "}"], sink.Lines[(copy + 1)..]);
        Assert.Equal(3, sink.Records.Count);
        Assert.Equal(2, sink.Records.SourceLineOf(sink.LinesWritten - 1));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(6)]
    [InlineData(SourceText.WindowBytes)]
    public async Task Utf16_BadLineSpanningWindows_CopiedWhole(int windowBytes)
    {
        const string bad = "{\"é\": 1 ��}";
        var sink = await Format("[\"😀\"]\n" + bad + "\n[2]\n", Encoding.Unicode, windowBytes);

        Assert.Single(sink.Errors);
        Assert.Equal(1, sink.Errors[0].SourceLine);
        Assert.Contains(bad, sink.Lines);
        Assert.Equal(["[", "  \"😀\"", "]", ""], sink.Lines[..4]);
        Assert.Equal(["", "[", "  2", "]"], sink.Lines[^4..]);
        Assert.Equal(3, sink.Records.Count);
    }

    [Fact]
    public async Task Utf8Bom_Skipped()
    {
        var sink = await Format("{\"a\":1}\n", new UTF8Encoding(true));
        Assert.Equal(["{", "  \"a\": 1", "}"], sink.Lines);
    }

    [Fact]
    public async Task FormatAsync_ReportsProgressToOne()
    {
        var reports = new ConcurrentQueue<double>();
        await Format("{\"a\":1}\n[2]\n", progress: new SyncProgress(reports.Enqueue));
        Assert.Equal(1, reports.Last());
    }

    [Fact]
    public async Task Follow_AppendsNewRecords()
    {
        using var file = TempFile.WithText("{\"x\":1}\n{\"y\":2}\n");
        using var doc = LogDocument.Open(file.Path, Monitored);
        var sink = new ListSink();
        var formatter = new JsonLinesFormatter();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var follow = formatter.FollowAsync(doc, sink, new FormatOptions(), null, cts.Token);

        await Poll.UntilAsync(() => sink.Records.Count == 2, "the initial records");
        file.AppendText("{\"z\":9}\n");
        await WaitUntil(() => sink.LinesWritten == 11, "the appended record");

        long first = sink.Records.RangeOf(2).First;
        Assert.Equal("3", sink.Records.Label(first));
        Assert.Equal(8, first);

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => follow);
        Assert.Equal(["{", "  \"x\": 1", "}", "", "{", "  \"y\": 2", "}", "", "{", "  \"z\": 9", "}"], sink.Lines);
    }

    [Fact]
    public async Task Follow_PartialLastLine_WaitsForItsLf()
    {
        using var file = TempFile.WithText("[1]\n{\"p\":");
        using var doc = LogDocument.Open(file.Path, Manual);
        var sink = new ListSink();
        var reports = new ConcurrentQueue<double>();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var follow = new JsonLinesFormatter().FollowAsync(doc, sink, new FormatOptions(),
            new SyncProgress(reports.Enqueue), cts.Token);

        await Poll.UntilAsync(() => reports.Contains(1), "the initial pass");
        Assert.Equal(["[", "  1", "]"], sink.Lines);

        file.AppendText("2}\n");
        await doc.CheckForChangesAsync();
        await WaitUntil(() => sink.LinesWritten == 7, "the completed record");

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => follow);
        Assert.Equal(["[", "  1", "]", "", "{", "  \"p\": 2", "}"], sink.Lines);
        Assert.Empty(sink.Errors);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Follow_Utf16_PartialLastLine_WaitsForItsLf(bool bigEndian)
    {
        var encoding = new UnicodeEncoding(bigEndian, byteOrderMark: true);
        // U+010A holds a 0x0A byte that is not an LF code unit.
        using var file = TempFile.WithText("[\"Ċ\"]\n{\"p\":\"Ċ", encoding);
        using var doc = LogDocument.Open(file.Path, Manual);
        var sink = new ListSink();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var follow = new JsonLinesFormatter().FollowAsync(doc, sink, new FormatOptions(), null, 4, cts.Token);
        await Poll.UntilAsync(() => sink.Records.Count == 1, "the initial record");

        file.AppendBytes(encoding.GetBytes("\"}\n"));
        await doc.CheckForChangesAsync();
        await WaitUntil(() => sink.LinesWritten == 7, "the completed record");

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => follow);
        Assert.Equal(["[", "  \"Ċ\"", "]", "", "{", "  \"p\": \"Ċ\"", "}"], sink.Lines);
    }

    [Fact]
    public async Task Follow_BadAppendedLine_MarkedAndCopied()
    {
        using var file = TempFile.WithText("[1]\n");
        using var doc = LogDocument.Open(file.Path, Manual);
        var sink = new ListSink();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var follow = new JsonLinesFormatter().FollowAsync(doc, sink, new FormatOptions(), null, cts.Token);
        await Poll.UntilAsync(() => sink.Records.Count == 1, "the initial record");

        file.AppendText("oops\n[3]\n");
        await doc.CheckForChangesAsync();
        await WaitUntil(() => sink.LinesWritten == 10, "the appended records");

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => follow);
        Assert.Equal(new FormatError(1, 4, "unexpected 'o', expected a value"), Assert.Single(sink.Errors));
        Assert.Equal(["[", "  1", "]", "", sink.Lines[4], "oops", "", "[", "  3", "]"], sink.Lines);
    }

    [Fact]
    public async Task Follow_Rotation_RaisesSourceReset()
    {
        using var file = TempFile.WithText("[1]\n");
        string moved = file.Path + ".1";
        try
        {
            using var doc = LogDocument.Open(file.Path, Manual);
            await doc.WaitForIndexAsync(Ct);
            doc.Follow = true;
            var sink = new ListSink();
            var formatter = new JsonLinesFormatter();
            int resets = 0;
            formatter.SourceReset += (_, _) => Interlocked.Increment(ref resets);
            var follow = formatter.FollowAsync(doc, sink, new FormatOptions(), null, Ct);
            await Poll.UntilAsync(() => sink.Records.Count == 1, "the initial record");

            File.Move(file.Path, moved);
            File.WriteAllText(file.Path, "[2]\n");
            await doc.CheckForChangesAsync();

            await follow.WaitAsync(Timeout, Ct);   // completes normally
            Assert.Equal(1, resets);
        }
        finally
        {
            File.Delete(moved);
        }
    }

    [Fact]
    public async Task Follow_Truncation_RaisesSourceReset()
    {
        using var file = TempFile.WithText("[1]\n[2]\n");
        using var doc = LogDocument.Open(file.Path, Manual);
        await doc.WaitForIndexAsync(Ct);
        var formatter = new JsonLinesFormatter();
        int resets = 0;
        formatter.SourceReset += (_, _) => Interlocked.Increment(ref resets);
        var sink = new ListSink();
        var follow = formatter.FollowAsync(doc, sink, new FormatOptions(), null, Ct);
        await Poll.UntilAsync(() => sink.Records.Count == 2, "the initial records");

        file.Truncate(4);
        await doc.CheckForChangesAsync();

        await follow.WaitAsync(Timeout, Ct);
        Assert.Equal(1, resets);
    }

    [Fact]
    public async Task Follow_Cancelled_EndsWithOperationCanceled()
    {
        using var file = TempFile.WithText("[1]\n");
        using var doc = LogDocument.Open(file.Path, Manual);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var sink = new ListSink();
        var follow = new JsonLinesFormatter().FollowAsync(doc, sink, new FormatOptions(), null, cts.Token);
        await Poll.UntilAsync(() => sink.Records.Count == 1, "the initial record");

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => follow.WaitAsync(Timeout, Ct));
    }

    /// <summary>Waits for <paramref name="condition"/>; tests wait for whole records (lines written), since a record
    /// is begun before its lines are.</summary>
    private static async Task WaitUntil(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail("Timed out waiting for " + what);
            await Task.Delay(10, Ct);
        }
    }

    /// <summary>An <see cref="IProgress{T}"/> that reports on the calling thread (no sync context hop).</summary>
    private sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
