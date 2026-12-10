using System.Text;
using MLogPad.Core.IO;
using MLogPad.Core.Text;

namespace MLogPad.Core.Tests;

public class LineScannerTests
{
    private static readonly DetectedEncoding Utf8 = new(TextEncodingKind.Utf8, new UTF8Encoding(false), 0);
    private static readonly DetectedEncoding Utf8Bom = new(TextEncodingKind.Utf8Bom, new UTF8Encoding(false), 3);
    private static readonly DetectedEncoding Utf16LE = new(TextEncodingKind.Utf16LE, new UnicodeEncoding(false, false), 2);
    private static readonly DetectedEncoding Utf16BE = new(TextEncodingKind.Utf16BE, new UnicodeEncoding(true, false), 2);

    private static long[] Starts(LineIndex index)
    {
        var result = new long[index.LineCount];
        for (int i = 0; i < result.Length; i++) result[i] = index.GetLineStart(i);
        return result;
    }

    private static LineIndex ScanAll(byte[] data, DetectedEncoding encoding, int bufferSize = 1 << 20)
    {
        var index = new LineIndex();
        new LineScanner(index, encoding, bufferSize).Scan(new ByteArraySource(data), data.Length, CancellationToken.None);
        return index;
    }

    private static byte[] Ascii(string s) => Encoding.ASCII.GetBytes(s);

    private static byte[] Concat(byte[] a, byte[] b) => [.. a, .. b];

    [Fact]
    public void SimpleLines()
    {
        var index = ScanAll(Ascii("a\nbb\nccc"), Utf8);
        Assert.Equal([0, 2, 5], Starts(index));
        Assert.Equal(8, index.ScannedBytes);
        Assert.Equal(2, index.LfCount);
        Assert.Equal(0, index.CrLfCount);
    }

    [Theory]
    [InlineData("a\nb\n", new long[] { 0, 2 })]
    [InlineData("", new long[0])]
    [InlineData("\n", new long[] { 0 })]
    public void TrailingLf_NoExtraEmptyLine(string text, long[] expected)
    {
        Assert.Equal(expected, Starts(ScanAll(Ascii(text), Utf8)));
    }

    [Fact]
    public void CrLf_SplitAcrossBuffers()
    {
        var index = ScanAll(Ascii("ab\r\ncd\r\n"), Utf8, bufferSize: 3);
        Assert.Equal([0, 4], Starts(index));
        Assert.Equal(2, index.CrLfCount);
        Assert.Equal(2, index.LfCount);
        Assert.Equal(8, index.ScannedBytes);
    }

    [Fact]
    public void Utf8Bom_FirstLineStartsAfterPreamble()
    {
        var data = Concat([0xEF, 0xBB, 0xBF], Ascii("x\ny"));
        Assert.Equal([3, 5], Starts(ScanAll(data, Utf8Bom)));
    }

    [Fact]
    public void Utf8Bom_OnlyPreamble_NoLines()
    {
        Assert.Empty(Starts(ScanAll([0xEF, 0xBB, 0xBF], Utf8Bom)));
    }

    [Fact]
    public void Utf16LE_Lines()
    {
        var data = Concat([0xFF, 0xFE], Encoding.Unicode.GetBytes("a\nb"));
        Assert.Equal([2, 6], Starts(ScanAll(data, Utf16LE, bufferSize: 5)));
    }

    [Fact]
    public void Utf16LE_HighByte0A_IsNotLf()
    {
        // U+0A41 is encoded 41 0A in UTF-16LE: the 0x0A byte is at an odd offset.
        var data = Concat([0xFF, 0xFE], Encoding.Unicode.GetBytes("ੁੁ\nb"));
        var index = ScanAll(data, Utf16LE, bufferSize: 5);
        Assert.Equal([2, 8], Starts(index));
        Assert.Equal(1, index.LfCount);
    }

    [Fact]
    public void Utf16LE_CrLf_Counted()
    {
        var data = Concat([0xFF, 0xFE], Encoding.Unicode.GetBytes("a\r\nb\r\n"));
        var index = ScanAll(data, Utf16LE, bufferSize: 5);
        Assert.Equal([2, 8], Starts(index));
        Assert.Equal(2, index.CrLfCount);
        Assert.Equal(2, index.LfCount);
    }

    [Fact]
    public void Utf16BE_Lines()
    {
        var data = Concat([0xFE, 0xFF], Encoding.BigEndianUnicode.GetBytes("a\nb"));
        Assert.Equal([2, 6], Starts(ScanAll(data, Utf16BE)));
    }

