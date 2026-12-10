using MLogPad.Core.Documents;
using MLogPad.Core.Search;
using MLogPad.Core.Tests.TestSupport;

namespace MLogPad.Core.Tests;

public class TextMatcherTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string[] SampleLines()
    {
        var rnd = new Random(11);
        string[] words = ["error", "Error", "ERROR", "warn", "my_error", "errors", "info", "x1", "foo-bar", "é"];
        return Enumerable.Range(0, 50)
            .Select(_ => string.Join(' ', Enumerable.Range(0, rnd.Next(1, 8)).Select(_ => words[rnd.Next(words.Length)])))
            .ToArray();
    }

    public static TheoryData<SearchQuery> Queries => new()
    {
        new SearchQuery("error"),
        new SearchQuery("error", MatchCase: false),
        new SearchQuery("error", WholeWord: true),
        new SearchQuery("error", MatchCase: false, WholeWord: true),
        new SearchQuery(@"err\w*", SearchMode.Regex),
        new SearchQuery(@"[a-z]+\d", SearchMode.Regex, MatchCase: false, WholeWord: true),
        new SearchQuery("x*", SearchMode.Regex),
    };

    [Theory]
    [MemberData(nameof(Queries))]
    public async Task Matches_EqualsSearchEngineResults(SearchQuery query)
    {
        var lines = SampleLines();
        using var f = TempFile.WithText(string.Join('\n', lines));
        using var doc = LogDocument.Open(f.Path, new LogDocumentOptions { MonitorChanges = false });
        await doc.WaitForIndexAsync(Ct);
        var expected = new List<SearchHit>();
        await foreach (var h in new SearchEngine().FindAllAsync(doc, query, ct: Ct)) expected.Add(h);

        var matcher = TextMatcher.Create(query);
        var actual = new List<SearchHit>();
        for (int i = 0; i < lines.Length; i++)
        {
            int before = actual.Count;
            int n = matcher.Matches(lines[i], actual, i);
            Assert.Equal(actual.Count - before, n);
            Assert.Equal(n > 0, matcher.IsMatch(lines[i]));
        }

        Assert.NotEmpty(expected);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void Create_InvalidRegex_Throws() =>
        Assert.Throws<InvalidSearchPatternException>(() => TextMatcher.Create(new SearchQuery("(", SearchMode.Regex)));

    [Fact]
    public void Create_EmptyPattern_Throws() =>
        Assert.Throws<InvalidSearchPatternException>(() => TextMatcher.Create(new SearchQuery("")));

    [Fact]
    public void IsMatch_ZeroLengthMatchesAreSkipped()
    {
        var m = TextMatcher.Create(new SearchQuery("^", SearchMode.Regex));
        Assert.False(m.IsMatch(""));
        Assert.False(m.IsMatch("abc"));
    }
}
