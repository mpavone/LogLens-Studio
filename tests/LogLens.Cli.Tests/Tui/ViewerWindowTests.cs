using System.Diagnostics;
using System.Text;
using LogLens.Cli.Tests.TestSupport;
using LogLens.Cli.Tui;
using LogLens.Core.Documents;
using LogLens.Core.Viewing;
using Terminal.Gui.Drawing;
using Terminal.Gui.Input;
using Terminal.Gui.Testing;

namespace LogLens.Cli.Tests.Tui;

public class ViewerWindowTests
{
    private static string Numbered(int count) =>
        string.Concat(Enumerable.Range(1, count).Select(i => $"line {i}\n"));

    /// <summary>A file shown in a <see cref="ViewerWindow"/> on a headless screen; disposes everything in order.</summary>
    private sealed class Viewer : IDisposable
    {
        public TempLog File { get; }
        public LogDocument Doc { get; }
        public ViewerModel Model { get; }
        public ViewerWindow Window { get; }
        public TuiHarness Ui { get; }

        public Viewer(TempLog file, int width, int height, LogDocumentOptions? options = null)
        {
            File = file;
            Ui = new TuiHarness(width, height);
            Doc = LogDocument.Open(file.Path, options ?? new LogDocumentOptions { MonitorChanges = false });
            Ui.WaitUntil(() => Doc.IsIndexComplete, "the index");
            Model = new ViewerModel(Doc, Math.Max(0, height - 1), width);
            Window = new ViewerWindow(Model, Ui.App);
            Ui.Begin(Window);
        }

        public Viewer(string text, int width = 80, int height = 5, LogDocumentOptions? options = null)
            : this(new TempLog(text), width, height, options) { }

        public void WaitForRow(int row, string startsWith) =>
            Ui.WaitUntil(() => Ui.Row(row).StartsWith(startsWith, StringComparison.Ordinal), $"row {row} = {startsWith}");

        public void Dispose()
        {
            Ui.Dispose();   // disposes the window first: it unsubscribes from the model
            Model.Dispose();
            Doc.Dispose();
            File.Dispose();
        }
    }

    /// <summary>The fastest of three full draws: the draw's own cost, not a GC pause of a parallel test.</summary>
    private static long FastestDrawMs(TuiHarness ui)
    {
        long best = long.MaxValue;
        for (int i = 0; i < 3; i++)
        {
            var clock = Stopwatch.StartNew();
            ui.App.LayoutAndDraw(true);
            best = Math.Min(best, clock.ElapsedMilliseconds);
        }
        return best;
    }

    [Fact]
    public void Draw_ShowsRowsAndStatus()
    {
        using var v = new Viewer(Numbered(20));

        v.WaitForRow(3, "line 4 ");
        Assert.StartsWith("line 1 ", v.Ui.Row(0));
        Assert.StartsWith("line 2 ", v.Ui.Row(1));
        Assert.StartsWith("line 3 ", v.Ui.Row(2));
        Assert.Contains(Path.GetFileName(v.File.Path), v.Ui.Row(4));
        Assert.Contains("line 1 / 20", v.Ui.Row(4));
    }

    [Fact]
    public void Keys_ScrollAndJump()
    {
        using var v = new Viewer(Numbered(20));
        v.WaitForRow(0, "line 1 ");

        v.Ui.Key(Key.J);
        v.WaitForRow(0, "line 2 ");
        Assert.Equal(1, v.Model.TopLine);

        v.Ui.Key(new Key('G'));
        v.WaitForRow(3, "line 20 ");
        Assert.Equal(16, v.Model.TopLine);

        v.Ui.Key(Key.G);
        v.WaitForRow(0, "line 1 ");
        Assert.Equal(0, v.Model.TopLine);

        v.Ui.Type(":3");
        v.Ui.Key(Key.Enter);
        v.WaitForRow(0, "line 3 ");
        Assert.Equal(2, v.Model.TopLine);

        v.Ui.Type("7g");
        v.WaitForRow(0, "line 7 ");
        Assert.Equal(6, v.Model.TopLine);
    }

