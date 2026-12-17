using System.Diagnostics;
using System.Text;
using LogLens.Core.Formatting;
using LogLens.Core.Tests.TestSupport;

namespace LogLens.Core.Tests.Formatting;

public class PayloadFormatterTests
{
    private static readonly FormatOptions Two = new();

    [Fact]
    public void Payload_InLogLine()
    {
        const string line = "2026-12-17 INFO req {\"id\":5,\"tags\":[\"a\"]} done";
        var payload = PayloadFormatter.TryFormat(line, Two);

        Assert.NotNull(payload);
        Assert.Equal(DocumentFormat.Json, payload.Format);
        Assert.Equal(20, payload.Start);
        Assert.Equal("{\"id\":5,\"tags\":[\"a\"]}".Length, payload.Length);
        Assert.Equal(["{", "  \"id\": 5,", "  \"tags\": [", "    \"a\"", "  ]", "}"], payload.Lines);
    }

    [Fact]
    public void Payload_PrefersLongest()
    {
        const string line = "[x] {\"a\":{\"b\":1}}";
        var payload = PayloadFormatter.TryFormat(line, Two);

        Assert.NotNull(payload);
        Assert.Equal(DocumentFormat.Json, payload.Format);
        Assert.Equal(4, payload.Start);
        Assert.Equal(line.Length - 4, payload.Length);
        Assert.Equal(["{", "  \"a\": {", "    \"b\": 1", "  }", "}"], payload.Lines);
    }

    [Fact]
    public void Payload_LongestAmongValid_WinsOverEarlierShorter()
    {
        const string line = "a [1] b {\"k\": [1, 2, 3]}";
        var payload = PayloadFormatter.TryFormat(line, Two);

        Assert.NotNull(payload);
        Assert.Equal(8, payload.Start);
    }

    [Fact]
    public void Payload_Xml()
    {
        const string line = "msg=<a><b>1</b></a> end";
        var payload = PayloadFormatter.TryFormat(line, Two);

        Assert.NotNull(payload);
        Assert.Equal(DocumentFormat.Xml, payload.Format);
        Assert.Equal(4, payload.Start);
        Assert.Equal("<a><b>1</b></a>".Length, payload.Length);
        Assert.Equal(["<a>", "  <b>1</b>", "</a>"], payload.Lines);
    }

    [Fact]
    public void Payload_Xml_QuotesCommentsAndCdataDoNotEndTheElement()
    {
        const string line = "x <r a=\"</r>\"><!-- </r> --><![CDATA[</r>]]></r> tail";
        var payload = PayloadFormatter.TryFormat(line, Two);

        Assert.NotNull(payload);
        Assert.Equal(DocumentFormat.Xml, payload.Format);
        Assert.Equal(2, payload.Start);
        Assert.Equal(line.Length - 2 - " tail".Length, payload.Length);
    }

    [Theory]
    [InlineData("plain text only")]
    [InlineData("[x] only brackets {not json}")]
    [InlineData("a < b and c > d")]
    [InlineData("unclosed {\"a\": 1")]
    [InlineData("mismatch <a></b>")]
    [InlineData("")]
    public void Payload_None(string line) => Assert.Null(PayloadFormatter.TryFormat(line, Two));

    [Fact]
    public void Payload_LogTagsLongerThanThePayload_DoNotHideIt()
    {
        const string line = "[2026-12-17 10:00:00.123] [pool-1-thread-3] [com.example.OrderService] [corr-1234567890] " +
            "payload={\"id\":5}";
        var payload = PayloadFormatter.TryFormat(line, Two);

        Assert.NotNull(payload);
        Assert.Equal(DocumentFormat.Json, payload.Format);
        Assert.Equal(line.IndexOf('{'), payload.Start);
        Assert.Equal(["{", "  \"id\": 5", "}"], payload.Lines);
    }