    [Fact]
    public void Utf16BE_HighByte0A_IsNotLf()
    {
        // U+0A41 is encoded 0A 41 in UTF-16BE: the 0x0A byte is the high byte of the unit.
        var data = Concat([0xFE, 0xFF], Encoding.BigEndianUnicode.GetBytes("ੁ\nb"));
        var index = ScanAll(data, Utf16BE, bufferSize: 5);
        Assert.Equal([2, 6], Starts(index));
        Assert.Equal(1, index.LfCount);
    }

    [Fact]
    public void Utf16_OddEndOffset_RoundedDownToCodeUnit()
    {
        var data = Concat([0xFF, 0xFE], Encoding.Unicode.GetBytes("a\nb"));
        var index = new LineIndex();
        new LineScanner(index, Utf16LE).Scan(new ByteArraySource(data), 7, CancellationToken.None);
        Assert.Equal(6, index.ScannedBytes);
        Assert.Equal([2], Starts(index)); // the start at 6 is deferred: nothing scanned beyond it yet
    }

    [Fact]
    public void Incremental()
    {
        var index = new LineIndex();
        var scanner = new LineScanner(index, Utf8);
        scanner.Scan(new ByteArraySource(Ascii("a\nb")), 3, CancellationToken.None);
        Assert.Equal([0, 2], Starts(index));
        scanner.Scan(new ByteArraySource(Ascii("a\nb\nc")), 5, CancellationToken.None);
        Assert.Equal([0, 2, 4], Starts(index));
        Assert.Equal(5, index.ScannedBytes);
        Assert.Equal(2, index.LfCount);
    }

    [Fact]
    public void Incremental_DeferredStart()
    {
        var index = new LineIndex();
        var scanner = new LineScanner(index, Utf8);
        scanner.Scan(new ByteArraySource(Ascii("a\n")), 2, CancellationToken.None);
        Assert.Equal([0], Starts(index));
        scanner.Scan(new ByteArraySource(Ascii("a\nb")), 3, CancellationToken.None);
        Assert.Equal([0, 2], Starts(index));
    }

    [Fact]
    public void Incremental_CrLfAcrossScans()
    {
        var index = new LineIndex();
        var scanner = new LineScanner(index, Utf8);
        scanner.Scan(new ByteArraySource(Ascii("a\r")), 2, CancellationToken.None);
        scanner.Scan(new ByteArraySource(Ascii("a\r\nb")), 4, CancellationToken.None);
        Assert.Equal([0, 3], Starts(index));
        Assert.Equal(1, index.CrLfCount);
    }

    [Fact]
    public void ShortRead_TreatedAsEndOfScan()
    {
        var index = new LineIndex();
        new LineScanner(index, Utf8).Scan(new ByteArraySource(Ascii("a\nb")), 100, CancellationToken.None);
        Assert.Equal([0, 2], Starts(index));
        Assert.Equal(3, index.ScannedBytes);
    }

    [Fact]
    public void Progress_ReportedPerBuffer()
    {
        var reported = new List<long>();
        var index = new LineIndex();
        new LineScanner(index, Utf8, bufferSize: 4)
            .Scan(new ByteArraySource(Ascii("0123456789")), 10, CancellationToken.None, reported.Add);
        Assert.Equal([4, 8, 10], reported);
    }

    [Fact]
    public void Reset_ClearsIndexAndState()
    {
        var index = new LineIndex();
        var scanner = new LineScanner(index, Utf8);
        scanner.Scan(new ByteArraySource(Ascii("a\r\n")), 3, CancellationToken.None);
        scanner.Reset();
        Assert.Equal(0, index.LineCount);
        Assert.Equal(0, index.ScannedBytes);
        scanner.Scan(new ByteArraySource(Ascii("\nx")), 2, CancellationToken.None);
        Assert.Equal([0, 1], Starts(index));
        Assert.Equal(0, index.CrLfCount); // the CR from before Reset does not leak
    }

    [Fact]
    public void Cancellation()
    {
        var index = new LineIndex();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var scanner = new LineScanner(index, Utf8, bufferSize: 2);
        var data = Ascii("a\nb\nc\n");
        Assert.Throws<OperationCanceledException>(
            () => scanner.Scan(new ByteArraySource(data), data.Length, cts.Token));
        Assert.Equal(0, index.ScannedBytes);
        Assert.Equal(0, index.LineCount);

        // Index is a consistent prefix: a later scan completes it correctly.
        scanner.Scan(new ByteArraySource(data), data.Length, CancellationToken.None);
        Assert.Equal([0, 2, 4], Starts(index));
    }

