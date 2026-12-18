using System.Text;
using LogLens.Core.Csv;
using LogLens.Core.Text;

namespace LogLens.Core.Tests.Csv;

public class CsvScannerTests
{
    private static readonly DetectedEncoding Utf8 = new(TextEncodingKind.Utf8, new UTF8Encoding(false), 0);
    private static readonly DetectedEncoding Utf8Bom = new(TextEncodingKind.Utf8Bom, new UTF8Encoding(false), 3);
    private static readonly DetectedEncoding Utf16LE = new(TextEncodingKind.Utf16LE, new UnicodeEncoding(false, false), 2);
    private static readonly DetectedEncoding Utf16BE = new(TextEncodingKind.Utf16BE, new UnicodeEncoding(true, false), 2);

    private static readonly CsvDialect Comma = new(',');

    private sealed class ListRecordSink : ICsvRecordSink
    {
        private long _open = -1;
        public List<(long Start, long Next, int Fields, bool Malformed)> Records { get; } = [];

        public void RecordStart(long offset)
        {
            Assert.Equal(-1, _open); // starts and ends alternate
            _open = offset;
        }

        public void RecordEnd(long nextStart, int fieldCount, bool malformed)
        {
            Assert.NotEqual(-1, _open);
            Records.Add((_open, nextStart, fieldCount, malformed));
            _open = -1;
        }

        public long[] Starts => [.. Records.Select(r => r.Start)];
        public long[] Nexts => [.. Records.Select(r => r.Next)];
        public int[] Fields => [.. Records.Select(r => r.Fields)];
    }

    /// <summary>Feeds <paramref name="data"/> in chunks the way the record index does, honouring ResumeOffset.</summary>
    private static ListRecordSink ScanAll(byte[] data, CsvDialect dialect, DetectedEncoding encoding, int chunk = 1 << 20) =>
        ScanAll(data, dialect, encoding, chunk, out _);

    /// <summary>As above; <paramref name="fed"/> counts every byte passed to Scan, re-reads included.</summary>
    private static ListRecordSink ScanAll(byte[] data, CsvDialect dialect, DetectedEncoding encoding, int chunk, out long fed)
    {
        fed = 0;
        var sink = new ListRecordSink();
        var scanner = new CsvScanner(dialect, encoding);
        long pos = 0, lastRewind = -1;
        int calls = 0;
        do
        {
            int len = (int)Math.Min(chunk, data.Length - pos);
            bool final = pos + len == data.Length;
            scanner.Scan(data.AsSpan((int)pos, len), pos, sink, final);
            fed += len;
            Assert.True(fed <= 3L * data.Length + chunk, $"re-read too much: {fed} bytes fed for {data.Length}");
            long next = scanner.ResumeOffset;
            if (next == pos + len && final) break;
            // A malformed-record recovery may move back, but never to or before a position it already resumed from.
            Assert.True(next > pos || next > lastRewind, "scanner made no progress");
            if (next < pos + len) lastRewind = next;
            pos = next;
            Assert.True(++calls < 10_000_000);
        } while (true);
        return sink;
    }

    private static byte[] Ascii(string s) => Encoding.ASCII.GetBytes(s);

    [Fact]
    public void Scanner_SimpleRecords()
    {
        var sink = ScanAll(Ascii("a,b\n1,2\n"), Comma, Utf8);
        Assert.Equal([0, 4], sink.Starts);
        Assert.Equal([4, 8], sink.Nexts);
        Assert.Equal([2, 2], sink.Fields);
        Assert.All(sink.Records, r => Assert.False(r.Malformed));
    }

    private const string QuotedInput = "id,t\n1,\"x\ny \"\"q\"\"\"\n2,z\n";

    [Fact]
    public void Scanner_QuotedLineBreakAndEscapedQuote()
    {
        var sink = ScanAll(Ascii(QuotedInput), Comma, Utf8);
        Assert.Equal([0, 5, 19], sink.Starts);
        Assert.Equal([5, 19, 23], sink.Nexts);
        Assert.Equal([2, 2, 2], sink.Fields);
    }

    [Fact]
    public void Scanner_QuoteMidFieldIsLiteral()
    {
        var sink = ScanAll(Ascii("a,b\"c,d\n"), Comma, Utf8);
        Assert.Single(sink.Records);
        Assert.Equal(3, sink.Records[0].Fields);
    }

    [Fact]
    public void Scanner_QuoteAfterClosedQuoteIsLiteral_DelimiterThenCounts()
    {
        // "a"b,c  : the closed quoted field continues with literal text; the comma still splits.
        var sink = ScanAll(Ascii("\"a\"b,c\n\"x,y\",z\n"), Comma, Utf8);
        Assert.Equal([2, 2], sink.Fields);
        Assert.Equal([0, 7], sink.Starts);
    }

