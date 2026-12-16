using LogLens.Core.Viewing;
using Avalonia.Media;
using LogLens.Gui.Tests.TestSupport;
using LogLens.Gui.TextView;

namespace LogLens.Gui.Tests;

public sealed class ShapedLineCacheTests
{
    private static ShapingSettings Settings(double size = 13) =>
        new(new Typeface(LogTextView.DefaultFontFamily), size, 4, 18, 8, Brushes.Black, Brushes.Gray, Brushes.Gray);

    private static DisplayLine Line(long row, int chars, char c = 'x') => new(row, row, new string(c, chars), false, chars);

    [Fact]
    public void SameLine_IsReused_ChangedTextIsReshaped() => HeadlessApp.Run(() =>
    {
        using var cache = new ShapedLineCache { Settings = Settings() };
        cache.BeginFrame(0, 0, 0);
        var a = cache.GetOrCreate(0, Line(1, 5));
        Assert.Same(a, cache.GetOrCreate(0, Line(1, 5)));
        var b = cache.GetOrCreate(0, Line(1, 6));          // the growing last line
        Assert.NotSame(a, b);
        Assert.NotSame(b, cache.GetOrCreate(1, Line(1, 6))); // other row-source version
        Assert.Equal(2, cache.Count);
    });

    [Fact]
    public void NewSettings_ClearEverything() => HeadlessApp.Run(() =>
    {
        using var cache = new ShapedLineCache { Settings = Settings() };
        cache.BeginFrame(0, 0, 0);
        cache.GetOrCreate(0, Line(0, 5));
        cache.Settings = Settings(20);
        Assert.Equal(0, cache.Count);
        Assert.Equal(20, cache.GetOrCreate(0, Line(0, 5)).Layout.TextLines[0].TextRuns[0].Properties!.FontRenderingEmSize);
    });

    [Fact]
    public void CharBudget_EvictsOlderFrames_NeverTheCurrentOne() => HeadlessApp.Run(() =>
    {
        using var cache = new ShapedLineCache(capacity: 100, maxChars: 1000) { Settings = Settings() };
        cache.BeginFrame(0, 0, 0);
        for (int r = 0; r < 5; r++) cache.GetOrCreate(0, Line(r, 300));
        Assert.Equal(5, cache.Count);                   // one frame over budget: kept
        Assert.Equal(1500, cache.Chars);

        cache.BeginFrame(0, 0, 0);
        cache.GetOrCreate(0, Line(5, 300));
        Assert.Equal(3, cache.Count);                   // rows 0..2 evicted (LRU) until within budget
        Assert.False(cache.TryGet(0, 2, out _));
        Assert.True(cache.TryGet(0, 3, out _));
        Assert.Equal(900, cache.Chars);
    });

    [Fact]
    public void Capacity_EvictsLeastRecentlyUsedOfOlderFrames() => HeadlessApp.Run(() =>
    {
        using var cache = new ShapedLineCache(capacity: 3, maxChars: 1_000_000) { Settings = Settings() };
        cache.BeginFrame(0, 0, 0);
        for (int r = 0; r < 3; r++) cache.GetOrCreate(0, Line(r, 3));
        cache.BeginFrame(0, 0, 0);
        cache.GetOrCreate(0, Line(0, 3));               // row 0 used again: most recent
        cache.GetOrCreate(0, Line(3, 3));
        Assert.Equal(3, cache.Count);
        Assert.True(cache.TryGet(0, 0, out _));
        Assert.False(cache.TryGet(0, 1, out _));
    });

    [Fact]
    public void VisibleRows_AreNotEvicted_BeforeTheFrameTouchesThem() => HeadlessApp.Run(() =>
    {
        using var cache = new ShapedLineCache(capacity: 100, maxChars: 1000) { Settings = Settings() };
        cache.BeginFrame(0, 0, 5);
        for (int r = 0; r < 5; r++) cache.GetOrCreate(0, Line(r, 300));
        Assert.Equal(5, cache.ShapeCount);

        cache.BeginFrame(0, 1, 5);                      // scrolled by one row: rows 1..5 visible
        cache.GetOrCreate(0, Line(5, 300));             // the new row is drawn first (or before the rest)
        for (int r = 1; r < 5; r++) cache.GetOrCreate(0, Line(r, 300));
        Assert.Equal(6, cache.ShapeCount);              // rows 1..4 reused, not reshaped
        Assert.False(cache.TryGet(0, 0, out _));        // only the row that left the view was evicted
    });

    [Fact]
    public void TryGetCurrent_ReturnsOnlyValidEntries() => HeadlessApp.Run(() =>
    {
        using var cache = new ShapedLineCache { Settings = Settings() };
        cache.BeginFrame(0, 0, 2);
        Assert.False(cache.TryGetCurrent(0, Line(0, 5), out _));
        var a = cache.GetOrCreate(0, Line(0, 5));
        Assert.True(cache.TryGetCurrent(0, Line(0, 5), out var hit));
        Assert.Same(a, hit);
        Assert.False(cache.TryGetCurrent(0, Line(0, 6), out _));   // text changed
        Assert.Equal(1, cache.ShapeCount);
    });
}
