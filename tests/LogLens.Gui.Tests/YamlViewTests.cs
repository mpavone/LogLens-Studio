using LogLens.Core.Settings;
using System.Diagnostics;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using LogLens.Core.Formatting;
using LogLens.Core.Formatting.Syntax;
using LogLens.Gui.Settings;
using LogLens.Gui.Tests.TestSupport;
using LogLens.Gui.TextView;
using LogLens.Gui.ViewModels;

namespace LogLens.Gui.Tests;

/// <summary>The YAML view of a Studio tab: colours and background validation marks on the same tab's text, the status,
/// F8, changes of the file, the feature switch, View As, the gutter marks and scrolling during the check.</summary>
public sealed class YamlViewTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("loglens-yaml-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Errors on lines 3 and 9 (1-based); the second document starts at line 5.</summary>
    private const string TwoErrors =
        "a: 1\nb: 2\nc: [1, 2}\nd: 4\n---\nk: v\nl: w\nm: n\nx: [1, 2}\n";

    private const string Valid = "a: 1\nb:\n  - x\n  - y\nc: {d: e}\n";

    private string NewFile(string name, string content)
    {
        string path = Path.Combine(_dir, name);
        File.WriteAllText(path, content, new UTF8Encoding(false));
        return path;
    }

    private static async Task<(MainWindowViewModel Main, DocumentViewModel Tab)> OpenAsync(string path, AppSettings? settings = null)
    {
        var main = new MainWindowViewModel { Settings = settings ?? new AppSettings() };
        var tab = await main.OpenFileAsync(path, ct: Ct);
        Assert.NotNull(tab);
        await tab.FormatReady;
        await tab.Document.WaitForIndexAsync(Ct);
        return (main, tab);
    }

    private static async Task<DocumentViewModel> YamlOnAsync(MainWindowViewModel main, DocumentViewModel tab)
    {
        Assert.True(main.ToggleFormattedViewCommand.CanExecute(null));
        await main.ToggleFormattedViewCommand.ExecuteAsync(null);
        Assert.True(tab.IsYamlView);
        return tab;
    }

    /// <summary>Waits until the running check ended and its result reached the tab (the UI thread).</summary>
    private static async Task CheckedAsync(DocumentViewModel tab)
    {
        await tab.YamlCheckCompletion;
        await Poll.UntilAsync(() =>
            tab.Status.Formatting is not { } s || !s.StartsWith("Checking", StringComparison.Ordinal), "the YAML status");
    }

    [Fact]
    public void Toggle_ColoursAndTitle_AndBack() => HeadlessApp.RunAsync(async () =>
    {
        var (main, tab) = await OpenAsync(NewFile("x.yaml", Valid));
        tab.ShowLineAtTop(2);
        long top = tab.TopLine;

        await YamlOnAsync(main, tab);

        Assert.Same(tab, main.SelectedTab);
        Assert.IsType<YamlColorizer>(tab.Colorizer);
        Assert.EndsWith(" · formatted", tab.Title);
        Assert.Equal("x.yaml" + DocumentViewModel.FormattedTitleSuffix, tab.Title);
        Assert.Equal(top, tab.TopLine);
        Assert.Null(tab.Session);

        await main.ToggleFormattedViewCommand.ExecuteAsync(null);

        Assert.False(tab.IsYamlView);
        Assert.False(tab.IsFormatted);
        Assert.Null(tab.Colorizer);
        Assert.Equal("x.yaml", tab.Title);
        Assert.Null(tab.ErrorMarks);
        Assert.Null(tab.Status.Formatting);
        Assert.Equal(top, tab.TopLine);
        await main.CloseAllAsync();
    });

    [Fact]
    public void Valid_StatusClearsWhenDone() => HeadlessApp.RunAsync(async () =>
    {
        var (main, tab) = await OpenAsync(NewFile("x.yaml", Valid));
        await YamlOnAsync(main, tab);

        await CheckedAsync(tab);

        Assert.Null(tab.Status.Formatting);
        Assert.Empty(tab.ErrorMarks!);
        await main.CloseAllAsync();
    });

    [Fact]
    public void Errors_StatusMarksAndF8() => HeadlessApp.RunAsync(async () =>
    {
        var (main, tab) = await OpenAsync(NewFile("x.yaml", TwoErrors));
        await YamlOnAsync(main, tab);
        await CheckedAsync(tab);

        Assert.Equal("YAML errors (2)", tab.Status.Formatting);
        Assert.Equal([2L, 8L], tab.ErrorMarks!.Keys.Order());
        Assert.All(tab.ErrorMarks.Values, m => Assert.False(string.IsNullOrWhiteSpace(m)));
        Assert.True(main.NextFormatErrorCommand.CanExecute(null));

        await main.NextFormatErrorCommand.ExecuteAsync(null);
        Assert.Equal(2, tab.SelectionCaret.Row);
        Assert.StartsWith("YAML error at line 3, column ", tab.Status.Navigation);
        Assert.EndsWith(tab.ErrorMarks[2], tab.Status.Navigation);
        // The selection is the one char at the reported column (the message's column is 1-based).
        int column = int.Parse(System.Text.RegularExpressions.Regex.Match(tab.Status.Navigation!, @"column (\d+):").Groups[1].Value);
        Assert.Equal(new TextPosition(2, column - 1), tab.SelectionAnchor);
        Assert.Equal(new TextPosition(2, column), tab.SelectionCaret);

        await main.NextFormatErrorCommand.ExecuteAsync(null);
        Assert.Equal(8, tab.SelectionCaret.Row);
        Assert.StartsWith("YAML error at line 9, column ", tab.Status.Navigation);

        await main.NextFormatErrorCommand.ExecuteAsync(null);   // wraps
        Assert.Equal(2, tab.SelectionCaret.Row);
        await main.CloseAllAsync();
    });

    [Fact]
    public void NoErrors_F8_SaysNoFormatErrors() => HeadlessApp.RunAsync(async () =>
    {
        var (main, tab) = await OpenAsync(NewFile("x.yaml", Valid));
        await YamlOnAsync(main, tab);
        await CheckedAsync(tab);

        await main.NextFormatErrorCommand.ExecuteAsync(null);

        Assert.Equal(DocumentViewModel.NoFormatErrorsNotice, tab.Status.Navigation);
        await main.CloseAllAsync();
    });

    [Fact]
    public void F8_IsDisabledOutsideTheYamlView() => HeadlessApp.RunAsync(async () =>
    {
        var (main, tab) = await OpenAsync(NewFile("x.yaml", Valid));
        Assert.False(main.NextFormatErrorCommand.CanExecute(null));
        await YamlOnAsync(main, tab);
        Assert.True(main.NextFormatErrorCommand.CanExecute(null));
        await main.ToggleFormattedViewCommand.ExecuteAsync(null);
        Assert.False(main.NextFormatErrorCommand.CanExecute(null));
        await main.CloseAllAsync();
    });

    [Fact]
    public void Reload_RevalidatesAndClearsOldMarks() => HeadlessApp.RunAsync(async () =>
    {
        string path = NewFile("x.yaml", TwoErrors);
        var (main, tab) = await OpenAsync(path);
        await YamlOnAsync(main, tab);
        await CheckedAsync(tab);
        Assert.Equal(2, tab.ErrorMarks!.Count);
        int starts = tab.YamlValidationStarts;

        File.WriteAllText(path, "a: 1\n");   // shorter: the document reloads

        await Poll.UntilAsync(() => tab.YamlValidationStarts > starts, "the check restarted");
        await CheckedAsync(tab);
        Assert.Empty(tab.ErrorMarks!);
        Assert.Null(tab.Status.Formatting);
        Assert.True(tab.IsYamlView);
        await main.CloseAllAsync();
    });

    [Fact]
    public void Reload_NoLongerYaml_LeavesTheYamlView() => HeadlessApp.RunAsync(async () =>
    {
        string path = NewFile("conf", Valid);
        var (main, tab) = await OpenAsync(path);
        Assert.Equal(DocumentFormat.Yaml, tab.Format?.Format);
        await YamlOnAsync(main, tab);

        File.WriteAllText(path, "{\"a\": 1}\n");   // JSON now (a smaller file: reload)

        await Poll.UntilAsync(() => !tab.IsYamlView, "the YAML view left");
        Assert.Null(tab.Colorizer);
        Assert.Equal("conf", tab.Title);
        await main.CloseAllAsync();
    });

    [Fact]
    public void Append_RevalidatesDebounced() => HeadlessApp.RunAsync(async () =>
    {
        string path = NewFile("x.yaml", Valid);
        var (main, tab) = await OpenAsync(path);
        tab.Follow = true;
        await YamlOnAsync(main, tab);
        await CheckedAsync(tab);
        Assert.Empty(tab.ErrorMarks!);
        int starts = tab.YamlValidationStarts;
        long lines = tab.Document.LineCount;

        for (int i = 0; i < 10; i++)
        {
            File.AppendAllText(path, i == 9 ? "x: [1, 2}\n" : $"k{i}: v\n");
            await Task.Delay(20, Ct);
        }

        await Poll.UntilAsync(() => tab.ErrorMarks!.ContainsKey(lines + 9), "the appended error marked");
        Assert.InRange(tab.YamlValidationStarts - starts, 1, 2);
        await main.CloseAllAsync();
    });

    [Fact]
    public void Append_KeepsEarlierMarks_WhileRevalidating() => HeadlessApp.RunAsync(async () =>
    {
        string path = NewFile("x.yaml", "a: 1\nb: 2\nc: [1, 2}\nd: 4\n");
        var (main, tab) = await OpenAsync(path);
        tab.Follow = true;
        await YamlOnAsync(main, tab);
        await CheckedAsync(tab);
        Assert.Equal([2L], tab.ErrorMarks!.Keys);
        int starts = tab.YamlValidationStarts;

        File.AppendAllText(path, "---\ne: 5\nx: [1, 2}\n");
        await Poll.UntilAsync(() => tab.Document.LineCount >= 7, "the appended lines");
        Assert.True(tab.ErrorMarks!.ContainsKey(2), "the early mark stays right after the append");

        // Throughout the restart and until the new check ended, the early mark (and F8) stay.
        await Poll.UntilAsync(() =>
        {
            Assert.True(tab.ErrorMarks!.ContainsKey(2), "the early mark stays while revalidating");
            return tab.YamlValidationStarts > starts && tab.ErrorMarks.ContainsKey(6);
        }, "the appended error marked");
        Assert.True(tab.ErrorMarks!.ContainsKey(2));
        await main.NextFormatErrorCommand.ExecuteAsync(null);
        Assert.StartsWith("YAML error at line 3", tab.Status.Navigation);
        await main.CloseAllAsync();
    });

    [Fact]
    public void Append_SameErrorCount_MovesTheMark() => HeadlessApp.RunAsync(async () =>
    {
        // An unterminated quote at the end; the append closes it and adds an error further down: still one error.
        string path = NewFile("x.yaml", "a: \"abc\n");
        var (main, tab) = await OpenAsync(path);
        tab.Follow = true;
        await YamlOnAsync(main, tab);
        await CheckedAsync(tab);
        Assert.Equal([0L], tab.ErrorMarks!.Keys);

        File.AppendAllText(path, "  def\"\nb: [1, 2}\n");

        await Poll.UntilAsync(() => tab.ErrorMarks!.ContainsKey(2), "the mark moved to the appended error");
        Assert.Equal([2L], tab.ErrorMarks!.Keys);
        await CheckedAsync(tab);
        Assert.Equal("YAML errors (1)", tab.Status.Formatting);
        await main.NextFormatErrorCommand.ExecuteAsync(null);
        Assert.StartsWith("YAML error at line 3, column ", tab.Status.Navigation);
        Assert.Equal(2, tab.SelectionCaret.Row);
        await main.CloseAllAsync();
    });

    [Theory]
    [InlineData("a: 1\nb: [1, 2\n", 2)]
    [InlineData("a: 1\nb: [1, 2", 2)]
    [InlineData("a: 1\nb: [1, 2\nc: 3\n", 3)]
    public void ErrorAtEndOfStream_MarksTheLastLine(string text, int lines) => HeadlessApp.RunAsync(async () =>
    {
        // The parser reports the unclosed sequence at (or after the final LF past) the document's last line.
        var (main, tab) = await OpenAsync(NewFile("x.yaml", text));
        await YamlOnAsync(main, tab);
        await CheckedAsync(tab);
        Assert.Equal(lines, tab.Document.LineCount);

        Assert.Equal("YAML errors (1)", tab.Status.Formatting);
        Assert.Equal([lines - 1L], tab.ErrorMarks!.Keys);
        await main.NextFormatErrorCommand.ExecuteAsync(null);
        Assert.StartsWith($"YAML error at line {lines}, column ", tab.Status.Navigation);
        Assert.Equal(lines - 1, tab.SelectionCaret.Row);
        await main.CloseAllAsync();
    });

    [Fact]
    public void Follow_PartialLastLine_IsNotAnError() => HeadlessApp.RunAsync(async () =>
    {
        // A followed file whose last line is still being written: no false error before it is complete.
        string path = NewFile("x.yaml", "a: 1\nb: [1, 2");
        var (main, tab) = await OpenAsync(path);
        tab.Follow = true;
        await YamlOnAsync(main, tab);
        await CheckedAsync(tab);
        Assert.Empty(tab.ErrorMarks!);
        Assert.Null(tab.Status.Formatting);
        await main.CloseAllAsync();
    });

    [Theory]
    [InlineData(3L, 10, 3, 1)]     // inside the line: that char
    [InlineData(10L, 10, 10, 0)]   // at the end: the line end
    [InlineData(250L, 10, 10, 0)]  // past the end: the line end
    [InlineData(0L, 0, 0, 0)]      // an empty line
    public void YamlSelection_ClampsToTheLineEnd(long column, int length, int start, int count) =>
        Assert.Equal((start, count), DocumentViewModel.YamlSelection(column, length));

    [Fact]
    public void F8_ErrorPastTheLineEnd_SelectsTheLineEnd() => HeadlessApp.RunAsync(async () =>
    {
        // An unterminated quote: the parser reports the end of the stream, whatever it holds.
        var (main, tab) = await OpenAsync(NewFile("x.yaml", "a: 1\nk: \"unterminated\n"));
        await YamlOnAsync(main, tab);
        await CheckedAsync(tab);
        Assert.NotEmpty(tab.ErrorMarks!);

        await main.NextFormatErrorCommand.ExecuteAsync(null);

        long line = tab.ErrorMarks!.Keys.Min();
        Assert.True(tab.Document.TryGetLine(line, out var text));
        Assert.Equal(line, tab.Rows.DocumentLine(tab.SelectionCaret.Row));
        Assert.InRange(tab.SelectionCaret.CharIndex, 0, text.Text.Length);
        Assert.InRange(tab.SelectionAnchor.CharIndex, 0, text.Text.Length);
        await main.CloseAllAsync();
    });

    [Fact]
    public void FeatureOff_NoYamlView() => HeadlessApp.RunAsync(async () =>
    {
        string path = NewFile("x.yaml", Valid);
        var (off, offTab) = await OpenAsync(path, new AppSettings { FormattedView = new FormattedViewSettings { Enabled = false } });
        Assert.False(off.ToggleFormattedViewCommand.CanExecute(null));
        await offTab.ShowYamlViewAsync();
        Assert.False(offTab.IsYamlView);
        await off.CloseAllAsync();

        var (main, tab) = await OpenAsync(path);
        await YamlOnAsync(main, tab);
        await main.ToggleFormattedViewEnabledCommand.ExecuteAsync(null);   // off while the view is on

        Assert.False(tab.IsYamlView);
        Assert.Null(tab.Colorizer);
        Assert.Null(tab.ErrorMarks);
        Assert.Null(tab.Status.Formatting);
        Assert.False(main.ToggleFormattedViewCommand.CanExecute(null));
        await main.CloseAllAsync();
    });

    [Fact]
    public void ViewAs_Yaml_OnTxtFile_ThenToggle() => HeadlessApp.RunAsync(async () =>
    {
        var (main, tab) = await OpenAsync(NewFile("notes.txt", "hello world\nthis is text\n"));
        Assert.NotEqual(DocumentFormat.Yaml, tab.Format?.Format);

        main.ViewAsCommand.Execute(DocumentFormat.Yaml);
        await tab.FormatReady;
        await YamlOnAsync(main, tab);
        Assert.IsType<YamlColorizer>(tab.Colorizer);

        main.ViewAsCommand.Execute(DocumentFormat.Yaml);   // the same format: stays
        Assert.True(tab.IsYamlView);

        main.ViewAsCommand.Execute(DocumentFormat.Json);   // another format: leaves first
        Assert.False(tab.IsYamlView);
        Assert.Null(tab.Colorizer);
        await main.CloseAllAsync();
    });

    [Fact]
    public void ClosingTheTab_StopsTheCheck() => HeadlessApp.RunAsync(async () =>
    {
        var (main, tab) = await OpenAsync(NewFile("x.yaml", Valid));
        await YamlOnAsync(main, tab);
        var completion = tab.YamlCheckCompletion;

        await main.CloseAllAsync();

        await completion.WaitAsync(TimeSpan.FromMilliseconds(TimeBudget.Ms(2000)), Ct);
        Assert.False(tab.IsYamlView);
    });

    [Fact]
    public void ErrorMarks_DrawnInGutter() => HeadlessApp.RunAsync(async () =>
    {
        var view = new LogTextView
        {
            Document = new FakeTextDocument(100),
            Rows = new FakeRowSource(100),
            ErrorMarks = new Dictionary<long, string> { [3] = "boom" },
        };
        var window = new Window { Width = 800, Height = 600, Content = view };
        window.Show();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (view.LastFrame.TextRows < 10)
        {
            HeadlessApp.Capture(window);
            Assert.True(DateTime.UtcNow < deadline, "first page");
            await Task.Delay(5, Ct);
        }
        var frame = HeadlessApp.Capture(window)!;
        double lineHeight = view.LineHeight, gutter = view.GutterWidth;
        Assert.True(gutter > 0);

        bool Red(int row, int x0, int x1)
        {
            using var buffer = frame.Lock();
            for (int y = (int)(row * lineHeight); y < (int)((row + 1) * lineHeight); y++)
                for (int x = x0; x < x1; x++)
                    if ((uint)System.Runtime.InteropServices.Marshal.ReadInt32(buffer.Address, y * buffer.RowBytes + 4 * x) is 0xFF4D48E5 or 0xFFE5484D)   // Rgba8888 or Bgra8888
                        return true;
            return false;
        }

        Assert.True(Red(3, 0, (int)gutter), "gutter mark on row 3");
        Assert.True(Red(3, (int)gutter, (int)gutter + 3), "text bar on row 3");
        foreach (int row in new[] { 0, 2, 4, 7 })
            Assert.False(Red(row, 0, (int)gutter + 3), $"no mark on row {row}");
        Assert.Equal("boom", view.ErrorMarkAt(new Point(2, 3 * lineHeight + lineHeight / 2)));
        Assert.Null(view.ErrorMarkAt(new Point(2, 4 * lineHeight + 2)));
        Assert.Null(view.ErrorMarkAt(new Point(gutter + 20, 3 * lineHeight + 2)));
        window.Close();
    });

    /// <summary>Timing: one at a time, apart from the parallel tests.</summary>
    [Collection(SerialCollection.Name)]
    public sealed class Timing : IDisposable
    {
        private readonly string _dir = Directory.CreateTempSubdirectory("loglens-yaml-big-").FullName;

        public void Dispose()
        {
            if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
        }

        /// <summary>A 300 MB sequence of mappings (valid YAML, written by the test).</summary>
        private string Generate()
        {
            string path = Path.Combine(_dir, "big.yaml");
            var chunk = new StringBuilder();
            for (int i = 0; i < 1000; i++)
                chunk.Append("- id: ").Append(i).Append("\n  name: \"item ").Append(i).Append("\"\n  tags: [a, b, c]\n  ok: true\n");
            byte[] bytes = Encoding.UTF8.GetBytes(chunk.ToString());
            using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
            while (stream.Length < 300L * 1024 * 1024) stream.Write(bytes);
            return path;
        }

        [Fact]
        [Trait("Category", "Timing")]
        public void Validation_DoesNotBlockScrolling() => HeadlessApp.RunAsync(async () =>
        {
            string path = await Task.Run(Generate, Ct);
            var (main, tab) = await OpenAsync(path);
            await YamlOnAsync(main, tab);
            var (window, view) = SyntaxColouringTests.Show(tab, height: 800);
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
            while (!PageHasText(view))
            {
                HeadlessApp.Capture(window);
                Assert.True(DateTime.UtcNow < deadline, "the first page");
                await Task.Delay(5, Ct);
            }
            Assert.False(tab.YamlCheckCompletion.IsCompleted, "the check is still running when scrolling starts");
            view.Focus();

            using var offscreen = new RenderTargetBitmap(new PixelSize((int)view.Bounds.Width, (int)view.Bounds.Height));
            var ms = new List<double>();
            for (int i = 0; i < 50; i++)
            {
                long start = Stopwatch.GetTimestamp();
                window.KeyPress(Key.PageDown, RawInputModifiers.None, PhysicalKey.PageDown, null);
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

            Assert.True(view.Viewport.TopRow > 0);
            Assert.False(tab.YamlCheckCompletion.IsCompleted, "the check was running during the measurement");
            var sorted = ms.Order().ToList();
            double p95 = sorted[(int)Math.Ceiling(0.95 * sorted.Count) - 1];
            Assert.True(p95 <= TimeBudget.Ms(50),
                $"PageDown p95 {p95:F1} ms (mean {ms.Average():F1}, max {sorted[^1]:F1}); budget {TimeBudget.Ms(50)} ms");
            window.Close();
            await main.CloseAllAsync();
        });

        [Fact]
        public void GrowingFile_CheckCompletesWhileAppendsGoOn() => HeadlessApp.RunAsync(async () =>
        {
            // A check that lasts longer than a second (100 MB) while a line is appended every 200 ms: the running check
            // is not restarted by the appends, so it ends and its result is shown.
            string path = Path.Combine(_dir, "growing.yaml");
            await Task.Run(() =>
            {
                byte[] bytes = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 1000).Select(i =>
                    $"- id: {i}\n  name: \"item {i}\"\n  tags: [a, b, c]\n  ok: true\n")));
                using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
                while (stream.Length < 100L * 1024 * 1024) stream.Write(bytes);
            }, Ct);
            var (main, tab) = await OpenAsync(path);
            tab.Follow = true;
            bool settled = false;
            tab.Status.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(StatusBarViewModel.Formatting) &&
                    (tab.Status.Formatting is not { } s || !s.StartsWith("Checking", StringComparison.Ordinal)))
                    settled = true;
            };
            await YamlOnAsync(main, tab);
            Assert.StartsWith("Checking YAML", tab.Status.Formatting);

            using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            var appends = Task.Run(async () =>
            {
                for (int i = 0; !stop.IsCancellationRequested; i++)
                {
                    File.AppendAllText(path, $"- id: appended {i}\n  ok: true\n");
                    try { await Task.Delay(200, stop.Token); } catch (OperationCanceledException) { }
                }
            }, Ct);
            try
            {
                var deadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(TimeBudget.Ms(20000));
                while (!(settled && tab.YamlChecksCompleted > 0))
                {
                    Assert.True(DateTime.UtcNow < deadline,
                        $"no check completed while appending (status {tab.Status.Formatting}, starts {tab.YamlValidationStarts})");
                    await Task.Delay(20, Ct);
                }
                Assert.True(tab.Document.ByteLength > 100L * 1024 * 1024, "the file grew");
            }
            finally
            {
                await stop.CancelAsync();
                await appends;
            }
            Assert.Empty(tab.ErrorMarks!);
            await main.CloseAllAsync();
        });

        private static async Task<(MainWindowViewModel Main, DocumentViewModel Tab)> OpenAsync(string path)
        {
            var main = new MainWindowViewModel { Settings = new AppSettings() };
            var tab = await main.OpenFileAsync(path, ct: Ct);
            Assert.NotNull(tab);
            await tab.FormatReady;
            return (main, tab);
        }

        private static async Task YamlOnAsync(MainWindowViewModel main, DocumentViewModel tab)
        {
            await main.ToggleFormattedViewCommand.ExecuteAsync(null);
            Assert.True(tab.IsYamlView);
        }

        private static bool PageHasText(LogTextView view)
        {
            var vp = view.Viewport;
            var frame = view.LastFrame;
            long expected = Math.Min(vp.RenderedRows, vp.RowCount - frame.FirstRow);
            return frame.FirstRow == vp.TopRow && expected > 0 && frame.TextRows == expected;
        }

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