    [Fact]
    public void Scanner_Crlf_NoCrInBoundary()
    {
        var sink = ScanAll(Ascii("a;b\r\n1;2\r\n"), new CsvDialect(';'), Utf8);
        Assert.Equal([0, 5], sink.Starts);
        Assert.Equal([5, 10], sink.Nexts);
        Assert.Equal([2, 2], sink.Fields);
    }

    [Fact]
    public void Scanner_EmptyLineIsRecord_TrailingBreakIsNot()
    {
        var sink = ScanAll(Ascii("a\n\nb\n"), Comma, Utf8);
        Assert.Equal([0, 2, 3], sink.Starts);
        Assert.Equal([2, 3, 5], sink.Nexts);
        Assert.Equal([1, 1, 1], sink.Fields);
    }

    [Fact]
    public void Scanner_LastRecordWithoutBreak()
    {
        var sink = ScanAll(Ascii("a\nb"), Comma, Utf8);
        Assert.Equal([0, 2], sink.Starts);
        Assert.Equal([2, 3], sink.Nexts);
    }

    [Fact]
    public void Scanner_NotFinal_LastRecordStaysOpen()
    {
        var sink = new ListRecordSink();
        var scanner = new CsvScanner(Comma, Utf8);
        scanner.Scan(Ascii("a\nb,\"c"), 0, sink, final: false);
        Assert.Single(sink.Records);
        Assert.Equal(6, scanner.ResumeOffset);
        // A growing file continues inside the open quote.
        scanner.Scan(Ascii("\nd\",e\n"), 6, sink, final: false);
        Assert.Equal([0, 2], sink.Starts);
        Assert.Equal([2, 12], sink.Nexts);
        Assert.Equal([1, 3], sink.Fields);
    }

    [Fact]
    public void Scanner_EmptyInput_NoRecords()
    {
        Assert.Empty(ScanAll([], Comma, Utf8).Records);
        Assert.Empty(ScanAll([0xEF, 0xBB, 0xBF], Comma, Utf8Bom).Records);
    }

    [Fact]
    public void Scanner_Utf8Bom_FirstRecordAfterPreamble()
    {
        var sink = ScanAll([0xEF, 0xBB, 0xBF, .. Ascii("a;b\r\n1;2\r\n")], new CsvDialect(';'), Utf8Bom);
        Assert.Equal([3, 8], sink.Starts);
        Assert.Equal([8, 13], sink.Nexts);
    }

    [Fact]
    public void Scanner_SplitAcrossCalls_SameResult()
    {
        var whole = ScanAll(Ascii(QuotedInput), Comma, Utf8);
        var split = ScanAll(Ascii(QuotedInput), Comma, Utf8, chunk: 1);
        Assert.Equal(whole.Records, split.Records);
        Assert.Equal(3, split.Records.Count);
    }

    private static byte[] Utf16LeWithBom(string s) => [0xFF, 0xFE, .. Encoding.Unicode.GetBytes(s)];

    [Fact]
    public void Scanner_Utf16Le_Tsv()
    {
        var sink = ScanAll(Utf16LeWithBom("id\tname\r\n1\t\"a\tb\"\r\n"), new CsvDialect('\t'), Utf16LE);
        Assert.Equal([2, 2 + 2 * 9], sink.Starts);
        Assert.Equal([2 + 2 * 9, 2 + 2 * 18], sink.Nexts);
        Assert.Equal([2, 2], sink.Fields);
    }

    [Fact]
    public void Scanner_Utf16_SplitPerByte_SameResult()
    {
        byte[] le = Utf16LeWithBom("id\tname\r\n1\t\"a\tb\n\"\"\"\r\n\t\n");
        var whole = ScanAll(le, new CsvDialect('\t'), Utf16LE);
        var split = ScanAll(le, new CsvDialect('\t'), Utf16LE, chunk: 1);
        Assert.Equal(3, whole.Records.Count);
        Assert.Equal([2, 2], whole.Fields[..2]);
        Assert.Equal(whole.Records, split.Records);

        byte[] be = [0xFE, 0xFF, .. Encoding.BigEndianUnicode.GetBytes("id\tname\r\n1\t\"a\tb\n\"\"\"\r\n\t\n")];
        Assert.Equal(whole.Records, ScanAll(be, new CsvDialect('\t'), Utf16BE).Records);
        Assert.Equal(whole.Records, ScanAll(be, new CsvDialect('\t'), Utf16BE, chunk: 3).Records);
    }

