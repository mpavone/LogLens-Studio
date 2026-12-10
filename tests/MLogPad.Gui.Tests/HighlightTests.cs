using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using MLogPad.Core.Search;
using MLogPad.Gui.Tests.TestSupport;
using MLogPad.Gui.TextView;

namespace MLogPad.Gui.Tests;

/// <summary>Search highlights: the spans of a line and how the view draws them.</summary>
public sealed class HighlightTests
{
    private static TextMatcher Matcher(string pattern, SearchMode mode = SearchMode.Literal) =>
        TextMatcher.Create(new SearchQuery(pattern, mode));

    [Fact]
    public void Spans_AreAllMatchesOfTheLine() =>
        Assert.Equal([(0, 5), (8, 5)], HighlightSpans.For("error x error", Matcher("error")));

    [Fact]
    public void Spans_Regex() =>
        Assert.Equal([(2, 3), (8, 2)], HighlightSpans.For("a 123 b 45", Matcher(@"\d+", SearchMode.Regex)));

    [Fact]
    public void Spans_NoMatch_IsEmpty() => Assert.Empty(HighlightSpans.For("nothing", Matcher("error")));

    [Fact]
    public void Spans_AreCapped() =>
        Assert.Equal(HighlightSpans.MaxSpansPerLine, HighlightSpans.For(new string('e', 3 * HighlightSpans.MaxSpansPerLine), Matcher("e")).Count);

    [Fact]
    public void Spans_AfterARegexTimeout_TheMatcherIsNoLongerUsed()
    {
        var matcher = TextMatcher.Create(new SearchQuery(@"^(a+)+$", SearchMode.Regex) { RegexTimeout = TimeSpan.FromMilliseconds(20) });
        Assert.Equal([(0, 2)], HighlightSpans.For("aa", matcher));
        string pathological = new string('a', 64) + "b";

        Assert.Empty(HighlightSpans.For(pathological, matcher));   // times out
        // Disabled from now on: even a line it would match cheaply gets no spans (no frame stalls again).
        Assert.Empty(HighlightSpans.For("aa", matcher));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.Empty(HighlightSpans.For(pathological, matcher));
        Assert.True(sw.ElapsedMilliseconds < 15, $"took {sw.ElapsedMilliseconds} ms");
        // Another matcher of the same query is not affected.
        var fresh = TextMatcher.Create(new SearchQuery(@"^(a+)+$", SearchMode.Regex) { RegexTimeout = TimeSpan.FromMilliseconds(20) });
        Assert.Equal([(0, 2)], HighlightSpans.For("aa", fresh));
    }

    private static async Task RenderUntilAsync(Window window, Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (true)
        {
            HeadlessApp.Capture(window);
            if (condition()) return;
            if (DateTime.UtcNow > deadline) Assert.Fail("Timed out waiting for " + what);
            await Task.Delay(5);
        }
    }

    private static uint PixelAt(WriteableBitmap frame, int x, int y)
    {
        using var buffer = frame.Lock();
        return (uint)System.Runtime.InteropServices.Marshal.ReadInt32(buffer.Address, y * buffer.RowBytes + 4 * x);
    }

    [Fact]
    public void View_HighlightsMatchesOfVisibleRows_CachedWithTheShapedLine_CurrentMatchStronger() => HeadlessApp.RunAsync(async () =>
    {
        var view = new LogTextView { Document = new FakeTextDocument(100), Rows = new FakeRowSource(100) };
        var window = new Window { Width = 800, Height = 600, Content = view };
        window.Show();
        await RenderUntilAsync(window, () => view.LastFrame.TextRows > 10, "first page");
        long version = view.Rows!.Version;
        Assert.True(view.ShapedLines.TryGet(version, 7, out var row7));
        var before = HeadlessApp.Capture(window)!;

        view.Highlighter = Matcher("line 7");
        view.Select(new TextPosition(7, 0), new TextPosition(7, 6), reveal: false);
        await RenderUntilAsync(window, () => row7.HighlightMatcher == view.Highlighter, "highlights computed");
        int shapesBefore = view.ShapedLines.ShapeCount;

        Assert.True(view.ShapedLines.TryGet(version, 7, out var same));
        Assert.Same(row7, same);                       // not reshaped: highlights are added to the cached line
        Assert.Equal([(0, 6)], row7.Highlights.Select(h => (h.Start, h.Length)).Distinct());
        Assert.True(view.ShapedLines.TryGet(version, 8, out var row8));
        Assert.Empty(row8.Highlights);

        var after = HeadlessApp.Capture(window)!;
        Assert.Equal(shapesBefore, view.ShapedLines.ShapeCount);
        var r = row7.Highlights[0].Bounds;
        int x = (int)(view.GutterWidth + r.X + 1), y7 = (int)(7 * view.LineHeight + 1);
        Assert.NotEqual(PixelAt(before, x, y7), PixelAt(after, x, y7));

        // A non-current match is drawn with a different (weaker) brush than the current one.
        view.Select(new TextPosition(8, 0), new TextPosition(8, 0), reveal: false);
        var other = HeadlessApp.Capture(window)!;
        Assert.NotEqual(PixelAt(after, x, y7), PixelAt(other, x, y7));
        Assert.NotEqual(PixelAt(before, x, y7), PixelAt(other, x, y7));

        view.Highlighter = null;
        var cleared = HeadlessApp.Capture(window)!;
        Assert.Equal(PixelAt(before, x, y7), PixelAt(cleared, x, y7));
        window.Close();
    });
}
