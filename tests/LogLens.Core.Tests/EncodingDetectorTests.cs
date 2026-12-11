using System.Text;
using LogLens.Core.Text;

namespace LogLens.Core.Tests;

public class EncodingDetectorTests
{
    [Theory]
    [InlineData(new byte[] { 0xEF, 0xBB, 0xBF, 0x61 }, TextEncodingKind.Utf8Bom, 3)]
    [InlineData(new byte[] { 0xFF, 0xFE, 0x61, 0x00 }, TextEncodingKind.Utf16LE, 2)]
    [InlineData(new byte[] { 0xFE, 0xFF, 0x00, 0x61 }, TextEncodingKind.Utf16BE, 2)]
    public void Detect_Bom(byte[] sample, TextEncodingKind kind, int preamble)
    {
        var d = EncodingDetector.Detect(sample);
        Assert.Equal(kind, d.Kind);
        Assert.Equal(preamble, d.PreambleLength);
        Assert.Empty(d.Encoding.GetPreamble());
    }

    [Fact]
    public void Detect_Utf8WithoutBom()
    {
        var d = EncodingDetector.Detect(Encoding.UTF8.GetBytes("héllo"));
        Assert.Equal(TextEncodingKind.Utf8, d.Kind);
        Assert.Equal(0, d.PreambleLength);
        Assert.Equal(1, d.CodeUnitSize);
    }

    [Fact]
    public void Detect_TruncatedTrailingSequence_StillUtf8()
    {
        byte[] sample = [0x61, 0x62, 0xC3];
        Assert.Equal(TextEncodingKind.Utf8, EncodingDetector.Detect(sample).Kind);
    }

    [Fact]
    public void Detect_Latin1_IsSingleByte()
    {
        var d = EncodingDetector.Detect(new byte[] { 0x68, 0xE9, 0x6C });
        Assert.Equal(TextEncodingKind.SingleByte, d.Kind);
        Assert.Equal(1252, d.Encoding.CodePage);
        Assert.Equal("hél", d.Encoding.GetString([0x68, 0xE9, 0x6C]));
    }

    [Fact]
    public void Detect_Empty_IsUtf8()
    {
        var d = EncodingDetector.Detect([]);
        Assert.Equal(TextEncodingKind.Utf8, d.Kind);
        Assert.Equal(0, d.PreambleLength);
    }

    [Fact]
    public void Utf8Encoding_ReplacesInvalidBytes()
    {
        var d = EncodingDetector.Detect([]);
        Assert.Equal("�", d.Encoding.GetString([0xFF]));
    }

    [Fact]
    public void Utf16_CodeUnitSizeIsTwo()
    {
        Assert.Equal(2, EncodingDetector.Detect(new byte[] { 0xFF, 0xFE }).CodeUnitSize);
    }

    [Fact]
    public void FromEncoding_KeepsMatchingBom()
    {
        var d = EncodingDetector.FromEncoding(Encoding.Unicode, new byte[] { 0xFF, 0xFE, 0x61, 0 });
        Assert.Equal(TextEncodingKind.Utf16LE, d.Kind);
        Assert.Equal(2, d.PreambleLength);
    }

    [Fact]
    public void FromEncoding_NonMatchingBom_ZeroPreamble()
    {
        var d = EncodingDetector.FromEncoding(Encoding.Unicode, new byte[] { 0x61, 0 });
        Assert.Equal(TextEncodingKind.Utf16LE, d.Kind);
        Assert.Equal(0, d.PreambleLength);
        var u = EncodingDetector.FromEncoding(Encoding.UTF8, new byte[] { 0xFF, 0xFE });
        Assert.Equal(TextEncodingKind.Utf8, u.Kind);
        Assert.Equal(0, u.PreambleLength);
    }

    [Fact]
    public void FromEncoding_Utf8Bom_And_SingleByte()
    {
        var a = EncodingDetector.FromEncoding(Encoding.UTF8, new byte[] { 0xEF, 0xBB, 0xBF, 0x61 });
        Assert.Equal(TextEncodingKind.Utf8Bom, a.Kind);
        Assert.Equal(3, a.PreambleLength);
        var b = EncodingDetector.FromEncoding(Encoding.GetEncoding(1251), new byte[] { 0xEF, 0xBB, 0xBF });
        Assert.Equal(TextEncodingKind.SingleByte, b.Kind);
        Assert.Equal(0, b.PreambleLength);
        Assert.Equal(1251, b.Encoding.CodePage);
    }