    [Fact]
    public void Scanner_Utf16_NonAsciiUnitsAreNotDelimiters()
    {
        // U+0A2C has low byte 0x2C (',') and U+2C0A high byte 0x2C / low byte 0x0A (LF): neither is a delimiter or LF.
        var sink = ScanAll(Utf16LeWithBom("ਬⰊ,b\n"), Comma, Utf16LE);
        Assert.Single(sink.Records);
        Assert.Equal(2, sink.Records[0].Fields);
    }

    private static byte[] UnclosedQuoteFile(out int lineCount)
    {
        var sb = new StringBuilder("h,v\n1,\"abc\n");
        lineCount = 0;
        while (sb.Length < (1 << 20) + 100_000) { sb.Append("x,y\n"); lineCount++; }
        return Ascii(sb.ToString());
    }

    [Theory]
    [InlineData(1 << 20)]
    [InlineData(64 << 10)]
    [InlineData(4 << 20)]
    public void Scanner_UnclosedQuote_MalformedAtFirstLf(int chunk)
    {
        byte[] data = UnclosedQuoteFile(out int lines);
        var sink = ScanAll(data, Comma, Utf8, chunk);

        Assert.Equal(2 + lines, sink.Records.Count);
        Assert.Equal((0, 4, 2, false), sink.Records[0]);
        Assert.Equal((4, 11, 2, true), sink.Records[1]);
        Assert.Equal((11, 15, 2, false), sink.Records[2]);
        Assert.All(sink.Records.Skip(2), r => { Assert.False(r.Malformed); Assert.Equal(2, r.Fields); });
        Assert.Equal(data.Length, sink.Records[^1].Next);
    }

    [Fact]
    public void Scanner_UnclosedQuote_FirstLfBeyondLimit_FoundInLaterCalls()
    {
        // The quoted field holds no LF for more than 1 MiB: the scanner keeps looking for the LF.
        byte[] data = [.. Ascii("1,\""), .. Enumerable.Repeat((byte)'a', (1 << 20) + 300_000), .. Ascii("\n2,z\n")];
        foreach (int chunk in new[] { 1 << 20, 100_000 })
        {
            var sink = ScanAll(data, Comma, Utf8, chunk);
            Assert.Equal(2, sink.Records.Count);
            Assert.True(sink.Records[0].Malformed);
            Assert.Equal(data.Length - 4, sink.Records[0].Next);
            Assert.Equal((data.Length - 4, data.Length, 2, false), sink.Records[1]);
        }
    }

    [Fact]
    public void Scanner_RecordOverMaxBytes_Malformed()
    {
        byte[] data = [.. Ascii("a\n"), .. Enumerable.Repeat((byte)'b', CsvScanner.MaxRecordBytes + 10), .. Ascii("\nc\n")];
        var sink = ScanAll(data, Comma, Utf8);
        Assert.Equal(3, sink.Records.Count);
        Assert.False(sink.Records[0].Malformed);
        Assert.True(sink.Records[1].Malformed);
        Assert.Equal(data.Length - 2, sink.Records[1].Next);
        Assert.Equal((data.Length - 2, data.Length, 1, false), sink.Records[2]);
    }

    [Theory]
    [InlineData(1 << 20)]
    [InlineData(4)]
    [InlineData(1)]
    public void Scanner_Final_UnclosedQuote_MalformedAtFirstLf(int chunk)
    {
        var sink = ScanAll(Ascii("a\n1,\"x\ny\nz\n"), Comma, Utf8, chunk);
        Assert.Equal([(0, 2, 1, false), (2, 7, 2, true), (7, 9, 1, false), (9, 11, 1, false)], sink.Records);
    }

    [Fact]
    public void Scanner_Final_UnclosedQuoteWithoutLf_MalformedAtEnd()
    {
        Assert.Equal([(0, 2, 1, false), (2, 8, 2, true)], ScanAll(Ascii("a\n1,\"xyz"), Comma, Utf8).Records);
        // A quote closed by the last byte is a closed field.
        Assert.Equal([(0, 5, 2, false)], ScanAll(Ascii("a,\"b\""), Comma, Utf8).Records);
    }

    [Fact]
    public void Scanner_Final_RescanAfterUnclosedQuote_TailIntact()
    {
        // The field stays open through the escaped "" pair; the rest is scanned again as fresh records.
        var sink = ScanAll(Ascii("1,\"x\n2,\"\"y\n3\n"), Comma, Utf8);
        Assert.Equal([(0, 5, 2, true), (5, 11, 2, false), (11, 13, 1, false)], sink.Records);
    }

