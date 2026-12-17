using System.Diagnostics;
using System.Text;
using LogLens.Core.Documents;
using LogLens.Core.Formatting;
using LogLens.Core.Tests.TestSupport;

namespace LogLens.Core.Tests.Formatting;

public class XmlFormatterTests
{
    private static readonly LogDocumentOptions Manual = new() { MonitorChanges = false };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<ListSink> Format(string text, int indent = 2, Encoding? encoding = null,
        int windowBytes = SourceText.WindowBytes, ListSink? sink = null, int lookaheadBytes = XmlFormatter.LookaheadBytes)
    {
        using var file = TempFile.WithText(text, encoding);
        using var doc = LogDocument.Open(file.Path, Manual);
        sink ??= new ListSink();
        var source = new SourceText(doc, 0, windowBytes);
        await new XmlFormatter(lookaheadBytes).FormatAsync(source, sink, new FormatOptions(indent), null, Ct);
        return sink;
    }

    [Fact]
    public void FormatName_IsXml() => Assert.Equal("XML", new XmlFormatter().FormatName);

    [Fact]
    public async Task Formats_Canonical()
    {
        var sink = await Format("<?xml version=\"1.0\"?><a x='1'><b>t&amp;u</b><c/><!--n--></a>");
        Assert.Equal(["<?xml version=\"1.0\"?>", "<a x='1'>", "  <b>t&amp;u</b>", "  <c/>", "  <!--n-->", "</a>"], sink.Lines);
        Assert.Equal([0, 0, 1, 1, 1, 0], sink.Depths);
        Assert.Equal([0L, 21L, 30L, 44L, 48L, 56L], sink.Offsets);
        Assert.Empty(sink.Errors);
    }

    [Fact]
    public async Task Formats_Canonical_Indent4_AndPrettySourceWhitespaceIsDropped()
    {
        var sink = await Format("<a>\r\n  <b>1</b>\r\n  <c>\r\n    <d/>\r\n  </c>\r\n</a>\r\n", indent: 4);
        Assert.Equal(["<a>", "    <b>1</b>", "    <c>", "        <d/>", "    </c>", "</a>"], sink.Lines);
    }

    [Fact]
    public async Task MixedContent_Preserved()
    {
        var sink = await Format("<r><p>Hello <b>you</b> there</p></r>");
        Assert.Equal(["<r>", "  <p>Hello <b>you</b> there</p>", "</r>"], sink.Lines);
    }

    [Fact]
    public async Task MixedContent_SpanningLines_IsCopiedLineByLine_AtTheElementDepth()
    {
        var sink = await Format("<r>\r\n  <p>a\r\n  <b>x</b>\r\n b</p>\r\n</r>");
        Assert.Equal(["<r>", "  <p>a", "  <b>x</b>", " b</p>", "</r>"], sink.Lines);
        Assert.Equal([0, 1, 1, 1, 0], sink.Depths);
        Assert.Equal([0L, 7L, 13L, 25L, 33L], sink.Offsets);
    }

    [Fact]
    public async Task NestedElements_AreDecidedTogether()
    {
        var sink = await Format("<r><s><i>1</i><j/></s>x</r>");   // r is mixed: copied whole
        Assert.Equal(["<r><s><i>1</i><j/></s>x</r>"], sink.Lines);

        sink = await Format("<r><s><i>1</i><j/></s><t>x<u/></t></r>");
        Assert.Equal(["<r>", "  <s>", "    <i>1</i>", "    <j/>", "  </s>", "  <t>x<u/></t>", "</r>"], sink.Lines);
    }

    [Fact]
    public async Task XmlSpacePreserve_Preserved()
    {
        var sink = await Format("<r><t xml:space=\"preserve\">  a\n   b </t></r>");
        Assert.Equal(["<r>", "  <t xml:space=\"preserve\">  a", "   b </t>", "</r>"], sink.Lines);
        Assert.Equal([0, 1, 1, 0], sink.Depths);
    }

    [Fact]
    public async Task XmlSpacePreserve_KeepsChildrenAsWritten()
    {
        var sink = await Format("<r><t xml:space='preserve'>\n<u>\n  <v/></u>\n</t><w/></r>");
        Assert.Equal(["<r>", "  <t xml:space='preserve'>", "<u>", "  <v/></u>", "</t>", "  <w/>", "</r>"], sink.Lines);
    }

    [Fact]
    public async Task EmptyAndBlankElements()
    {
        var sink = await Format("<r><a></a><b> </b><c>\n  </c></r>");
        Assert.Equal(["<r>", "  <a></a>", "  <b> </b>", "  <c>", "  </c>", "</r>"], sink.Lines);
    }