    [Fact]
    public void Key_Hash_TogglesLineNumbers()
    {
        using var v = new Viewer(Numbered(20));
        v.WaitForRow(0, "line 1 ");

        v.Ui.Key(new Key('#'));
        v.Ui.WaitUntil(() => v.Ui.Row(1).TrimStart().StartsWith("2 line 2", StringComparison.Ordinal), "gutter");
        Assert.True(v.Model.ShowLineNumbers);

        v.Ui.Key(new Key('#'));
        v.WaitForRow(1, "line 2 ");
        Assert.False(v.Model.ShowLineNumbers);
    }

    [Fact]
    public void Tabs_ExpandToEightColumns()
    {
        using var v = new Viewer("a\tb\nabcdefgh\tc\n");

        v.WaitForRow(0, "a       b");
        Assert.StartsWith("abcdefgh        c", v.Ui.Row(1));
    }

    [Fact]
    public void ControlChars_ShownAsSymbols()
    {
        using var v = new Viewer("a\u0001b\u001bc\u007fd\n");

        v.WaitForRow(0, "a␁b␛c␡d");
    }

    [Fact]
    public void WideChars_TakeTwoCells()
    {
        using var v = new Viewer("日本x\ne\u0301y\n");

        v.Ui.WaitUntil(() => v.Ui.Cell(0, 0) == "日", "the wide row");
        Assert.Equal("本", v.Ui.Cell(0, 2));
        Assert.Equal("x", v.Ui.Cell(0, 4));   // 日本 occupies 4 columns
        // The combining mark stays in its base character's cell (the terminal buffer may compose it).
        Assert.Equal("e\u0301".Normalize(), v.Ui.Cell(1, 0).Normalize());
        Assert.Equal("y", v.Ui.Cell(1, 1));
    }

    [Fact]
    public void Search_Slash_HighlightsTheMatchInReverse()
    {
        using var v = new Viewer("alpha\nbeta gamma\ngamma\n");
        v.WaitForRow(1, "beta gamma");

        v.Ui.Key(new Key('/'));
        v.Ui.Type("gamma");
        Assert.StartsWith("/gamma", v.Ui.Row(4));
        v.Ui.Key(Key.Enter);

        v.Ui.WaitUntil(() => v.Model.CurrentMatch is not null, "the match");
        Assert.Equal((1L, 5, 5), v.Model.CurrentMatch);
        v.Ui.WaitUntil(() => v.Ui.At(1, 5).Style.HasFlag(TextStyle.Reverse), "reverse video");
        Assert.True(v.Ui.At(1, 9).Style.HasFlag(TextStyle.Reverse));
        Assert.False(v.Ui.At(1, 4).Style.HasFlag(TextStyle.Reverse));
        Assert.False(v.Ui.At(1, 10).Style.HasFlag(TextStyle.Reverse));
        Assert.True(v.Ui.At(2, 0).Style.HasFlag(TextStyle.Underline));   // another match on screen
        Assert.False(v.Ui.At(2, 0).Style.HasFlag(TextStyle.Reverse));
        Assert.False(v.Ui.At(0, 0).Style.HasFlag(TextStyle.Underline));
    }

    [Fact]
    public void Search_MatchBeyondTheRightEdge_ScrollsItIntoView()
    {
        using var v = new Viewer(new string('x', 200) + "needle\n", width: 40);
        v.WaitForRow(0, "xxxx");

        v.Ui.Key(new Key('/'));
        v.Ui.Type("needle");
        v.Ui.Key(Key.Enter);

        v.Ui.WaitUntil(() => v.Ui.Row(0).Contains("needle", StringComparison.Ordinal), "the match on screen");
        Assert.True(v.Model.LeftColumn > 0);
    }

