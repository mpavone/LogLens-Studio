using System.Buffers;
using System.Text;
using System.Text.Unicode;

namespace LogLens.Core.Text;

public static class EncodingDetector
{
    public const int SampleSize = 65536;

    static EncodingDetector() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// <param name="sampleIsWholeFile">True when <paramref name="sample"/> is the entire file, so a
    /// trailing incomplete UTF-8 sequence is genuinely invalid rather than cut by the sample size.</param>
    public static DetectedEncoding Detect(ReadOnlySpan<byte> sample, int fallbackCodePage = 1252, bool sampleIsWholeFile = false)
    {
        if (sample.StartsWith(Utf8Bom)) return Make(TextEncodingKind.Utf8Bom, 3, fallbackCodePage);
        if (sample.StartsWith(Utf16LeBom)) return Make(TextEncodingKind.Utf16LE, 2, fallbackCodePage);
        if (sample.StartsWith(Utf16BeBom)) return Make(TextEncodingKind.Utf16BE, 2, fallbackCodePage);

        var body = sampleIsWholeFile ? sample : sample[..(sample.Length - IncompleteTailLength(sample))];
        return Utf8.IsValid(body) || IsMostlyUtf8(body)
            ? Make(TextEncodingKind.Utf8, 0, fallbackCodePage)
            : Make(TextEncodingKind.SingleByte, 0, fallbackCodePage);
    }

    public static DetectedEncoding FromEncoding(Encoding encoding, ReadOnlySpan<byte> sample)
    {
        switch (encoding.CodePage)
        {
            case 12000 or 12001:
                throw new NotSupportedException("UTF-32 is not supported.");
            case 65000:
                throw new NotSupportedException("UTF-7 is not supported.");
            case 65001:
                return sample.StartsWith(Utf8Bom)
                    ? Make(TextEncodingKind.Utf8Bom, 3, 1252)
                    : Make(TextEncodingKind.Utf8, 0, 1252);
            case 1200:
                return Make(TextEncodingKind.Utf16LE, sample.StartsWith(Utf16LeBom) ? 2 : 0, 1252);
            case 1201:
                return Make(TextEncodingKind.Utf16BE, sample.StartsWith(Utf16BeBom) ? 2 : 0, 1252);
            default:
                if (!encoding.GetBytes("\n").AsSpan().SequenceEqual<byte>([0x0A]))
                    throw new NotSupportedException($"Encoding '{encoding.WebName}' is not ASCII-compatible (LF is not 0x0A).");
                return Make(TextEncodingKind.SingleByte, 0, encoding.CodePage);
        }
    }

    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];
    private static readonly byte[] Utf16LeBom = [0xFF, 0xFE];
    private static readonly byte[] Utf16BeBom = [0xFE, 0xFF];

    private static DetectedEncoding Make(TextEncodingKind kind, int preamble, int codePage)
    {
        Encoding encoding = kind switch
        {
            TextEncodingKind.Utf8 or TextEncodingKind.Utf8Bom => new UTF8Encoding(false, false),
            TextEncodingKind.Utf16LE => new UnicodeEncoding(false, false, false),
            TextEncodingKind.Utf16BE => new UnicodeEncoding(true, false, false),
            _ => Encoding.GetEncoding(codePage, EncoderFallback.ReplacementFallback, DecoderFallback.ReplacementFallback),
        };
        return new DetectedEncoding(kind, encoding, preamble);
    }

    /// <summary>Tolerant UTF-8 (spec 7.2): the count of well-formed multi-byte sequences is at least four times
    /// the count of invalid sequences (one per U+FFFD the decoder would emit). ASCII counts as neither.</summary>
    private static bool IsMostlyUtf8(ReadOnlySpan<byte> s)
    {
        long valid = 0, invalid = 0;
        while (!s.IsEmpty)
        {
            if (s[0] < 0x80)
            {
                int ascii = s.IndexOfAnyInRange((byte)0x80, (byte)0xFF);
                if (ascii < 0) break;
                s = s[ascii..];
                continue;
            }
            var status = Rune.DecodeFromUtf8(s, out _, out int consumed);
            if (status == OperationStatus.Done) valid++;
            else invalid++; // InvalidData, or NeedMoreData for a genuinely truncated whole-file tail
            s = s[Math.Max(consumed, 1)..];
        }
        return valid >= 4 * invalid && valid > 0;
    }

    /// <summary>Length (0..3) of a trailing, incomplete-but-so-far-valid UTF-8 sequence.</summary>
    private static int IncompleteTailLength(ReadOnlySpan<byte> s)
    {
        for (int back = 1; back <= 3 && back <= s.Length; back++)
        {
            byte b = s[^back];
            if ((b & 0xC0) == 0x80) continue; // continuation, keep looking for the lead
            int need = b switch
            {
                >= 0xC2 and <= 0xDF => 2,
                >= 0xE0 and <= 0xEF => 3,
                >= 0xF0 and <= 0xF4 => 4,
                _ => 0, // 0xC0/0xC1/0xF5..0xFF can never start a sequence
            };
            if (need <= back) return 0;
            if (back >= 2)
            {
                byte second = s[^(back - 1)];
                bool ok = b switch
                {
                    0xE0 => second >= 0xA0,
                    0xED => second <= 0x9F,
                    0xF0 => second >= 0x90,
                    0xF4 => second <= 0x8F,
                    _ => true,
                };
                if (!ok) return 0;
            }
            return back;
        }
        return 0;
    }
}
