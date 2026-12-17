using System.Diagnostics;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LogLens.Core.Formatting;
using LogLens.Core.Formatting.Syntax;
using LogLens.Core.Viewing;
using LogLens.Gui.Settings;
using LogLens.Gui.Tests.TestSupport;
using LogLens.Gui.TextView;
using LogLens.Gui.ViewModels;
using LogLens.Gui.Views;

namespace LogLens.Gui.Tests;

/// <summary>Syntax colouring of the formatted view (Task 11): the formatted tab's colorizer, its spans as foreground runs
/// of the shaped rows, theme brushes, and no noticeable cost while scrolling.</summary>
public sealed class SyntaxColouringTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("loglens-syn-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string NewFile(string name, string content)
    {
        string path = Path.Combine(_dir, name);
        File.WriteAllText(path, content);
        return path;
    }

    private static async Task<(MainWindowViewModel Main, DocumentViewModel Source)> OpenAsync(string path)
    {
        var main = new MainWindowViewModel { Settings = new AppSettings() };
        var tab = await main.OpenFileAsync(path, ct: Ct);
        Assert.NotNull(tab);
        await tab.FormatReady;
        await tab.Document.WaitForIndexAsync(Ct);
        return (main, tab);
    }

    /// <summary>Toggles the formatted view on and waits until formatting ended and the copy document shows all of it.</summary>
    internal static async Task<DocumentViewModel> FormatAsync(MainWindowViewModel main)
    {
        await main.ToggleFormattedViewCommand.ExecuteAsync(null);
        var formatted = main.SelectedTab!;
        Assert.NotNull(formatted.Session);
        await formatted.Session.Completion;
        string path = formatted.Document.Path;
        await Poll.UntilAsync(() => formatted.Document.ByteLength == new FileInfo(path).Length && formatted.Document.IsIndexComplete,
            "the copy document");
        await formatted.Document.WaitForIndexAsync(Ct);
        Dispatcher.UIThread.RunJobs();   // the session's last change is posted to the UI thread
        return formatted;
    }

    internal static (Window Window, LogTextView View) Show(DocumentViewModel tab, double height = 600)
    {
        var window = new Window { Width = 800, Height = height, Content = new DocumentView { DataContext = tab } };
        window.Show();
        return (window, window.GetVisualDescendants().OfType<LogTextView>().Single());
    }

    private static async Task<ShapedLine> ShapedRowAsync(Window window, LogTextView view, long row, bool coloured = false)
    {
        ShapedLine? line = null;
        await RenderUntilAsync(window, () => view.ShapedLines.TryGet(view.Rows!.Version, row, out line) && (!coloured || line.Colors.Count > 0),
            $"row {row} shaped");
        return line!;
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

    private static List<ShapedTextRun> Runs(ShapedLine line) =>
        line.Layout.TextLines.SelectMany(l => l.TextRuns).OfType<ShapedTextRun>().ToList();

    /// <summary>The brush every char of the first <paramref name="text"/> in the row is drawn with (a fallback font can
    /// split the chars of one span over several runs).</summary>
    private static IBrush? BrushOf(ShapedLine line, string text)
    {
        int start = line.Text.IndexOf(text, StringComparison.Ordinal);
        Assert.True(start >= 0, $"'{text}' in '{line.Text}'");
        var brushes = Enumerable.Range(start, text.Length).Select(i => BrushAt(line, i)).Distinct().ToList();
        return Assert.Single(brushes);
    }

    /// <summary>The brush of the shaped run holding char <paramref name="index"/> of the row's text.</summary>
    private static IBrush? BrushAt(ShapedLine line, int index)
    {
        int position = 0;
        foreach (var run in line.Layout.TextLines.SelectMany(l => l.TextRuns))
        {
            if (index < position + run.Length) return Assert.IsType<ShapedTextRun>(run).Properties.ForegroundBrush;
            position += run.Length;
        }
        Assert.Fail($"no run at {index}");
        return null;
    }

    /// <summary>The theme resource <c>LogLens.Syntax.&lt;class&gt;</c> the view uses for <paramref name="tokenClass"/>.</summary>
    private static IBrush ThemeBrush(LogTextView view, TokenClass tokenClass)
    {
        Assert.True(view.TryFindResource("LogLens.Syntax." + tokenClass, view.ActualThemeVariant, out object? value));
        return Assert.IsAssignableFrom<IBrush>(value);
    }

    [Fact]
    public void Formatted_Json_KeysAndNumbersColoured() => HeadlessApp.RunAsync(async () =>
    {
        var (main, _) = await OpenAsync(NewFile("a.json", "{\"id\":5,\"name\":\"x\",\"ok\":true}\n"));
        var formatted = await FormatAsync(main);
        Assert.IsType<JsonColorizer>(formatted.Colorizer);
        var (window, view) = Show(formatted);

        var line = await ShapedRowAsync(window, view, 1);   //   "id": 5,

        Assert.Equal("  \"id\": 5,", line.Text);
        Assert.Same(formatted.Colorizer, view.Colorizer);
        Assert.Same(ThemeBrush(view, TokenClass.Key), BrushOf(line, "\"id\""));
        Assert.Same(ThemeBrush(view, TokenClass.Number), BrushOf(line, "5"));
        Assert.Same(ThemeBrush(view, TokenClass.Punctuation), BrushOf(line, ","));
        var row2 = await ShapedRowAsync(window, view, 2);
        Assert.Same(ThemeBrush(view, TokenClass.String), BrushOf(row2, "\"x\""));
        var row3 = await ShapedRowAsync(window, view, 3);
        Assert.Same(ThemeBrush(view, TokenClass.Literal), BrushOf(row3, "true"));
        Assert.NotSame(ThemeBrush(view, TokenClass.Key), ThemeBrush(view, TokenClass.Number));
        window.Close();
        await main.CloseAllAsync();
    });

    [Fact]
    public void Formatted_Xml_ElementAndAttributeNamesColoured() => HeadlessApp.RunAsync(async () =>
    {
        var (main, _) = await OpenAsync(NewFile("a.xml", "<?xml version=\"1.0\"?><root><item id=\"7\">text</item></root>\n"));
        var formatted = await FormatAsync(main);
        Assert.IsType<XmlColorizer>(formatted.Colorizer);
        var (window, view) = Show(formatted);
        long row = Enumerable.Range(0, (int)formatted.Document.LineCount)
            .First(i => formatted.Document.GetLine(i).Text.TrimStart().StartsWith("<item", StringComparison.Ordinal));

        var line = await ShapedRowAsync(window, view, row);

        Assert.Same(ThemeBrush(view, TokenClass.ElementName), BrushOf(line, "item"));
        Assert.Same(ThemeBrush(view, TokenClass.AttributeName), BrushOf(line, "id"));
        Assert.Same(ThemeBrush(view, TokenClass.AttributeValue), BrushOf(line, "\"7\""));
        window.Close();
        await main.CloseAllAsync();
    });

    [Fact]
    public void PlainView_NoColouring() => HeadlessApp.RunAsync(async () =>
    {
        var (main, source) = await OpenAsync(NewFile("p.json", "{\"id\":5}\n"));
        Assert.Null(source.Colorizer);
        var (window, view) = Show(source);

        var line = await ShapedRowAsync(window, view, 0);

        Assert.Null(view.Colorizer);
        Assert.Empty(line.Colors);
        Assert.All(Runs(line), r => Assert.Same(view.ShapedLines.Settings!.Foreground, r.Properties.ForegroundBrush));
        window.Close();
        await main.CloseAllAsync();
    });

    [Fact]
    public void ErrorLine_ErrorBrush() => HeadlessApp.RunAsync(async () =>
    {
        var (main, _) = await OpenAsync(NewFile("e.json", "{\"a\":[1,2,3],\"b\":}\n"));
        main.ViewAsCommand.Execute(DocumentFormat.Json);   // invalid JSON is not detected as JSON
        var formatted = await FormatAsync(main);
        long errorRow = Enumerable.Range(0, (int)formatted.Document.LineCount)
            .First(i => formatted.Document.GetLine(i).Text.StartsWith("⚠ ", StringComparison.Ordinal));
        var (window, view) = Show(formatted);

        var line = await ShapedRowAsync(window, view, errorRow);

        var error = ThemeBrush(view, TokenClass.Error);
        Assert.All(Runs(line), r => Assert.Same(error, r.Properties.ForegroundBrush));
        Assert.Equal(FontWeight.Bold, Runs(line)[0].Properties.Typeface.Weight);   // stands out
        window.Close();
        await main.CloseAllAsync();
    });

    [Fact]
    public void Spans_MapOntoTabsAndWideChars() => HeadlessApp.RunAsync(async () =>
    {
        var view = new LogTextView
        {
            Document = new ListDocument(["{", "\t\"日本\":\t5,", "}"]),
            Rows = new FakeRowSource(3),
            Colorizer = new JsonColorizer(),
        };
        var window = new Window { Width = 800, Height = 600, Content = view };
        window.Show();

        var line = await ShapedRowAsync(window, view, 1);

        Assert.Same(ThemeBrush(view, TokenClass.Key), BrushOf(line, "\"日本\""));
        Assert.Same(ThemeBrush(view, TokenClass.Number), BrushOf(line, "5"));
        Assert.Same(ThemeBrush(view, TokenClass.Punctuation), BrushOf(line, ":"));
        // The span's char index is the layout's: the number is drawn after both tab stops.
        double x = line.Layout.HitTestTextPosition(line.Text.IndexOf('5')).X;
        Assert.True(x >= 2 * view.TabWidth * view.CharWidth - 0.5, $"5 drawn at {x}");
        window.Close();
    });

    [Fact]
    public void FilteredRows_ColouredByTheirOwnLines() => HeadlessApp.RunAsync(async () =>
    {
        // Line 1 closes the comment line 0 opens; shown without line 1, line 2 must not be taken as comment.
        var view = new LogTextView
        {
            Document = new ListDocument(["/* open", "close */", "\"k\": 1"]),
            Rows = new MappedRows([0, 2]),
            Colorizer = new JsonColorizer(),
        };
        var window = new Window { Width = 800, Height = 600, Content = view };
        window.Show();

        var line = await ShapedRowAsync(window, view, 1);

        Assert.Same(ThemeBrush(view, TokenClass.Key), BrushOf(line, "\"k\""));
        Assert.Same(ThemeBrush(view, TokenClass.Number), BrushOf(line, "1"));
        window.Close();
    });

    [Fact]
    public void ColorizerChange_ReshapesTheRows() => HeadlessApp.RunAsync(async () =>
    {
        var view = new LogTextView { Document = new ListDocument(["{", "  \"id\": 5", "}"]), Rows = new FakeRowSource(3) };
        var window = new Window { Width = 800, Height = 600, Content = view };
        window.Show();
        var plain = await ShapedRowAsync(window, view, 1);
        Assert.Empty(plain.Colors);

        view.Colorizer = new JsonColorizer();
        var coloured = await ShapedRowAsync(window, view, 1, coloured: true);   // the line is fetched again, coloured

        Assert.NotSame(plain, coloured);
        Assert.Same(ThemeBrush(view, TokenClass.Number), BrushOf(coloured, "5"));
        int shapes = view.ShapedLines.ShapeCount;
        HeadlessApp.Capture(window);
        Assert.Equal(shapes, view.ShapedLines.ShapeCount);   // coloured once, kept with the shaped row
        window.Close();
    });

    [Fact]
    public void GoToLine_CaretRowColoured() => HeadlessApp.RunAsync(async () =>
    {
        // Go to line shapes the caret row from the caret code (to reveal it horizontally), outside the frame.
        var json = "[" + string.Join(",", Enumerable.Range(0, 3_000).Select(i => $"{{\"id\":{i}}}")) + "]\n";
        var (main, _) = await OpenAsync(NewFile("g.json", json));
        var formatted = await FormatAsync(main);
        var (window, view) = Show(formatted);
        await RenderUntilAsync(window, () => view.LastFrame.TextRows > 0, "the first page");

        Assert.True(await formatted.GoToLine(6_003));   // "id": 2000 (record k: lines 1 + 3k .. 3 + 3k, 0-based)
        long row = formatted.SelectionCaret.Row;
        var line = await ShapedRowAsync(window, view, row);

        Assert.Equal("    \"id\": 2000", line.Text);
        Assert.Same(ThemeBrush(view, TokenClass.Key), BrushOf(line, "\"id\""));
        Assert.Same(ThemeBrush(view, TokenClass.Number), BrushOf(line, "2000"));
        window.Close();
        await main.CloseAllAsync();
    });

    [Fact]
    public void CurrentMatch_TextDrawnWithoutSyntaxColours() => HeadlessApp.RunAsync(async () =>
    {
        var view = new LogTextView
        {
            Document = new ListDocument(["{", "  \"name\": \"needle\"", "}"]),
            Rows = new FakeRowSource(3),
            Colorizer = new JsonColorizer(),
        };
        var window = new Window { Width = 800, Height = 600, Content = view };
        window.Show();
        var line = await ShapedRowAsync(window, view, 1, coloured: true);
        Assert.Null(line.Plain);

        view.Highlighter = LogLens.Core.Search.TextMatcher.Create(new LogLens.Core.Search.SearchQuery("needle"));
        view.Select(new TextPosition(1, 11), new TextPosition(1, 17), reveal: false);   // the current match
        await RenderUntilAsync(window, () => line.HighlightMatcher == view.Highlighter && line.Plain is not null, "current match drawn");

        // Its text comes from the uncoloured layout (contrast on the strong match background); the row stays coloured.
        var plain = line.Plain!.TextLines.SelectMany(l => l.TextRuns).OfType<ShapedTextRun>().ToList();
        Assert.All(plain, r => Assert.Same(view.ShapedLines.Settings!.Foreground, r.Properties.ForegroundBrush));
        Assert.Same(ThemeBrush(view, TokenClass.String), BrushOf(line, "\"needle\""));
        window.Close();
    });

    /// <summary>Rows showing the given document lines (a filter).</summary>
    private sealed class MappedRows(long[] lines) : IRowSource
    {
        public long RowCount => lines.Length;
        public long Version => 0;
        public long DocumentLine(long row) => lines[row];
        public long RowOfLine(long documentLine) => Array.IndexOf(lines, documentLine);
        public event EventHandler? Changed { add { } remove { } }
    }

    /// <summary>Timing: one at a time, apart from the parallel tests.</summary>
    [Collection(SerialCollection.Name)]
    public sealed class Timing
    {
        /// <summary>A 50 MB JSON array, one object per source line, deleted when the run ends.</summary>
        private static readonly Lazy<string> Big = new(() =>
        {
            string path = Path.GetFullPath(Path.Combine(TestCacheDirectory.Path, "..", "loglens-syn-big-" + Environment.ProcessId + ".json"));
            var chunk = new StringBuilder();
            for (int i = 0; i < 1000; i++)
                chunk.Append("{\"id\":").Append(i).Append(",\"name\":\"item ").Append(i).Append("\",\"ok\":true,\"v\":null},\n");
            byte[] bytes = Encoding.UTF8.GetBytes(chunk.ToString());
            using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            {
                stream.Write("[\n"u8);
                while (stream.Length < 50L * 1024 * 1024) stream.Write(bytes);
                stream.Write("{}]\n"u8);
            }
            AppDomain.CurrentDomain.ProcessExit += (_, _) => File.Delete(path);
            return path;
        });

        [Fact]
        [Trait("Category", "Timing")]
        public void Colouring_DoesNotSlowScrolling() => HeadlessApp.RunAsync(async () =>
        {
            string path = await Task.Run(() => Big.Value, Ct);
            var (main, _) = await OpenAsync(path);
            var formatted = await FormatAsync(main);
            var (window, view) = Show(formatted, height: 800);
            await RenderUntilAsync(window, () => PageHasText(view), "the first page");
            long rows = view.Viewport.RowCount;
            Assert.True(rows > 1_000_000, $"{rows} rows");

            // Phase 3's jump target (16 ms) on the view figure: the line fetch, Render (colouring and shaping included)
            // and the Skia raster of the view's area, until the page is drawn with all its text.
            using var offscreen = new RenderTargetBitmap(new PixelSize((int)view.Bounds.Width, (int)view.Bounds.Height));
            await JumpsAsync(view, offscreen, new Random(7), rows, 10);   // warm-up, other rows
            var ms = await JumpsAsync(view, offscreen, new Random(13), rows, 100);

            Assert.True(view.ShapedLines.TryGet(view.Rows!.Version, view.Viewport.TopRow + 1, out var shaped));
            Assert.NotEmpty(shaped.Colors);   // the measured pages were coloured
            var sorted = ms.Order().ToList();
            double p95 = sorted[(int)Math.Ceiling(0.95 * sorted.Count) - 1];
            Assert.True(p95 <= TimeBudget.Ms(16),
                $"page jump p95 {p95:F1} ms (mean {ms.Average():F1}, max {sorted[^1]:F1}); budget {TimeBudget.Ms(16)} ms");
            window.Close();
            await main.CloseAllAsync();
        });

        private static async Task<List<double>> JumpsAsync(LogTextView view, RenderTargetBitmap offscreen, Random random,
            long rows, int count)
        {
            var ms = new List<double>(count);
            for (int i = 0; i < count; i++)
            {
                long start = Stopwatch.GetTimestamp();
                view.ScrollToRow(random.NextInt64(rows - view.Viewport.RenderedRows), ScrollAlign.Top);
                while (!RowsReady(view))
                {
                    Dispatcher.UIThread.RunJobs();
                    if (!RowsReady(view)) await Task.Yield();
                    Assert.True(Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(10), "rows fetched");
                }
                do
                {
                    offscreen.Render(view);
                    Dispatcher.UIThread.RunJobs();
                    Assert.True(Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(10), "page drawn");
                } while (!PageHasText(view));
                ms.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
            return ms;
        }

        /// <summary>Every row of the viewport was drawn with text in the last frame.</summary>
        private static bool PageHasText(LogTextView view)
        {
            var vp = view.Viewport;
            var frame = view.LastFrame;
            long expected = Math.Min(vp.RenderedRows, vp.RowCount - frame.FirstRow);
            return frame.FirstRow == vp.TopRow && expected > 0 && frame.TextRows == expected;
        }

        /// <summary>The visible rows are in the line cache (a miss schedules their fetch).</summary>
        private static bool RowsReady(LogTextView view)
        {
            var vp = view.Viewport;
            if (view.LineCache is not { } lines || vp.RowCount == 0) return false;
            long end = Math.Min(vp.TopRow + vp.RenderedRows, vp.RowCount);
            for (long r = vp.TopRow; r < end; r++)
                if (!lines.TryGet(r, out _)) return false;
            return true;
        }
    }
}