    [Fact]
    public void Prompt_CtrlR_TogglesRegexFlag()
    {
        using var v = new Viewer(Numbered(5));
        v.WaitForRow(0, "line 1 ");

        v.Ui.Key(new Key('/'));
        Assert.DoesNotContain("[regex]", v.Ui.Row(4));

        v.Ui.Key(Key.R.WithCtrl);
        Assert.Contains("[regex]", v.Ui.Row(4));
        v.Ui.Key(Key.E.WithCtrl);
        v.Ui.Key(Key.W.WithCtrl);
        Assert.Contains("[regex] [case] [word]", v.Ui.Row(4));

        v.Ui.Key(Key.R.WithCtrl);
        Assert.DoesNotContain("[regex]", v.Ui.Row(4));

        v.Ui.Key(Key.Esc);   // closes the prompt, does not quit
        Assert.Contains(Path.GetFileName(v.File.Path), v.Ui.Row(4));
        Assert.False(v.Window.StopRequested);
    }

    [Fact]
    public void Prompt_RegexSearch_FindsByPattern()
    {
        using var v = new Viewer("alpha\nid=42\n");
        v.WaitForRow(1, "id=42");

        v.Ui.Key(new Key('/'));
        v.Ui.Key(Key.R.WithCtrl);
        v.Ui.Type("[0-9]+");
        v.Ui.Key(Key.Enter);

        v.Ui.WaitUntil(() => v.Model.CurrentMatch is not null, "the match");
        Assert.Equal((1L, 3, 2), v.Model.CurrentMatch);
    }

    [Fact]
    public void Filter_Ampersand_ShowsMatchingLines_AndEmptyLeavesIt()
    {
        using var v = new Viewer("one\ntwo\nthree\ntwenty\n", width: 160);
        v.WaitForRow(0, "one");

        v.Ui.Key(new Key('&'));
        v.Ui.Type("tw");
        v.Ui.Key(Key.Enter);
        v.WaitForRow(1, "twenty");
        Assert.StartsWith("two", v.Ui.Row(0));
        Assert.Contains("filter: tw", v.Ui.Row(4));

        v.Ui.Key(new Key('&'));
        v.Ui.Key(Key.Enter);
        v.WaitForRow(1, "two");
        Assert.False(v.Model.IsFiltered);
    }

    [Fact]
    public void F_ThenAnyKey_StopsFollowing()
    {
        using var v = new Viewer(Numbered(20));
        v.WaitForRow(0, "line 1 ");

        v.Ui.Key(new Key('F'));
        Assert.True(v.Model.Follow);
        v.Ui.WaitUntil(() => v.Ui.Row(4).Contains("FOLLOW", StringComparison.Ordinal), "FOLLOW in the status");

        v.Ui.Key(Key.X);
        Assert.False(v.Model.Follow);
        v.Ui.WaitUntil(() => !v.Ui.Row(4).Contains("FOLLOW", StringComparison.Ordinal), "FOLLOW gone");
        Assert.False(v.Window.StopRequested);

        v.Ui.Key(new Key('F'));
        v.Ui.Key(Key.C.WithCtrl);   // Ctrl+C also stops following, and does not quit
        Assert.False(v.Model.Follow);
        Assert.False(v.Window.StopRequested);
    }

    [Fact]
    public void Quit_QAndEsc_StopTheWindow()
    {
        using (var v = new Viewer(Numbered(5)))
        {
            v.Ui.Key(Key.Q);
            Assert.True(v.Window.StopRequested);
        }
        using (var v = new Viewer(Numbered(5)))
        {
            v.Ui.Key(Key.Esc);
            Assert.True(v.Window.StopRequested);
        }
    }

