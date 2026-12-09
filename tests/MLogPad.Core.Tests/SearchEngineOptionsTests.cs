using System.Text;
using System.Text.RegularExpressions;
using MLogPad.Core.Documents;
using MLogPad.Core.Search;
using MLogPad.Core.Tests.TestSupport;

namespace MLogPad.Core.Tests;

public class SearchEngineOptionsTests
{
    private static readonly LogDocumentOptions Manual = new() { MonitorChanges = false };
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<List<SearchHit>> Run(string text, SearchQuery query)
    {
        using var f = TempFile.WithText(text);
        using var doc = LogDocument.Open(f.Path, Manual);
        await doc.WaitForIndexAsync(Ct);
        var hits = new List<SearchHit>();
        await foreach (var hit in new SearchEngine().FindAllAsync(doc, query, ct: Ct)) hits.Add(hit);
        return hits;
    }

    [Fact]
    public async Task IgnoreCase_MatchesAnyCase()
    {
        var hits = await Run("Error\nerror!\nok", new SearchQuery("ERROR", MatchCase: false));
        Assert.Equal([0L, 1L], hits.Select(h => h.Line));
    }

    [Fact]
    public async Task IgnoreCase_NonAscii()
    {
        var hits = await Run("été", new SearchQuery("ÉTÉ", MatchCase: false));
        Assert.Equal([new SearchHit(0, 0, 3)], hits);
    }

    [Fact]
    public async Task WholeWord_Literal()
    {
        var hits = await Run("foobar foo _foo foo1 (foo)", new SearchQuery("foo", WholeWord: true));
        Assert.Equal([7, 22], hits.Select(h => h.MatchStart));
    }

    [Fact]
    public async Task WholeWord_IgnoreCase()
    {
        var hits = await Run("Foobar FOO _foo", new SearchQuery("foo", MatchCase: false, WholeWord: true));
        Assert.Equal([7], hits.Select(h => h.MatchStart));
    }

    [Fact]
    public async Task WholeWord_NonLatin()
    {
        var hits = await Run("日本語 日本", new SearchQuery("日本", WholeWord: true));
        Assert.Equal([4], hits.Select(h => h.MatchStart));
    }

    [Fact]
    public async Task Regex_Matches()
    {
        var hits = await Run("id 123-45\nx", new SearchQuery(@"\d{3}-\d{2}", SearchMode.Regex));
        Assert.Equal([new SearchHit(0, 3, 6)], hits);
    }

    [Fact]
    public async Task Regex_IgnoreCaseAndWholeWord()
    {
        var hits = await Run("Err xerr ERR err_", new SearchQuery("err", SearchMode.Regex, MatchCase: false, WholeWord: true));
        Assert.Equal([0, 9], hits.Select(h => h.MatchStart));
    }

    [Fact]
    public async Task Regex_CaseSensitiveByDefault()
    {
        Assert.Empty(await Run("ERR", new SearchQuery("err", SearchMode.Regex)));
    }

    [Fact]
    public async Task Regex_Invalid_ThrowsSynchronously()
    {
        using var f = TempFile.WithText("x");
        using var doc = LogDocument.Open(f.Path, Manual);
        await doc.WaitForIndexAsync(Ct);
        Assert.Throws<InvalidSearchPatternException>(() =>
            new SearchEngine().FindAllAsync(doc, new SearchQuery("(", SearchMode.Regex), ct: Ct));
    }

    [Fact]
    public async Task Regex_NonBacktracking_UnsupportedConstruct_ThrowsSynchronously()
    {
        using var f = TempFile.WithText("aa");
        using var doc = LogDocument.Open(f.Path, Manual);
        await doc.WaitForIndexAsync(Ct);
        Assert.Throws<InvalidSearchPatternException>(() =>
            new SearchEngine().FindAllAsync(doc, new SearchQuery(@"(a)\1", SearchMode.Regex, NonBacktracking: true), ct: Ct));
    }

    [Fact]
    public async Task Regex_Timeout_SurfacesAsInvalidSearchPattern()
    {
        var q = new SearchQuery("(a+)+$", SearchMode.Regex) { RegexTimeout = TimeSpan.FromMilliseconds(10) };
        await Assert.ThrowsAsync<InvalidSearchPatternException>(() => Run(new string('a', 40) + "!", q));
    }