    [Fact]
    public void Payload_CommentsInJson_DoNotEndTheValue()
    {
        const string line = "x {\"a\":1 /* } */} y";
        var payload = PayloadFormatter.TryFormat(line, Two);

        Assert.NotNull(payload);
        Assert.Equal(2, payload.Start);
        Assert.Equal(line.Length - 4, payload.Length);
    }

    [Fact]
    public void Payload_BracesInsideStrings_AreIgnored()
    {
        const string line = "x {\"a\":\"}{]\",\"b\":[\"[\"]} y";
        var payload = PayloadFormatter.TryFormat(line, Two);

        Assert.NotNull(payload);
        Assert.Equal(2, payload.Start);
        Assert.Equal(line.Length - 4, payload.Length);
    }

    [Fact]
    public void Payload_FallsBackToShorterCandidate_WhenLongestFailsToFormat()
    {
        // The outer braces balance but are not JSON; the inner object is.
        const string line = "{oops {\"a\": 1} }";
        var payload = PayloadFormatter.TryFormat(line, Two);

        Assert.NotNull(payload);
        Assert.Equal(6, payload.Start);
        Assert.Equal(["{", "  \"a\": 1", "}"], payload.Lines);
    }

    [Fact]
    public void Payload_IndicesAreChars_WithMultiByteTextBefore()
    {
        const string line = "é😀 → {\"s\":\"ü\"}";
        var payload = PayloadFormatter.TryFormat(line, Two);

        Assert.NotNull(payload);
        Assert.Equal(line.IndexOf('{'), payload.Start);
        Assert.Equal("{\"s\":\"ü\"}", line.Substring(payload.Start, payload.Length));
        Assert.Equal(["{", "  \"s\": \"ü\"", "}"], payload.Lines);
    }

    [Fact]
    public void Payload_UsesIndentOption()
    {
        var payload = PayloadFormatter.TryFormat("{\"a\":1}", new FormatOptions(4));

        Assert.NotNull(payload);
        Assert.Equal(["{", "    \"a\": 1", "}"], payload.Lines);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("[")]
    [InlineData("\"{")]
    [InlineData("<a>")]
    [InlineData("<a/>")]
    [InlineData("<a><!--")]
    [InlineData("<a><![CDATA[")]
    [InlineData("<a><?")]
    [InlineData("<a x=\"")]
    [InlineData("{/*")]
    [InlineData("{\"[}\"")]
    [InlineData("<!-- <a> -->")]
    [InlineData("<![CDATA[<a>]]>")]
    [InlineData("<?p <a> ?>")]
    [InlineData("<b c=\"<a>\">")]
    public void Payload_OneMiBOfBraces_WithinTarget(string unit)
    {
        var text = new StringBuilder();
        while (text.Length < 1 << 20) text.Append(unit);
        string line = text.ToString();
        PayloadFormatter.TryFormat(line, Two);   // warm up

        var watch = Stopwatch.StartNew();
        PayloadFormatter.TryFormat(line, Two);
        watch.Stop();

        Assert.True(watch.ElapsedMilliseconds <= TimeBudget.Ms(100), $"{watch.ElapsedMilliseconds} ms for '{unit}'");
    }

    [Fact]
    public void Payload_OneMiBJson_FormatsWithinTarget()
    {
        var text = new StringBuilder("ts INFO body=[");
        for (int i = 0; text.Length < 1 << 20; i++) text.Append(i == 0 ? "" : ",").Append("{\"id\":").Append(i).Append(",\"v\":\"x{y}\"}");
        text.Append("] end");
        string line = text.ToString();
        PayloadFormatter.TryFormat(line, Two);   // warm up

        var watch = Stopwatch.StartNew();
        var payload = PayloadFormatter.TryFormat(line, Two);
        watch.Stop();

        Assert.NotNull(payload);
        Assert.Equal(line.IndexOf('['), payload.Start);
        Assert.True(watch.ElapsedMilliseconds <= TimeBudget.Ms(100), $"{watch.ElapsedMilliseconds} ms");
    }
}