    [Fact]
    public void CtrlC_OutsidePromptsAndSearches_DoesNothing()
    {
        using var v = new Viewer(Numbered(20));
        v.WaitForRow(0, "line 1 ");
        v.Ui.Key(Key.J);

        v.Ui.Key(Key.C.WithCtrl);

        Assert.False(v.Window.StopRequested);
        Assert.Equal(1, v.Model.TopLine);
    }

    [Fact]
    public void Prompt_UpperCaseText_IsKept_AndSmartCaseMatchesExactly()
    {
        using var v = new Viewer("an error here\nan ERROR here\n");
        v.WaitForRow(1, "an ERROR");

        v.Ui.Key(new Key('/'));
        v.Ui.Type("ERROR");
        Assert.StartsWith("/ERROR", v.Ui.Row(4));
        v.Ui.Key(Key.Enter);

        v.Ui.WaitUntil(() => v.Model.CurrentMatch is not null, "the match");
        Assert.Equal((1L, 3, 5), v.Model.CurrentMatch);   // upper case in the text: exact case, "error" skipped
    }

    [Fact]
    public void LongLine_WithAOneCharSearch_StillDrawsFast()
    {
        // RF 3 with an active search: every char of the 5 MB line matches; underlining must stay bounded.
        using var v = new Viewer(new string('a', 5 * 1024 * 1024 - 1) + "z", width: 80, height: 5);
        v.WaitForRow(0, new string('a', 80));
        // The model's task (not the prompt): once it has completed, its last redraw (which brings the match into
        // view) is queued, and WaitUntil runs it before the horizontal scroll below; nothing moves the view after that.
        var search = v.Model.SearchAsync("a", backward: false, new SearchOptions(), CancellationToken.None);
        v.Ui.WaitUntil(() => search.IsCompleted && v.Ui.At(0, 1).Style.HasFlag(TextStyle.Underline),
            "the underlined matches");
        v.Ui.Pump();   // runs a redraw the search's last Changed may still have queued
        int left = VisibleLineCache.MaxDisplayBytes - 100;   // near the end of the shown text
        v.Model.ScrollColumns(left - v.Model.LeftColumn);
        v.Ui.Pump();
        Assert.Equal(left, v.Model.LeftColumn);   // premise: the timed draws are of the scrolled view, not column 0

        long ms = FastestDrawMs(v.Ui);

        Assert.True(ms < TimeBudget.Ms(200), $"draw took {ms} ms (bound {TimeBudget.Ms(200)} ms)");
        Assert.True(v.Ui.At(0, 0).Style.HasFlag(TextStyle.Underline));
        Assert.True(v.Ui.At(0, 79).Style.HasFlag(TextStyle.Underline));
    }

    [Fact]
    public void LongLine_IsCutNotWrapped()
    {
        // RF 3: a 5 MB line without a newline: drawing reads only the display cap of it and is fast.
        using var v = new Viewer(new string('a', 5 * 1024 * 1024 - 1) + "z", width: 80, height: 5);
        v.WaitForRow(0, new string('a', 80));

        long ms = FastestDrawMs(v.Ui);

        Assert.True(ms < TimeBudget.Ms(200), $"draw took {ms} ms (bound {TimeBudget.Ms(200)} ms)");
        Assert.Equal(new string('a', 80), v.Ui.Row(0));
        Assert.Equal("", v.Ui.Row(1).Trim());   // cut at the right edge, not wrapped onto the next row

        v.Ui.Key(Key.CursorRight);   // half a screen
        Assert.Equal(40, v.Model.LeftColumn);
        Assert.Equal(new string('a', 80), v.Ui.Row(0));
    }

    [Fact]
    public void StatusLine_At80x24_ShowsFollowAndTheNotice()
    {
        using var v = new Viewer(Numbered(100), width: 80, height: 24);
        v.WaitForRow(0, "line 1 ");

        v.Ui.Key(new Key('F'));
        v.Model.Notice = ViewerModel.WrappedBottomNotice;
        v.Ui.Pump();

        string status = v.Ui.Row(23);
        Assert.Contains("FOLLOW", status);
        Assert.Contains(ViewerModel.WrappedBottomNotice, status);
    }