    [Fact]
    public async Task Regex_Timeout_SurfacesFromCountAndFindNext()
    {
        using var f = TempFile.WithText(new string('a', 40) + "!");
        using var doc = LogDocument.Open(f.Path, Manual);
        await doc.WaitForIndexAsync(Ct);
        var q = new SearchQuery("(a+)+$", SearchMode.Regex) { RegexTimeout = TimeSpan.FromMilliseconds(10) };
        var engine = new SearchEngine();
        await Assert.ThrowsAsync<InvalidSearchPatternException>(() => engine.CountAsync(doc, q, ct: Ct));
        await Assert.ThrowsAsync<InvalidSearchPatternException>(() => engine.FindNextAsync(doc, q, 0, 0, ct: Ct));
    }

    [Fact]
    public async Task Regex_NonBacktracking_Completes()
    {
        var q = new SearchQuery("(a+)+$", SearchMode.Regex, NonBacktracking: true)
            { RegexTimeout = TimeSpan.FromMilliseconds(10) };
        Assert.Empty(await Run(new string('a', 40) + "!", q));
    }

    [Fact]
    public async Task Regex_ZeroLengthMatches_Skipped()
    {
        Assert.Empty(await Run("abc\ndef", new SearchQuery("^", SearchMode.Regex)));
    }

    /// <summary>
    /// Both search paths (byte pre-filter: case-sensitive literal; every line decoded: ignore case,
    /// regex) agree with matching each <c>GetLine</c> text:
    /// across chunk and buffer boundaries, LF/CRLF, a trailing CR without LF, multi-byte and
    /// UTF-16 text, lines longer than the read buffer and an unterminated last line.
    /// </summary>
    [Theory]
    [InlineData("utf-8", 16L)]
    [InlineData("utf-8", 4096L)]
    [InlineData("utf-8", 8L * 1024 * 1024)]
    [InlineData("utf-16", 16L)]
    [InlineData("utf-16", 8L * 1024 * 1024)]
    [InlineData("utf-16BE", 64L)]
    public async Task SearchPaths_MatchGetLine(string encodingName, long chunkBytes)
    {
        var rng = new Random(11);
        string[] words = ["Needle", "needle", "hay", "NEEDLE!", "é", "日本", "x", "", "\r"];
        var sb = new StringBuilder();
        for (int i = 0; i < 3000; i++)
        {
            int n = rng.Next(0, 10);
            for (int w = 0; w < n; w++) sb.Append(words[rng.Next(words.Length)]).Append(' ');
            if (i % 500 == 7) sb.Append(new string('z', 5000)).Append("needle");
            if (rng.Next(3) == 0) sb.Append("needle");
            sb.Append(rng.Next(2) == 0 ? "\n" : "\r\n");
        }
        sb.Append("last needle\r");
        using var f = TempFile.WithText(sb.ToString(), Encoding.GetEncoding(encodingName));
        using var doc = LogDocument.Open(f.Path, Manual);
        await doc.WaitForIndexAsync(Ct);
        var engine = new SearchEngine(maxParallelism: 4, chunkBytes: chunkBytes);

        foreach (var (query, regex) in new[]
        {
            (new SearchQuery("needle"), new Regex("needle")),
            (new SearchQuery("日本 n"), new Regex("日本 n")),
            (new SearchQuery("NEEDLE", MatchCase: false), new Regex("NEEDLE", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
            (new SearchQuery("needle$", SearchMode.Regex), new Regex("needle$")),
            (new SearchQuery("e+d", SearchMode.Regex, WholeWord: false), new Regex("e+d")),
        })
        {
            var expected = new List<SearchHit>();
            for (long line = 0; line < doc.LineCount; line++)
                foreach (Match m in regex.Matches(doc.GetLine(line, int.MaxValue).Text))
                    expected.Add(new SearchHit(line, m.Index, m.Length));
            var hits = new List<SearchHit>();
            await foreach (var hit in engine.FindAllAsync(doc, query, ct: Ct)) hits.Add(hit);
            Assert.NotEmpty(expected);
            Assert.Equal(expected, hits);
        }
    }
}