    [Fact]
    public async Task CommentsCDataPisAndDocType_AreOnTheirOwnLines_Raw()
    {
        var sink = await Format(
            "<!DOCTYPE r [\n<!ENTITY e \"v\">\n]>\n<r><?p d?><![CDATA[ <x> ]]><!-- a\r\n  b --></r>");
        Assert.Equal(["<!DOCTYPE r [", "<!ENTITY e \"v\">", "]>", "<r>", "  <?p d?>", "  <![CDATA[ <x> ]]>", "  <!-- a", "  b -->", "</r>"],
            sink.Lines);
        Assert.Equal([0, 0, 0, 0, 1, 1, 1, 1, 0], sink.Depths);
    }

    [Fact]
    public async Task AttributesSpanningLines_StayAsWritten()
    {
        var sink = await Format("<r>\n  <a x='1'\n     y='2'/>\n</r>");
        Assert.Equal(["<r>", "  <a x='1'", "     y='2'/>", "</r>"], sink.Lines);
    }

    [Fact]
    public async Task TopLevel_SequenceOfDocuments()
    {
        var sink = await Format("<?xml version=\"1.0\"?>\n<a/>\n<!--x-->\n<?xml version=\"1.0\"?>\n<b>t</b>\n");
        Assert.Equal(["<?xml version=\"1.0\"?>", "<a/>", "<!--x-->", "<?xml version=\"1.0\"?>", "<b>t</b>"], sink.Lines);
        Assert.Empty(sink.Errors);
    }

    [Fact]
    public async Task ExternalEntity_NotResolved()
    {
        using var secret = TempFile.WithText("SECRET-MARKER");
        string uri = new Uri(secret.Path).AbsoluteUri;
        string xml = $"<!DOCTYPE r [<!ENTITY x SYSTEM \"{uri}\">]><r>&x;</r>";
        var sink = await Format(xml);
        Assert.Empty(sink.Errors);
        Assert.Equal([$"<!DOCTYPE r [<!ENTITY x SYSTEM \"{uri}\">]>", "<r>&x;</r>"], sink.Lines);
        Assert.DoesNotContain("SECRET-MARKER", sink.Text);
    }