    [Theory]
    [InlineData(new byte[] { 0x61, 0xC3 }, TextEncodingKind.Utf8)]                    // 2-byte lead
    [InlineData(new byte[] { 0x61, 0xE2, 0x82 }, TextEncodingKind.Utf8)]              // 3-byte, 2 of 3
    [InlineData(new byte[] { 0x61, 0xE2 }, TextEncodingKind.Utf8)]                    // 3-byte, 1 of 3
    [InlineData(new byte[] { 0x61, 0xF0, 0x9F, 0x98 }, TextEncodingKind.Utf8)]        // emoji, 3 of 4
    [InlineData(new byte[] { 0x61, 0xF0, 0x9F }, TextEncodingKind.Utf8)]              // continuation walk
    [InlineData(new byte[] { 0x61, 0xF0 }, TextEncodingKind.Utf8)]
    [InlineData(new byte[] { 0x61, 0x62, 0x63, 0xFF }, TextEncodingKind.SingleByte)]  // never a lead
    [InlineData(new byte[] { 0x61, 0xF5 }, TextEncodingKind.SingleByte)]
    [InlineData(new byte[] { 0x61, 0xC0 }, TextEncodingKind.SingleByte)]
    [InlineData(new byte[] { 0x61, 0xE0, 0x80 }, TextEncodingKind.SingleByte)]        // overlong
    [InlineData(new byte[] { 0x61, 0xF4, 0x90 }, TextEncodingKind.SingleByte)]        // > U+10FFFF
    [InlineData(new byte[] { 0x61, 0xED, 0xA0 }, TextEncodingKind.SingleByte)]        // surrogate
    [InlineData(new byte[] { 0x61, 0x62, 0xE9, 0x63, 0x64 }, TextEncodingKind.SingleByte)] // invalid mid-sample
    [InlineData(new byte[] { 0x61, 0x80, 0x62 }, TextEncodingKind.SingleByte)]        // stray continuation
    public void Detect_TailHandling(byte[] sample, TextEncodingKind kind)
        => Assert.Equal(kind, EncodingDetector.Detect(sample).Kind);

    [Fact]
    public void Detect_WholeFileEndingInLeadByte_IsSingleByte()
    {
        byte[] sample = [0x63, 0x61, 0x66, 0xE9]; // "caf" + Latin-1 é
        Assert.Equal(TextEncodingKind.SingleByte, EncodingDetector.Detect(sample, sampleIsWholeFile: true).Kind);
    }

    [Fact]
    public void Detect_PartialSampleEndingInLeadByte_IsUtf8()
    {
        byte[] sample = [0x63, 0x61, 0x66, 0xE9];
        Assert.Equal(TextEncodingKind.Utf8, EncodingDetector.Detect(sample, sampleIsWholeFile: false).Kind);
    }

    private static byte[] Utf8WithInvalid(int validSequences, int invalidBytes)
    {
        var bytes = new List<byte>();
        for (int i = 0; i < validSequences; i++)
        {
            bytes.AddRange(Encoding.UTF8.GetBytes(i % 2 == 0 ? "é" : "日本"));
            bytes.Add(0x20);
        }
        for (int i = 0; i < invalidBytes; i++) { bytes.Add(0xFF); bytes.Add(0x20); }
        return [.. bytes];
    }

    // "é" = 1 sequence, "日本" = 2 sequences: 40 iterations = 20 + 40 = 60 valid sequences.
    [Theory]
    [InlineData(40, 0, TextEncodingKind.Utf8)]
    [InlineData(40, 1, TextEncodingKind.Utf8)]
    [InlineData(40, 14, TextEncodingKind.Utf8)]        // 60 >= 4*14=56
    [InlineData(40, 16, TextEncodingKind.SingleByte)]  // 60 <  4*16=64
    [InlineData(40, 60, TextEncodingKind.SingleByte)]
    public void Detect_TolerantUtf8_RatioRule(int iterations, int invalid, TextEncodingKind kind)
        => Assert.Equal(kind, EncodingDetector.Detect(Utf8WithInvalid(iterations, invalid)).Kind);

    [Fact]
    public void Detect_TolerantUtf8_ExactlyFourTimes_IsUtf8()
    {
        // 4 valid sequences ("é" x4), 1 invalid byte: 4 >= 4*1.
        byte[] sample = [.. Encoding.UTF8.GetBytes("éééé "), 0xFF];
        Assert.Equal(TextEncodingKind.Utf8, EncodingDetector.Detect(sample).Kind);
    }

    [Fact]
    public void Detect_TolerantUtf8_DecodesInvalidAsReplacement()
    {
        var d = EncodingDetector.Detect(Utf8WithInvalid(40, 1));
        Assert.Contains('\uFFFD', d.Encoding.GetString(Utf8WithInvalid(40, 1)));
    }

    [Fact]
    public void Detect_Windows1252Text_IsSingleByte()
    {
        byte[] sample = Encoding.GetEncoding(1252).GetBytes(string.Concat(Enumerable.Repeat("Café résumé naïve ", 20)));
        Assert.Contains((byte)0xE9, sample);
        Assert.Equal(TextEncodingKind.SingleByte, EncodingDetector.Detect(sample).Kind);
    }

    [Fact]
    public void Detect_AsciiWithOneInvalidByte_IsSingleByte()
        => Assert.Equal(TextEncodingKind.SingleByte,
            EncodingDetector.Detect([.. "plain ascii text "u8.ToArray(), 0xFF]).Kind);

    [Fact]
    public void Detect_TolerantUtf8_TruncatedTailStillIgnored()
    {
        byte[] sample = [.. Utf8WithInvalid(40, 1), 0xE6, 0x97]; // cut inside "日"
        Assert.Equal(TextEncodingKind.Utf8, EncodingDetector.Detect(sample).Kind);
    }
}
