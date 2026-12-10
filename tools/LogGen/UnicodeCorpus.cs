using System.Text;

namespace LogGen;

/// <summary>Multi-script lines for Unicode rendering tests (spec §7.10): shaping, bidi, wide chars, emoji,
/// font fallback, control characters and invalid sequences. One sample per line of the corpus file.</summary>
public static class UnicodeCorpus
{
    private const string Fffd = "�";

    /// <summary>Named samples (decoded text; <c>invalid-utf8</c> holds U+FFFD where the file has byte FF).</summary>
    public static IReadOnlyList<(string Name, string Text)> Samples { get; } =
    [
        ("latin-accents", "àèìòù ÀÈÌÒÙ çÇ ß ø Å ł œ"),
        ("combining", "é ñ"),            // "é ñ" as base + combining mark
        ("cjk", "日本語のログ 中文日志 한국어 로그"),
        ("emoji-zwj", "👩‍💻 deploy ✅ 🇮🇹"),
        ("arabic-mixed", "ERROR خطأ في الاتصال id=42"),
        ("hebrew-mixed", "WARN שגיאה 17"),
        ("devanagari", "त्रुटि"),
        ("thai", "ข้อผิดพลาด"),
        ("control", "a\0b\u001Bc"),
        ("invalid-utf8", "a" + Fffd + "b"),
        ("long-combining", "a" + new string('́', 200)),
    ];

    /// <summary>Writes every sample as one LF-terminated line. In UTF-8 the <c>invalid-utf8</c> line is the raw
    /// bytes 61 FF 62 (invalid on purpose); in UTF-16 LE the file has a BOM and U+FFFD stands for it.</summary>
    public static void WriteFile(string path, Encoding encoding)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(encoding);
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        bool utf8 = encoding.CodePage == Encoding.UTF8.CodePage;
        var preamble = encoding.GetPreamble();
        fs.Write(preamble);
        foreach (var (name, text) in Samples)
        {
            if (utf8 && name == "invalid-utf8") fs.Write([0x61, 0xFF, 0x62]);
            else fs.Write(encoding.GetBytes(text));
            fs.Write(encoding.GetBytes("\n"));
        }
    }
}