    [Fact]
    public async Task BillionLaughs_NotExpanded()
    {
        var xml = new StringBuilder("<?xml version=\"1.0\"?>\n<!DOCTYPE lolz [\n <!ENTITY lol \"lol\">\n");
        xml.Append(" <!ENTITY lol1 \"&lol;&lol;&lol;&lol;&lol;&lol;&lol;&lol;&lol;&lol;\">\n");
        for (int i = 2; i <= 9; i++)
            xml.Append($" <!ENTITY lol{i} \"{string.Concat(Enumerable.Repeat($"&lol{i - 1};", 10))}\">\n");
        xml.Append("]>\n<lolz>&lol9;</lolz>\n");
        string text = xml.ToString();

        var clock = Stopwatch.StartNew();
        var sink = await Format(text);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1), $"took {clock.Elapsed.TotalMilliseconds:N0} ms");
        Assert.Empty(sink.Errors);
        Assert.True(sink.BytesWritten < 2 * Encoding.UTF8.GetByteCount(text), $"{sink.BytesWritten:N0} bytes written");
        Assert.Equal("<lolz>&lol9;</lolz>", sink.Lines[^1]);
    }

    [Fact]
    public async Task DeepNesting_NoStackOverflow()
    {
        const int depth = 100_000;
        var sink = new ListSink(keepLines: false);
        await Format(string.Concat(Enumerable.Repeat("<a>", depth)), sink: sink);
        var error = Assert.Single(sink.Errors);
        Assert.Equal("maximum depth 100,000 exceeded", error.Message);
        Assert.Equal(3L * (depth - 1), error.SourceOffset);
        Assert.Equal(depth + 1, sink.LinesWritten);   // 99,999 start tags, the error line, the rest copied
        Assert.Equal(2L * FormatOptions.MaxIndentLevels + 3, sink.LongestLine);   // indentation capped at 64 levels
    }

    [Fact]
    public async Task Nesting_BelowTheCap_Completes()
    {
        const int depth = 10_000;
        var sink = new ListSink(keepLines: false);
        await Format(string.Concat(Enumerable.Repeat("<a>", depth)) + "x" + string.Concat(Enumerable.Repeat("</a>", depth)),
            sink: sink);
        Assert.Empty(sink.Errors);
        Assert.Equal(2L * depth - 1, sink.LinesWritten);   // the innermost <a>x</a> on one line
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task Indentation_IsCappedAt64Levels_DepthIsNot(int indent)
    {
        const int level = 70;
        var sink = await Format(string.Concat(Enumerable.Repeat("<a>", level)) + "<b/>" +
                                string.Concat(Enumerable.Repeat("</a>", level)), indent);
        int line = sink.Lines.FindIndex(l => l.TrimStart() == "<b/>");
        Assert.Equal(new string(' ', FormatOptions.MaxIndentLevels * indent) + "<b/>", sink.Lines[line]);
        Assert.Equal(level, sink.Depths[line]);
        Assert.Equal(new string(' ', 63 * indent) + "<a>", sink.Lines[63]);
    }

    [Fact]
    public async Task Mismatched_ErrorLine_ThenRest()
    {
        var sink = await Format("<a><b></a>");
        Assert.Equal(new FormatError(0, 6, "expected </b>, found </a>"), Assert.Single(sink.Errors));
        Assert.Equal(["<a>", "  <b>", "⚠ XML error at line 1, byte 6: expected </b>, found </a>", "</a>"], sink.Lines);
    }

    [Fact]
    public async Task Mismatched_EndTagSplitAcrossWindows_RestStartsAtTheEndTag()
    {
        var sink = await Format("<abc>\r\n<b>\r\n</abc>\r\nrest", windowBytes: 15);
        Assert.Equal(new FormatError(2, 12, "expected </b>, found </abc>"), Assert.Single(sink.Errors));
        Assert.Equal(["<abc>", "  <b>", "⚠ XML error at line 3, byte 12: expected </b>, found </abc>", "</abc>", "rest"],
            sink.Lines);
    }

    [Fact]
    public async Task Error_InsideTheLookahead_WritesWhatWasBufferedFirst()
    {
        var sink = await Format("<r><a>1</a><b x='1' y>t</b></r>");
        Assert.Equal(["<r>", "  <a>1</a>", "  <b x='1' y", "⚠ XML error at line 1, byte 21: unexpected '>', expected '='",
            ">t</b></r>"], sink.Lines);
    }

    [Fact]
    public async Task Error_InsideACopiedElement_EndsItsLineFirst()
    {
        var sink = await Format("<r><t xml:space='preserve'>a\nb</x></r>");
        Assert.Equal(["<r>", "  <t xml:space='preserve'>a", "b", "⚠ XML error at line 2, byte 30: expected </t>, found </x>",
            "</x></r>"], sink.Lines);
    }

    [Fact]
    public async Task Progress_ReachesOne()
    {
        var values = new List<double>();
        var progress = new SyncProgress(values.Add);
        using var file = TempFile.WithText("<r>" + string.Concat(Enumerable.Range(0, 200).Select(i => $"<i>{i}</i>")) + "</r>");
        using var doc = LogDocument.Open(file.Path, Manual);
        await new XmlFormatter().FormatAsync(new SourceText(doc, 0, 256), new ListSink(), new FormatOptions(), progress, Ct);
        Assert.True(values.Count > 2);
        Assert.Equal(1.0, values[^1]);
        Assert.Equal(values.Order(), values);
    }

    private sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }

    [Fact]
    public async Task TextOutsideTheRoot_IsAnError()
    {
        var sink = await Format("<a/>\nhello\n<b/>");
        Assert.Equal(["<a/>", "⚠ XML error at line 2, byte 5: text outside the root element", "hello", "<b/>"], sink.Lines);
    }

    [Fact]
    public async Task EndOfInput_WithOpenElements_IsAnError()
    {
        var sink = await Format("<a><b>x</b>");
        Assert.Equal(["<a>", "  <b>x</b>", "⚠ XML error at line 1, byte 11: unexpected end of input, <a> not closed"],
            sink.Lines);
    }

    [Fact]
    public async Task EndOfInput_InAHeldEndTag_CopiesItAfterTheError()
    {
        var sink = await Format("<a>\n</a", windowBytes: 5);
        Assert.Equal(["<a>", "⚠ XML error at line 2, byte 4: unexpected end of input in a tag", "</a"], sink.Lines);
    }

    [Fact]
    public async Task Lookahead_Fallback_FormatsStructurally_AndLaterTextGoesOnItsOwnLines()
    {
        string items = string.Concat(Enumerable.Range(0, 20).Select(i => $"<i>{i}</i>"));
        var sink = await Format($"<r>{items}\n  tail\r\n  text  \n<j/></r>", lookaheadBytes: 64);
        var expected = new List<string> { "<r>" };
        expected.AddRange(Enumerable.Range(0, 20).Select(i => $"  <i>{i}</i>"));
        expected.AddRange(["  tail", "  text", "  <j/>", "</r>"]);
        Assert.Equal(expected, sink.Lines);
        Assert.Empty(sink.Errors);
    }

    [Fact]
    public async Task Lookahead_Fallback_InAHugeTextOnlyElement()
    {
        string text = new('t', 200);
        var sink = await Format($"<r><s><t>{text}</t></s><u>v</u></r>", lookaheadBytes: 64);
        Assert.Equal(["<r>", "  <s>", "    <t>", "      " + text, "    </t>", "  </s>", "  <u>v</u>", "</r>"], sink.Lines);
    }

    [Fact]
    public async Task Lookahead_Fallback_WithPreserveInside_CopiesThePreservedElement()
    {
        string text = new('t', 200);
        var sink = await Format($"<r><s xml:space='preserve'><t>{text}\n</t></s><u/></r>", lookaheadBytes: 64);
        Assert.Equal(["<r>", $"  <s xml:space='preserve'><t>{text}", "</t></s>", "  <u/>", "</r>"], sink.Lines);
    }

    [Fact]
    public async Task Lookahead_Fallback_InAHugeStartTag()
    {
        string value = new('v', 300);
        var sink = await Format($"<r><a x='{value}'>t<b/></a></r>", lookaheadBytes: 64, windowBytes: 32);
        Assert.Equal(["<r>", $"  <a x='{value}'>", "    t", "    <b/>", "  </a>", "</r>"], sink.Lines);
    }

    [Fact]
    public async Task HugeTokens_AreOneLine_WrittenInParts()
    {
        string value = new('v', 1_000_000);
        var sink = await Format($"<r><a x='{value}'/><![CDATA[{value}]]><p>{value}<b/></p></r>", windowBytes: 65536);
        Assert.Equal(["<r>", $"  <a x='{value}'/>", $"  <![CDATA[{value}]]>", $"  <p>{value}<b/></p>", "</r>"], sink.Lines);
        Assert.True(sink.LinePartCalls > 3);
    }

    private const string Rich =
        "<?xml version=\"1.0\"?>\r\n<!DOCTYPE r [<!ENTITY x \"]>\">]>\n<r a='1'>\n <p>t <b>é</b> 😀</p>\n" +
        " <q xml:space=\"preserve\"> x\n y </q>\n <![CDATA[c]]><!--k\n m--><?p d?>\n <e/><f>g</f>\n</r>\n";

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
        Assert.Equal(whole.Depths, split.Depths);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task Utf16_GivesTheSameText(int windowBytes)
    {
        var whole = await Format(Rich);
        var utf16 = await Format(Rich, encoding: Encoding.Unicode, windowBytes: windowBytes);
        var utf16Be = await Format(Rich, encoding: Encoding.BigEndianUnicode, windowBytes: windowBytes);
        Assert.Equal(whole.Lines, utf16.Lines);
        Assert.Equal(whole.Lines, utf16Be.Lines);
    }

    [Fact]
    public async Task Output_HasNoCarriageReturns()
    {
        var sink = await Format(Rich.Replace("\n", "\r\n"));
        Assert.DoesNotContain(sink.Lines, l => l.Contains('\r'));
    }

    [Fact]
    public async Task InMemoryUtf8_ThroughTheInternalEntryPoint()
    {
        var sink = new ListSink();
        byte[] bytes = [0xEF, 0xBB, 0xBF, .. "<a><b/></a>"u8];
        await new XmlFormatter().FormatAsync(SourceText.FromUtf8(bytes), sink, new FormatOptions(4), null, Ct);
        Assert.Equal(["<a>", "    <b/>", "</a>"], sink.Lines);
        Assert.Equal([3L, 6L, 10L], sink.Offsets);
    }

    [Fact]
    public async Task ThroughTheDocumentEntryPoint_IntoACopy()
    {
        using var source = TempFile.WithText("<a><b>1</b></a>");
        using var doc = LogDocument.Open(source.Path, Manual);
        using var dir = new TempFolder();
        string copy = Path.Combine(dir.Path, "copy.xml");
        using (var writer = new FormattedCopyWriter(copy, trackRecords: false))
        {
            await new XmlFormatter().FormatAsync(doc, writer, new FormatOptions(), null, Ct);
            writer.Complete();
            Assert.Empty(writer.Errors);
        }
        Assert.Equal("<a>\n  <b>1</b>\n</a>\n", File.ReadAllText(copy));
        Assert.Equal(new byte[] { 0, 1, 0 }, File.ReadAllBytes(copy + ".depth"));
    }

    [Fact]
    public async Task Cancellation_Throws()
    {
        using var file = TempFile.WithText("<a/>");
        using var doc = LogDocument.Open(file.Path, Manual);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new XmlFormatter().FormatAsync(doc, new ListSink(), new FormatOptions(), null, cts.Token));
    }
}