    [Fact]
    public void Redraw_StatusOnlyChange_LeavesTheRows_AndNewRowsRedrawThem()
    {
        using var v = new Viewer(Numbered(100), width: 80, height: 10);
        v.WaitForRow(0, "line 1 ");
        v.Ui.PumpChanged();
        int rowDraws = v.Window.LogView.DrawCount, statusDraws = v.Window.Status.DrawCount;

        v.Model.Notice = "hello";   // the status alone changes
        v.Ui.PumpChanged();

        Assert.Contains("hello", v.Ui.Row(9));
        Assert.Equal(rowDraws, v.Window.LogView.DrawCount);
        Assert.Equal(statusDraws + 1, v.Window.Status.DrawCount);

        v.Model.ScrollLines(1);     // the rows change
        v.Ui.WaitUntilChanged(() => v.Ui.Row(0).StartsWith("line 2 ", StringComparison.Ordinal), "row 0 = line 2");

        Assert.True(v.Window.LogView.DrawCount > rowDraws);
    }

    [Fact]
    public void Redraw_ProgressNumbersOnly_DoNotRedrawTheRows_AndTheStatusAtMost4PerSecond()
    {
        // I3: while a big file is indexed (or grows below the screen), changes alter only numbers of the status line
        // (indexing %, line count); over SSH a full-screen redraw for each wastes bandwidth. The rows are redrawn only
        // when they change, the status at a limited rate. Lines appended below a full screen give such changes at a
        // pace the test controls (the index of a test file is too quick to watch).
        using var v = new Viewer(Numbered(100), width: 80, height: 10,
            new LogDocumentOptions { PollInterval = TimeSpan.FromMilliseconds(10) });
        v.WaitForRow(8, "line 9 ");
        v.Ui.PumpChanged();
        int changes = 0;
        v.Model.Changed += (_, _) => Interlocked.Increment(ref changes);
        int rowDraws = v.Window.LogView.DrawCount, statusDraws = v.Window.Status.DrawCount;

        var clock = Stopwatch.StartNew();
        for (int n = 101; clock.Elapsed < TimeSpan.FromSeconds(1.5); n++)
        {
            v.File.Append($"line {n}\n");
            v.Ui.PumpChanged();
            Thread.Sleep(20);
        }
        double seconds = clock.Elapsed.TotalSeconds;
        int progress = Volatile.Read(ref changes);
        int newRowDraws = v.Window.LogView.DrawCount - rowDraws, newStatusDraws = v.Window.Status.DrawCount - statusDraws;
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{seconds:F2} s: {progress} changes, {newRowDraws} row draws, {newStatusDraws} status draws");

        Assert.True(progress >= 10, $"premise: only {progress} changes");
        Assert.Equal(0, newRowDraws);
        Assert.InRange(newStatusDraws, 1, 2 + (int)Math.Ceiling(seconds / ViewerWindow.StatusProgressInterval.TotalSeconds));
        // The last count still arrives (deferred redraw), without a further change.
        long lines = v.Doc.LineCount;
        v.Ui.WaitUntilChanged(() => v.Ui.Row(9).Contains($"/ {lines:N0}", StringComparison.Ordinal), $"the count {lines}");
    }

