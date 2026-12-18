using System.Text;
using LogLens.Core.Documents;
using LogLens.Core.Formatting;
using LogLens.Core.Tests.TestSupport;

namespace LogLens.Core.Tests.Formatting;

public class JsonFormatterTests
{
    private static readonly LogDocumentOptions Manual = new() { MonitorChanges = false };
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string DataPath(string name) =>
        Path.Combine(AppContext.BaseDirectory, "Formatting", "Data", name);

    private static async Task<ListSink> Format(string text, int indent = 2, Encoding? encoding = null,
        int windowBytes = SourceText.WindowBytes, ListSink? sink = null, IProgress<double>? progress = null)
    {
        using var file = TempFile.WithText(text, encoding);
        using var doc = LogDocument.Open(file.Path, Manual);
        sink ??= new ListSink();
        var source = new SourceText(doc, 0, windowBytes);
        await new JsonFormatter().FormatAsync(source, sink, new FormatOptions(indent), progress, Ct);
        return sink;
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task Formats_Canonical(int indent)
    {
        using var source = TempFile.WithBytes(File.ReadAllBytes(DataPath("canonical.json")));
        using var doc = LogDocument.Open(source.Path, Manual);
        using var dir = new TempFolder();
        string copy = Path.Combine(dir.Path, "copy.json");
        using (var writer = new FormattedCopyWriter(copy, trackRecords: false))
        {
            await new JsonFormatter().FormatAsync(doc, writer, new FormatOptions(indent), null, Ct);
            writer.Complete();
            Assert.Empty(writer.Errors);
        }
        Assert.Equal(File.ReadAllText(DataPath($"canonical.indent{indent}.txt")), File.ReadAllText(copy));
        Assert.Equal(new byte[] { 0, 1, 1, 2, 2, 1, 1, 0 }, File.ReadAllBytes(copy + ".depth"));
    }

    [Fact]
    public void FormatName_IsJson() => Assert.Equal("JSON", new JsonFormatter().FormatName);

    [Theory]
    [InlineData("{\"a\": 1}", false)]
    [InlineData("{\"a\": \"// not a comment\"}", false)]
    [InlineData("{\"a\": 1 // c\n}", true)]
    [InlineData("/* c */ [1]", true)]
    [InlineData("[1, 2] // trailing", true)]
    public async Task HasComments_TellsWhetherACommentWasSeen(string text, bool expected)
    {
        var formatter = new JsonFormatter();
        await formatter.FormatAsync(SourceText.FromUtf8(Encoding.UTF8.GetBytes(text)), new ListSink(), new FormatOptions(), null, Ct);
        Assert.Equal(expected, formatter.HasComments);

        await formatter.FormatAsync(SourceText.FromUtf8("[1]"u8.ToArray()), new ListSink(), new FormatOptions(), null, Ct);
        Assert.False(formatter.HasComments);   // per run
    }

    [Fact]
    public async Task Tokens_AreByteExact()
    {
        var sink = await Format("{\"n\":1.0e+10,\"s\":\"é\\\"x\",\"d\":\"a\",\"d\":\"b\"}");
        Assert.Equal(["{", "  \"n\": 1.0e+10,", "  \"s\": \"é\\\"x\",", "  \"d\": \"a\",", "  \"d\": \"b\"", "}"], sink.Lines);
    }

    [Fact]
    public async Task Tokens_KeepEscapesAndNumberSpelling()
    {
        var sink = await Format("[\"\\u00e9\\/\\n\",-0.5E-3,0,1e5,true,false,null]");
        Assert.Equal(["[", "  \"\\u00e9\\/\\n\",", "  -0.5E-3,", "  0,", "  1e5,", "  true,", "  false,", "  null", "]"],
            sink.Lines);
    }

    [Fact]
    public async Task Comments_Kept_TrailingCommas_Dropped()
    {
        var sink = await Format("{ /* c */ \"a\": 1, // t\n }");
        Assert.Equal(["{", "  /* c */", "  \"a\": 1 // t", "}"], sink.Lines);
        Assert.Empty(sink.Errors);
    }

    [Fact]
    public async Task TrailingComment_FollowsTheKeptComma()
    {
        var sink = await Format("{\"a\": 1, // t\n \"b\": 2}");
        Assert.Equal(["{", "  \"a\": 1, // t", "  \"b\": 2", "}"], sink.Lines);
    }

    [Fact]
    public async Task CommentOnItsOwnSourceLine_StaysOnItsOwnLine()
    {
        var sink = await Format("[1,\n /* own */ 2 /* a\n b */, 3 /* x */\n // y\n]");
        Assert.Equal(["[", "  1,", "  /* own */", "  2, /* a", "   b */", "  3 /* x */", "  // y", "]"], sink.Lines);
    }

    [Fact]
    public async Task Comments_BetweenMembers_KeepTheComma()
    {
        var sink = await Format("[1, // one\r\n2 /* two */, 3,]");
        Assert.Equal(["[", "  1, // one", "  2, /* two */", "  3", "]"], sink.Lines);
    }

    [Fact]
    public async Task Comments_AroundTheRoot_AndMultiLineBlockComment()
    {
        var sink = await Format("// head\n/* a\r\n   b */ {} // tail");
        Assert.Equal(["// head", "/* a", "   b */", "{} // tail"], sink.Lines);
        Assert.Empty(sink.Errors);
    }

    [Fact]
    public async Task Comment_InsideAnEmptyContainer_IsOnItsOwnLine()
    {
        var sink = await Format("{\"a\":[/*x*/],\"b\":{}}");
        Assert.Equal(["{", "  \"a\": [", "    /*x*/", "  ],", "  \"b\": {}", "}"], sink.Lines);
    }

    [Fact]
    public async Task Comment_InsideAMember_FollowsTheMemberLine()
    {
        var sink = await Format("{\"a\" /*k*/ : // v\n 1}");
        Assert.Equal(["{", "  \"a\": 1", "  /*k*/", "  // v", "}"], sink.Lines);
    }

    [Fact]
    public async Task ScalarRoot_AndWhitespace()
    {
        var sink = await Format(" \r\n 42 \n");
        Assert.Equal(["42"], sink.Lines);
        Assert.Empty(sink.Errors);
    }

    [Fact]
    public async Task Lines_CarryTheSourceOffsetOfTheirFirstToken_AndDepth()
    {
        var sink = await Format("{\"a\": [1],\n \"b\": 2}");
        Assert.Equal(["{", "  \"a\": [", "    1", "  ],", "  \"b\": 2", "}"], sink.Lines);
        Assert.Equal([0L, 1L, 7L, 8L, 12L, 18L], sink.Offsets);
        Assert.Equal([0, 1, 2, 1, 1, 0], sink.Depths);
    }

    [Fact]
    public async Task Invalid_ErrorLine_ThenRestCopied()
    {
        var sink = await Format("{\"a\":1,}x{\"b\"");
        Assert.Single(sink.Errors);
        Assert.Equal(new FormatError(0, 8, "unexpected 'x', expected end of input"), sink.Errors[0]);
        Assert.Equal(["{", "  \"a\": 1", "}", "⚠ JSON error at line 1, byte 8: unexpected 'x', expected end of input", "x{\"b\""],
            sink.Lines);
    }

    [Fact]
    public async Task Invalid_KeepsWhatWasReadBeforeTheError()
    {
        var sink = await Format("{\"a\": tru}\nrest");
        Assert.Equal(["{", "  \"a\": tru", "⚠ JSON error at line 1, byte 9: unexpected '}', expected 'true'", "}", "rest"],
            sink.Lines);
    }

    [Fact]
    public async Task Invalid_ErrorLine_CountsSourceLines()
    {
        var sink = await Format("[\n1\n,,]");
        Assert.Equal(new FormatError(2, 5, "unexpected ',', expected a value or ']'"), Assert.Single(sink.Errors));
    }

    [Theory]
    [InlineData("{\"a\":1,,}", 7, "unexpected ',', expected a property name or '}'")]
    [InlineData("[01]", 2, "unexpected '1', expected ',' or ']'")]
    [InlineData("[1 2]", 3, "unexpected '2', expected ',' or ']'")]
    [InlineData("[\"\\q\"]", 3, "unexpected 'q', expected an escape sequence")]
    [InlineData("[\"\\u12x4\"]", 6, "unexpected 'x', expected a hex digit")]
    [InlineData("[tru]", 4, "unexpected ']', expected 'true'")]
    [InlineData("[nulL]", 4, "unexpected 'L', expected 'null'")]
    [InlineData("[1.]", 3, "unexpected ']', expected a digit")]
    [InlineData("[-]", 2, "unexpected ']', expected a digit")]
    [InlineData("[1e+]", 4, "unexpected ']', expected a digit")]
    [InlineData("[/x]", 2, "unexpected 'x', expected '/' or '*'")]
    [InlineData("{\"a\" 1}", 5, "unexpected '1', expected ':'")]
    [InlineData("{1:2}", 1, "unexpected '1', expected a property name or '}'")]
    [InlineData("[\"a\tb\"]", 3, "unexpected byte 0x09 in string")]
    [InlineData("}", 0, "unexpected '}', expected a value")]
    [InlineData("{\"a\":1}}", 7, "unexpected '}', expected end of input")]
    [InlineData("{\"a\":}", 5, "unexpected '}', expected a value")]
    [InlineData("[1}", 2, "unexpected '}', expected ',' or ']'")]
    [InlineData("[1", 2, "unexpected end of input, expected ',' or ']'")]
    [InlineData("[\"ab", 4, "unexpected end of input in string")]
    [InlineData("/* x", 4, "unexpected end of input in comment")]
    [InlineData("", 0, "unexpected end of input, expected a value")]
    [InlineData("[-", 2, "unexpected end of input, expected a digit")]
    public async Task Invalid_ReportsWhatWasFoundAndExpected(string text, long offset, string message)
    {
        var sink = await Format(text);
        Assert.Equal(new FormatError(0, offset, message), Assert.Single(sink.Errors));
    }

    [Fact]
    public async Task Invalid_NonAsciiByte_IsShownAsHex()
    {
        var sink = await Format("é");
        Assert.Equal("unexpected byte 0xC3, expected a value", Assert.Single(sink.Errors).Message);
    }

    [Fact]
    public async Task Invalid_RestIsCopiedInChunksEndingAfterLf_AndCrIsStripped()
    {
        var sink = await Format("[1 x\r\nab\r\ncd\r\nlast", windowBytes: 4);
        Assert.Equal(["[", "  1", "⚠ JSON error at line 1, byte 3: unexpected 'x', expected ',' or ']'", "x", "ab", "cd", "last"],
            sink.Lines);
        Assert.True(sink.RawChunks.Count > 1);
        foreach (byte[] chunk in sink.RawChunks.SkipLast(1)) Assert.Equal((byte)'\n', chunk[^1]);
    }

    [Fact]
    public async Task Invalid_RestWithAHugeLine_IsCopiedInPartsWithBoundedChunks()
    {
        string tail = new('z', 300_000);
        var sink = await Format("[1 " + tail + "\r\nend", windowBytes: 4096);
        Assert.Equal(tail, sink.Lines[3]);
        Assert.Equal("end", sink.Lines[4]);
        Assert.True(sink.LinePartCalls > 1);
    }

    // The rest line "x" + 70,000 'z' starts 39,997 bytes before the end of a 40,000-byte window: what is held
    // stays under 64 KiB until the chunk carrying its CRLF arrives, and that chunk crosses the threshold.
    private const int CrossingWindow = 40_000;
    private static readonly string CrossingTail = "x" + new string('z', 70_000);
    private static readonly string CrossingInput = "[1 " + CrossingTail + "\r\nend";

    [Fact]
    public async Task Invalid_RestLineCrossingThePartThresholdWithItsLf_EndsCleanly()
    {
        var sink = await Format(CrossingInput, windowBytes: CrossingWindow);
        Assert.Equal(["[", "  1", "⚠ JSON error at line 1, byte 3: unexpected 'x', expected ',' or ']'", CrossingTail, "end"],
            sink.Lines);
        Assert.True(sink.LinePartCalls > 0);
    }

    [Fact]
    public async Task Invalid_RestLineCrossingThePartThreshold_KeepsTheCopyInStepWithItsDepthFile()
    {
        using var file = TempFile.WithText(CrossingInput);
        using var doc = LogDocument.Open(file.Path, Manual);
        using var dir = new TempFolder();
        string copy = Path.Combine(dir.Path, "copy.json");
        using (var writer = new FormattedCopyWriter(copy, trackRecords: false))
        {
            await new JsonFormatter().FormatAsync(new SourceText(doc, 0, CrossingWindow), writer, new FormatOptions(), null, Ct);
            writer.Complete();
            Assert.Equal(5, writer.LinesWritten);
        }
        string text = File.ReadAllText(copy);
        Assert.DoesNotContain('\r', text);
        Assert.Equal(5, text.Count(c => c == '\n'));
        Assert.Equal(5, new FileInfo(copy + ".depth").Length);
        Assert.EndsWith(CrossingTail + "\nend\n", text);
    }

    [Fact]
    public async Task DeepNesting_NoStackOverflow()
    {
        const int depth = 100_000;
        var sink = new ListSink(keepLines: false);
        await Format(new string('[', depth), sink: sink);
        var error = Assert.Single(sink.Errors);
        Assert.Equal("maximum depth 100,000 exceeded", error.Message);
        Assert.Equal(depth - 1, error.SourceOffset);
        Assert.Equal(depth + 1, sink.LinesWritten);   // 99,999 opened arrays, the error line, the rest copied
        Assert.Equal(2L * FormatOptions.MaxIndentLevels + 1, sink.LongestLine);   // indentation capped at 64 levels
        Assert.True(sink.BytesWritten < 20 * 1024 * 1024, $"{sink.BytesWritten:N0} bytes written");
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task Indentation_IsCappedAt64Levels_DepthIsNot(int indent)
    {
        const int level = 70;
        var sink = await Format(new string('[', level) + "1" + new string(']', level), indent);
        int line = sink.Lines.IndexOf(sink.Lines.Single(l => l.TrimStart() == "1"));
        Assert.Equal(new string(' ', FormatOptions.MaxIndentLevels * indent) + "1", sink.Lines[line]);
        Assert.Equal(level, sink.Depths[line]);
        Assert.Equal(new string(' ', 63 * indent) + "[", sink.Lines[63]);   // level 63: still indented in full
    }

    [Fact]
    public async Task Nesting_BelowTheCap_Completes()
    {
        const int depth = 10_000;
        var sink = new ListSink(keepLines: false);
        await Format(new string('[', depth) + new string(']', depth), sink: sink);
        Assert.Empty(sink.Errors);
        Assert.Equal(2L * depth - 1, sink.LinesWritten);   // innermost [] on one line
    }

    [Fact]
    public async Task Utf16Source()
    {
        var sink = await Format("{\"é\":1}", encoding: Encoding.Unicode);
        Assert.Equal(["{", "  \"é\": 1", "}"], sink.Lines);
    }

    [Fact]
    public async Task Utf8Bom_IsSkipped_AndOffsetsAreFileOffsets()
    {
        var sink = await Format("{\"a\":1}", encoding: new UTF8Encoding(true));
        Assert.Equal(["{", "  \"a\": 1", "}"], sink.Lines);
        Assert.Equal([3L, 4L, 9L], sink.Offsets);
    }

    [Fact]
    public async Task SingleByteCodePage_IsTranscoded()
    {
        var sink = await Format("{\"caf\u00e9\":\"\u00e9\"}", encoding: Encoding.Latin1);
        Assert.Equal(["{", "  \"café\": \"é\"", "}"], sink.Lines);
    }

    private const string Rich =
        "// lead\n{\"k\\\"ey\": [1.5e-3, -0, true, false, null, \"\\u00e9 😀 é\", {}, [], /* in */ {\"x\": [ ]}],\r\n" +
        " \"z\": {\"y\": 12345678901234567890, }, // end\n}\n";

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(7)]
    public async Task TokensSplitAcrossWindows_GiveTheSameOutput(int windowBytes)
    {
        var whole = await Format(Rich);
        var split = await Format(Rich, windowBytes: windowBytes);
        Assert.Empty(whole.Errors);
        Assert.Equal(whole.Lines, split.Lines);
        Assert.Equal(whole.Offsets, split.Offsets);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    public async Task Utf16_SplitAcrossWindows_GivesTheSameText(int windowBytes)
    {
        var whole = await Format(Rich);
        var utf16 = await Format(Rich, encoding: Encoding.Unicode, windowBytes: windowBytes);
        var utf16Be = await Format(Rich, encoding: Encoding.BigEndianUnicode, windowBytes: windowBytes);
        Assert.Equal(whole.Lines, utf16.Lines);
        Assert.Equal(whole.Lines, utf16Be.Lines);
    }

    [Fact]
    public async Task LongString_IsOneLine_WrittenInParts()
    {
        string value = new('v', 1_000_000);
        var sink = await Format("{\"s\":\"" + value + "\",\"t\":1}", windowBytes: 65536);
        Assert.Equal(["{", "  \"s\": \"" + value + "\",", "  \"t\": 1", "}"], sink.Lines);
        Assert.True(sink.LinePartCalls > 1);
    }

    [Fact]
    public async Task LongBlockComment_IsWrittenInParts()
    {
        string body = new('c', 300_000);
        var sink = await Format("[1, /*" + body + "*/ 2]", windowBytes: 65536);
        Assert.Equal(["[", "  1,", "  /*" + body + "*/", "  2", "]"], sink.Lines);
    }

    [Fact]
    public async Task Progress_ReachesOne()
    {
        var values = new List<double>();
        var progress = new SyncProgress(values.Add);
        await Format("[" + string.Join(",", Enumerable.Range(0, 1000)) + "]", windowBytes: 512, progress: progress);
        Assert.True(values.Count > 2);
        Assert.Equal(1.0, values[^1]);
        Assert.Equal(values.Order(), values);
    }

    [Fact]
    public async Task Cancellation_Throws()
    {
        using var file = TempFile.WithText("[1,2,3]");
        using var doc = LogDocument.Open(file.Path, Manual);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new JsonFormatter().FormatAsync(doc, new ListSink(), new FormatOptions(), null, cts.Token));
    }

    [Fact]
    public async Task InMemoryUtf8_ThroughTheInternalEntryPoint()
    {
        var sink = new ListSink();
        byte[] bytes = [0xEF, 0xBB, 0xBF, .. Utf8NoBom.GetBytes("{\"a\":[]}")];
        await new JsonFormatter().FormatAsync(SourceText.FromUtf8(bytes), sink, new FormatOptions(4), null, Ct);
        Assert.Equal(["{", "    \"a\": []", "}"], sink.Lines);
        Assert.Equal([3L, 4L, 10L], sink.Offsets);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(8)]
    public void FormatOptions_RejectsIndentOtherThanTwoOrFour(int indent)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new FormatOptions(indent));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FormatOptions() with { Indent = indent });
    }

    [Fact]
    public void FormatOptions_DefaultIndentIsTwo() => Assert.Equal(2, new FormatOptions().Indent);

    private sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
