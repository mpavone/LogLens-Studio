using System.Globalization;
using LogGen;
using LogLens.Gui.TextView;

namespace LogLens.Gui.Tests;

public sealed class GraphemeNavigatorTests
{
    private static string Sample(string name) => UnicodeCorpus.Samples.First(s => s.Name == name).Text;

    /// <summary>Grapheme boundaries per .NET (UAX #29 extended grapheme clusters), including 0 and the length.</summary>
    private static List<int> Boundaries(string text)
    {
        var list = new List<int> { 0 };
        for (int i = 0; i < text.Length;)
        {
            i += StringInfo.GetNextTextElementLength(text, i);
            list.Add(i);
        }
        return list;
    }

    private static List<int> WalkForward(string text)
    {
        var list = new List<int> { 0 };
        for (int i = 0, guard = 0; i < text.Length && guard < 10_000; guard++)
        {
            i = GraphemeNavigator.Next(text, i);
            list.Add(i);
        }
        return list;
    }

    private static List<int> WalkBackward(string text)
    {
        var list = new List<int> { text.Length };
        for (int i = text.Length, guard = 0; i > 0 && guard < 10_000; guard++)
        {
            i = GraphemeNavigator.Previous(text, i);
            list.Insert(0, i);
        }
        return list;
    }

    public static TheoryData<string> CorpusNames => [.. UnicodeCorpus.Samples.Select(s => s.Name)];

    [Theory]
    [MemberData(nameof(CorpusNames))]
    public void NextAndPrevious_VisitExactlyTheGraphemeBoundaries(string name)
    {
        string text = Sample(name);
        var expected = Boundaries(text);
        Assert.Equal(expected, WalkForward(text));
        Assert.Equal(expected, WalkBackward(text));
    }

    [Theory]
    [InlineData("👩‍💻")]
    [InlineData("🇮🇹")]
    [InlineData("e\u0301")]
    [InlineData("\u1112\u1161\u11AB")]   // Hangul jamo L V T
    [InlineData("한국어")]            // precomposed Hangul syllables
    [InlineData("\u0924\u094D\u0930\u0941")]            // Devanagari conjunct with virama
    public void Next_NeverSplitsCluster(string cluster)
    {
        string text = "a" + cluster + "b";
        Assert.Equal(1, GraphemeNavigator.Next(text, 0));
        Assert.Equal(1 + StringInfo.GetNextTextElementLength(text, 1), GraphemeNavigator.Next(text, 1));
        Assert.Equal(1, GraphemeNavigator.Previous(text, 1 + StringInfo.GetNextTextElementLength(text, 1)));
    }

    [Fact]
    public void WholeClusters_AreSingleSteps()
    {
        Assert.Equal("👩‍💻".Length, GraphemeNavigator.Next("👩‍💻", 0));
        Assert.Equal(4, GraphemeNavigator.Next("🇮🇹🇮🇹", 0));
        Assert.Equal(4, GraphemeNavigator.Previous("🇮🇹🇮🇹", 8));
        Assert.Equal(2, GraphemeNavigator.Next("e\u0301", 0));
        Assert.Equal(0, GraphemeNavigator.Previous("e\u0301", 2));
        Assert.Equal(3, GraphemeNavigator.Next("\u1112\u1161\u11AB", 0));
    }

    [Fact]
    public void RegionalIndicators_PairFromLineStart_EvenAfterAsciiRun()
    {
        string text = "flags: 🇮🇹🇫🇷🇩🇪";
        int start = text.IndexOf('\uD83C');
        Assert.Equal(start + 8, GraphemeNavigator.Previous(text, text.Length));
        Assert.Equal(start + 4, GraphemeNavigator.Previous(text, start + 8));
        Assert.Equal(start + 4, GraphemeNavigator.Next(text, start));
    }

    [Fact]
    public void MidClusterIndex_MovesToTheNeighbouringBoundaries()
    {
        string text = "x👩‍💻y";   // cluster [1, 6)
        Assert.Equal(6, GraphemeNavigator.Next(text, 3));
        Assert.Equal(1, GraphemeNavigator.Previous(text, 3));
    }

    [Fact]
    public void Ends_AreClamped()
    {
        Assert.Equal(3, GraphemeNavigator.Next("abc", 3));
        Assert.Equal(0, GraphemeNavigator.Previous("abc", 0));
        Assert.Equal(0, GraphemeNavigator.Next("", 0));
        Assert.Equal(0, GraphemeNavigator.Previous("", 0));
    }

    [Theory]
    [InlineData(0, 3)]
    [InlineData(3, 4)]
    [InlineData(4, 8)]
    [InlineData(5, 8)]
    [InlineData(8, 11)]
    [InlineData(11, 11)]
    public void WordRight_FooDotBarBaz(int from, int expected) =>
        Assert.Equal(expected, GraphemeNavigator.WordRight("foo.bar baz", from));

    [Theory]
    [InlineData(11, 8)]
    [InlineData(10, 8)]
    [InlineData(8, 4)]
    [InlineData(4, 3)]
    [InlineData(3, 0)]
    [InlineData(0, 0)]
    public void WordLeft_FooDotBarBaz(int from, int expected) =>
        Assert.Equal(expected, GraphemeNavigator.WordLeft("foo.bar baz", from));

    [Fact]
    public void Words_DoNotSplitClusters()
    {
        string text = "cafe\u0301 👩‍💻 ok";   // "café" with a combining acute
        Assert.Equal(6, GraphemeNavigator.WordRight(text, 0));
        Assert.Equal(0, GraphemeNavigator.WordLeft(text, 5));
        int ok = text.IndexOf("ok", StringComparison.Ordinal);
        Assert.Equal(6, GraphemeNavigator.WordLeft(text, ok - 1));
    }

    [Theory]
    [InlineData(1, 0, 3)]      // in "foo"
    [InlineData(3, 3, 4)]      // on "."
    [InlineData(7, 7, 8)]      // on the space
    [InlineData(11, 8, 11)]    // at the end: the last word
    public void WordAt_FooDotBarBaz(int index, int start, int end) =>
        Assert.Equal((start, end), GraphemeNavigator.WordAt("foo.bar baz", index));
}