    [Fact]
    public void Redraw_ClosingHelpListOrPrompt_ShowsTheRowsAgain()
    {
        // The rows are no longer redrawn on every model change: closing a full-screen overlay must bring them back
        // through the normal (not forced) redraw of the loop.
        using var v = new Viewer(Numbered(20), width: 80, height: 10);
        v.WaitForRow(0, "line 1 ");
        void Press(Key key)
        {
            v.Ui.App.InjectKey(key);
            v.Ui.PumpChanged();
        }

        Press(new Key('h'));
        Assert.Contains("Keys", v.Ui.Screen());
        Press(new Key('x'));
        v.Ui.WaitUntilChanged(() => v.Ui.Row(0).StartsWith("line 1 ", StringComparison.Ordinal), "rows after the help");

        Press(new Key('/'));
        foreach (char c in "line 3") Press(new Key(c));
        Press(Key.Enter);
        v.Ui.WaitUntilChanged(() => v.Model.CurrentMatch?.Line == 2, "the match");
        Press(new Key('L'));
        v.Ui.WaitUntilChanged(() => !v.Ui.Row(1).StartsWith("line 2 ", StringComparison.Ordinal), "the list");
        Press(new Key('q'));
        v.Ui.WaitUntilChanged(() => v.Ui.Row(1).StartsWith("line 2 ", StringComparison.Ordinal), "rows after the list");
        Assert.Contains("line 1 /", v.Ui.Row(9));
    }

    [Fact]
    public void Resize_Tiny_DrawsStatusOnly()
    {
        // RF 5: one row, ten columns: no exception, the status line is still drawn.
        using var v = new Viewer(Numbered(20));
        v.WaitForRow(0, "line 1 ");

        v.Ui.Resize(10, 1);

        Assert.Equal(1, v.Ui.Height);
        Assert.Equal(v.Model.StatusTextFor(10), v.Ui.Row(0).TrimEnd());
        Assert.Equal("line 1 / …", v.Ui.Row(0));   // the position outranks the file name; cut to the width
        Assert.Equal(0, v.Model.Height);
        v.Ui.Key(Key.J);
        v.Ui.Key(new Key('G'));
        v.Ui.Key(new Key('/'));
        v.Ui.Type("line");
        Assert.StartsWith("/line", v.Ui.Row(0));
        v.Ui.Key(Key.Esc);
        Assert.NotEqual("", v.Ui.Row(0).Trim());   // the status line is back
        Assert.Equal(v.Model.StatusTextFor(10), v.Ui.Row(0).TrimEnd());
    }

    [Fact]
    public void Changed_FromABackgroundThread_RedrawsOnTheUiLoop()
    {
        using var v = new Viewer(Numbered(5));
        v.WaitForRow(0, "line 1 ");

        var t = new Thread(() => v.Model.Notice = "hello from the pool");
        t.Start();
        t.Join();

        v.Ui.WaitUntil(() => v.Ui.Row(4).Contains("hello from", StringComparison.Ordinal), "the notice");
    }

    [Fact]
    public void Wheel_ScrollsThreeLines()
    {
        using var v = new Viewer(Numbered(20));
        v.WaitForRow(0, "line 1 ");

        v.Ui.Mouse(MouseFlags.WheeledDown, 1, 1);

        Assert.Equal(3, v.Model.TopLine);
        v.WaitForRow(0, "line 4 ");
        v.Ui.Mouse(MouseFlags.WheeledUp, 1, 1);
        Assert.Equal(0, v.Model.TopLine);
    }

    /// <summary>100 lines "line N"; lines 2 and 51 also hold "err".</summary>
    private static string TwoErrors() => string.Concat(Enumerable.Range(1, 100)
        .Select(i => i is 2 or 51 ? $"line {i} err\n" : $"line {i}\n"));

    private static void Search(Viewer v, string text)
    {
        v.Ui.Key(new Key('/'));
        v.Ui.Type(text);
        v.Ui.Key(Key.Enter);
    }