    [Fact]
    public void Cancellation_MidScan_LeavesConsistentPrefix()
    {
        var index = new LineIndex();
        using var cts = new CancellationTokenSource();
        var scanner = new LineScanner(index, Utf8, bufferSize: 2);
        var data = Ascii("a\nb\nc\nd\n");
        Assert.Throws<OperationCanceledException>(() => scanner.Scan(
            new ByteArraySource(data), data.Length, cts.Token, p => { if (p >= 4) cts.Cancel(); }));
        Assert.Equal(4, index.ScannedBytes);
        Assert.Equal([0, 2], Starts(index));
        Assert.Equal(2, index.LfCount);

        scanner.Scan(new ByteArraySource(data), data.Length, CancellationToken.None);
        Assert.Equal([0, 2, 4, 6], Starts(index));
        Assert.Equal(4, index.LfCount);
    }

    [Fact]
    public void RandomContent_MatchesNaive()
    {
        var rng = new Random(1);
        byte[][] alphabet = [[(byte)'a'], [(byte)'\r'], [(byte)'\n'], [0xC3, 0xA9]];
        for (int c = 0; c < 200; c++)
        {
            var bytes = new List<byte>();
            int tokens = rng.Next(0, 60);
            for (int t = 0; t < tokens; t++) bytes.AddRange(alphabet[rng.Next(alphabet.Length)]);
            byte[] data = [.. bytes];

            var (expected, lf, crlf) = Naive(data);

            var full = ScanAll(data, Utf8, bufferSize: 7);
            Assert.Equal(expected, Starts(full));
            Assert.Equal(lf, full.LfCount);
            Assert.Equal(crlf, full.CrLfCount);

            // Same result when the file "grows" in random increments.
            var inc = new LineIndex();
            var scanner = new LineScanner(inc, Utf8, bufferSize: 7);
            var source = new ByteArraySource(data);
            long end = 0;
            while (end < data.Length)
            {
                end = Math.Min(data.Length, end + rng.Next(1, 12));
                scanner.Scan(source, end, CancellationToken.None);
            }
            Assert.Equal(expected, Starts(inc));
            Assert.Equal(lf, inc.LfCount);
            Assert.Equal(crlf, inc.CrLfCount);
        }
    }

    private static (long[] Starts, long Lf, long CrLf) Naive(byte[] data)
    {
        var starts = new List<long>();
        long lf = 0, crlf = 0;
        if (data.Length > 0) starts.Add(0);
        for (int i = 0; i < data.Length; i++)
        {
            if (data[i] != (byte)'\n') continue;
            lf++;
            if (i > 0 && data[i - 1] == (byte)'\r') crlf++;
            if (i + 1 < data.Length) starts.Add(i + 1);
        }
        return ([.. starts], lf, crlf);
    }

    [Fact]
    public void LongestLine_CompleteLinesIncludeTerminator_FirstWins()
    {
        var index = ScanAll(Ascii("a\nbbbb\ncc\ndddd\n"), Utf8);
        Assert.Equal((1, 5), index.LongestLine);
    }

    [Fact]
    public void LongestLine_PartialLastLineCounts()
    {
        var index = ScanAll(Ascii("a\nbb\nccccccc"), Utf8);
        Assert.Equal((2, 7), index.LongestLine);
    }

    [Fact]
    public void LongestLine_AcrossSmallBuffers_AndPreamble()
    {
        var data = Concat([0xEF, 0xBB, 0xBF], Ascii("ab\ncdefgh\ni\n"));
        var index = ScanAll(data, Utf8Bom, bufferSize: 4);
        Assert.Equal((1, 7), index.LongestLine);
    }

    [Fact]
    public void LongestLine_EmptyAndAfterReset()
    {
        var index = new LineIndex();
        Assert.Equal((0, 0), index.LongestLine);
        var scanner = new LineScanner(index, Utf8);
        var data = Ascii("abcdef\ng\n");
        scanner.Scan(new ByteArraySource(data), data.Length, CancellationToken.None);
        Assert.Equal((0, 7), index.LongestLine);
        scanner.Reset();
        Assert.Equal((0, 0), index.LongestLine);
        var data2 = Ascii("x\nyy\n");
        scanner.Scan(new ByteArraySource(data2), data2.Length, CancellationToken.None);
        Assert.Equal((1, 3), index.LongestLine);
    }

    [Fact]
    public void LongestLine_GrowsWithIncrementalScan()
    {
        var index = new LineIndex();
        var scanner = new LineScanner(index, Utf8);
        var data = Ascii("aa\nbbbbbb");
        scanner.Scan(new ByteArraySource(data), 5, CancellationToken.None);
        Assert.Equal((0, 3), index.LongestLine); // "aa\n" beats the partial "bb"
        scanner.Scan(new ByteArraySource(data), data.Length, CancellationToken.None);
        Assert.Equal((1, 6), index.LongestLine);
    }
}