    [Fact]
    public void Scanner_EndlessRecordOnEveryRestart_StaysLinear()
    {
        // Every line opens a quote closed on the next line, so a record restarted at any line never ends outside
        // quotes: without the literal re-scan each recovery would re-scan 16 MiB per line.
        const string line = "b\",\"a\n";
        int lines = (CsvScanner.MaxRecordBytes + (2 << 20)) / line.Length;
        byte[] data = Ascii(string.Concat(Enumerable.Repeat(line, lines)));

        var sink = ScanAll(data, Comma, Utf8, 1 << 20, out long fed);

        Assert.True(fed <= 2.2 * data.Length, $"{fed} bytes fed for {data.Length}");
        Assert.Equal(lines, sink.Records.Count);
        Assert.All(sink.Records, r => Assert.Equal(line.Length, r.Next - r.Start));
        Assert.True(sink.Records[0].Malformed);
        Assert.InRange(sink.Records.Count(r => r.Malformed), 1, 4);
    }

    [Theory]
    [InlineData((1 << 20) + 1)]
    [InlineData(65_537)]
    [InlineData(333_333)]
    public void Scanner_Utf16Le_UnclosedQuote_OddChunks(int chunk)
    {
        var sb = new StringBuilder("h\tv\n1\t\"abc\n");
        int lines = 0;
        while (sb.Length < (1 << 19) + 50_000) { sb.Append("x\ty\n"); lines++; }
        byte[] data = Utf16LeWithBom(sb.ToString());

        var sink = ScanAll(data, new CsvDialect('\t'), Utf16LE, chunk);

        Assert.Equal(2 + lines, sink.Records.Count);
        Assert.Equal((2, 2 + 2 * 4, 2, false), sink.Records[0]);
        Assert.Equal((2 + 2 * 4, 2 + 2 * 11, 2, true), sink.Records[1]);
        Assert.All(sink.Records.Skip(2), r => { Assert.False(r.Malformed); Assert.Equal(2, r.Fields); Assert.Equal(8, r.Next - r.Start); });
        Assert.Equal(data.Length, sink.Records[^1].Next);
    }

    [Fact]
    public void Scanner_Crlf_SplitBetweenCrAndLf()
    {
        byte[] data = Ascii("a;b\r\n1;2\r\n");
        var sink = new ListRecordSink();
        var scanner = new CsvScanner(new CsvDialect(';'), Utf8);
        scanner.Scan(data.AsSpan(0, 4), 0, sink, final: false);
        Assert.Empty(sink.Records);
        scanner.Scan(data.AsSpan(4, 5), 4, sink, final: false);
        scanner.Scan(data.AsSpan(9), 9, sink, final: true);
        Assert.Equal([(0, 5, 2, false), (5, 10, 2, false)], sink.Records);
    }

    [Fact]
    public void Scanner_Reset_RejectsOffsetInsideCodeUnit()
    {
        var scanner = new CsvScanner(new CsvDialect('\t'), Utf16LE);
        Assert.Throws<ArgumentException>(() => scanner.Reset(5));
        scanner.Reset(6);
        scanner.Reset(0);
    }

    [Fact]
    public void Scanner_NoQuoteDialect_QuotesAreLiteral()
    {
        var dialect = new CsvDialect('\t', CsvDialect.NoQuote);
        var sink = ScanAll(Ascii("\"a\tb\"\tc\n\"x\ny\"\n"), dialect, Utf8);
        Assert.Equal([0, 8, 11], sink.Starts);
        Assert.Equal([3, 1, 1], sink.Fields);
    }

    [Fact]
    public void Scanner_Reset_StartsFreshAtOffset()
    {
        var sink = new ListRecordSink();
        var scanner = new CsvScanner(Comma, Utf8);
        scanner.Scan(Ascii("a,\"b"), 0, sink, final: false);
        scanner.Reset(2);
        Assert.Equal(2, scanner.ResumeOffset);
        var fresh = new ListRecordSink();
        scanner.Scan(Ascii("x,y\n"), 2, fresh, final: true);
        Assert.Equal((2, 6, 2, false), fresh.Records.Single());
    }

    [Fact]
    public void Scanner_WrongBaseOffset_Throws()
    {
        var scanner = new CsvScanner(Comma, Utf8);
        scanner.Scan(Ascii("a\n"), 0, new ListRecordSink(), final: false);
        Assert.Throws<ArgumentException>(() => scanner.Scan(Ascii("b\n"), 5, new ListRecordSink(), final: false));
    }

    [Fact]
    public void Dialect_InvalidCharacters_Throw()
    {
        Assert.Throws<ArgumentException>(() => new CsvScanner(new CsvDialect('\n'), Utf8));
        Assert.Throws<ArgumentException>(() => new CsvScanner(new CsvDialect(',', ','), Utf8));
        Assert.Throws<ArgumentException>(() => new CsvScanner(new CsvDialect('§'), Utf8));
        _ = new CsvScanner(new CsvDialect('§'), Utf16LE);
    }
}