    [Fact]
    public void L_OpensTheList_EnterJumps()
    {
        using var v = new Viewer(TwoErrors(), 60, 6);
        v.WaitForRow(0, "line 1 ");
        Search(v, "err");
        v.Ui.WaitUntil(() => v.Model.CurrentMatch is not null, "the first match");

        v.Ui.Key(new Key('L'));

        v.Ui.WaitUntil(() => v.Ui.Row(1).StartsWith("51: line 51 err", StringComparison.Ordinal), "the list");
        Assert.StartsWith("2: line 2 err", v.Ui.Row(0));
        Assert.Contains("2 lines", v.Ui.Row(5));

        v.Ui.Key(Key.CursorDown);
        v.Ui.Key(Key.Enter);

        Assert.Equal(50, v.Model.TopLine);
        v.WaitForRow(0, "line 51 err");   // the list is closed again
        Assert.DoesNotContain("2 lines", v.Ui.Row(5));
    }

    [Fact]
    public void L_WithoutASearch_ShowsTheNotice()
    {
        using var v = new Viewer(TwoErrors(), 60, 6);
        v.WaitForRow(0, "line 1 ");

        v.Ui.Key(new Key('L'));

        v.Ui.WaitUntil(() => v.Model.Notice == ViewerModel.NoSearchNotice, "the notice");
        Assert.StartsWith("line 1 ", v.Ui.Row(0));
    }

    [Fact]
    public void List_GrowsWhileSearching()
    {
        static string Lines(int from, int to) =>
            string.Concat(Enumerable.Range(from, to - from + 1).Select(i => i % 2 == 0 ? $"err {i}\n" : $"ok {i}\n"));
        var monitored = new LogDocumentOptions { PollInterval = TimeSpan.FromMilliseconds(20) };
        using var v = new Viewer(Lines(1, 10), 60, 8, monitored);   // err 2, 4, 6, 8, 10
        v.WaitForRow(0, "ok 1");
        Observe(v.Model.SetFilterAsync("err", new SearchOptions(Regex: false, MatchCase: null, WholeWord: false)));
        v.Ui.WaitUntil(() => v.Model.IsFiltered && !v.Model.IsSearching, "the filter");
        v.Ui.Key(new Key('L'));
        v.Ui.WaitUntil(() => v.Ui.Row(7).Contains("5 lines", StringComparison.Ordinal), "5 rows in the list");
        // A row's text is read in the background: the row shows its line number first.
        v.Ui.WaitUntil(() => v.Ui.Row(0).StartsWith("2: err 2", StringComparison.Ordinal), "the first row's text");

        v.File.Append(Lines(11, 20));
        _ = v.Doc.CheckForChangesAsync();

        v.Ui.WaitUntil(() => v.Ui.Row(7).Contains("10 lines", StringComparison.Ordinal), "10 rows in the list");
        v.Ui.Key(new Key('G'));
        v.Ui.WaitUntil(() => v.Ui.Row(6).StartsWith("20: err 20", StringComparison.Ordinal), "the last row");
    }

    private static void Observe(Task t) => t.ContinueWith(_ => { }, TaskScheduler.Default);

    [Fact]
    public void H_ShowsHelp_AnyKeyCloses()
    {
        using var v = new Viewer(Numbered(20), 80, 24);
        v.WaitForRow(0, "line 1 ");

        v.Ui.Key(new Key('h'));

        Assert.Contains("Keys", v.Ui.Screen());
        Assert.Contains("Find all", v.Ui.Screen());
        Assert.Contains("stop a search or close a prompt", v.Ui.Screen());
        v.Ui.Key(new Key('x'));
        v.WaitForRow(0, "line 1 ");
        Assert.DoesNotContain("Find all", v.Ui.Screen());

        v.Ui.Key(Key.F1);
        Assert.Contains("Keys", v.Ui.Screen());
        v.Ui.Key(Key.Esc);
        v.WaitForRow(0, "line 1 ");
        Assert.NotNull(v.Window);   // Esc closed the help only: the viewer is still running
        Assert.DoesNotContain("Keys", v.Ui.Screen());
    }

    [Fact]
    public void Utf8File_DrawsDecodedText()
    {
        using var v = new Viewer(new TempLog(Encoding.UTF8.GetBytes("café\n")), 80, 5);

        v.WaitForRow(0, "café");
    }
}
