using System.Runtime.InteropServices;
using LogLens.Cli.Tests.TestSupport;
using LogLens.Cli.Tests.Tui;
using LogLens.Cli.Tui;
using LogLens.Core.Documents;
using Terminal.Gui.App;
using Terminal.Gui.Input;
using Terminal.Gui.Testing;

namespace LogLens.Cli.Tests;

/// <summary>`view`: the terminal viewer on a TTY, the printed file otherwise. The viewer runs on an injected headless
/// application (<see cref="TuiHarness"/>); no test needs a real terminal.</summary>
[Collection(nameof(InterruptHandler))]   // TuiViewer.Run sets InterruptHandler.Suspended (process-wide)
public class ViewCommandTests
{
    private static readonly LogDocumentOptions Options = new() { MonitorChanges = false };

    private static CliConsole Console(StringWriter err, bool redirected) =>
        new(new StringWriter(), err, new StringReader(""), IsOutputRedirected: redirected, IsInputRedirected: redirected);

    /// <summary>Queues <paramref name="action"/> on the UI loop once it runs.</summary>
    private static void OnLoop(IApplication app, Action action) =>
        app.AddTimeout(TimeSpan.FromMilliseconds(20), () =>
        {
            action();
            return false;
        });

    /// <summary>Runs <paramref name="step"/> on the UI loop every 10 ms until it returns true.</summary>
    private static void EachLoop(IApplication app, Func<bool> step) =>
        app.AddTimeout(TimeSpan.FromMilliseconds(10), () => !step());

    [Fact]
    public void View_Redirected_PrintsTheFile()
    {
        using var log = new TempLog("a\r\nb\nc");
        var r = CliRunner.Run("view", "-N", log.Path);
        Assert.Equal(0, r.Exit);
        Assert.Equal("a\nb\nc\n", r.Out);
    }

    [Fact]
    public void View_OnlyInputRedirected_IsNotInteractive()
    {
        var c = new CliConsole(new StringWriter(), new StringWriter(), new StringReader(""),
            IsOutputRedirected: false, IsInputRedirected: true);
        Assert.False(c.IsInteractive);
        Assert.False((c with { IsOutputRedirected = true, IsInputRedirected = false }).IsInteractive);
    }

    [Fact]
    public async Task View_NoTuiVariable_PrintsTheFile()
    {
        using var log = new TempLog("a\nb\n");
        var o = new StringWriter();
        var e = new StringWriter();
        var console = new CliConsole(o, e, new StringReader(""), IsOutputRedirected: false, IsInputRedirected: false);
        Environment.SetEnvironmentVariable("LOGLENS_NO_TUI", "1");
        try
        {
            Assert.False(console.IsInteractive);
            int exit = await CliApp.RunAsync(["view", log.Path], console, TestContext.Current.CancellationToken);
            Assert.Equal(0, exit);
            Assert.Equal("a\nb\n", o.ToString());
            Assert.Equal("", e.ToString());
        }
        finally
        {
            Environment.SetEnvironmentVariable("LOGLENS_NO_TUI", null);
        }
        Assert.True(console.IsInteractive);
    }

    [Fact]
    public void View_MissingFile_ErrorBeforeScreen()
    {
        var missing = Path.Combine(Path.GetTempPath(), "loglens-missing-" + Guid.NewGuid().ToString("N") + ".log");
        var err = new StringWriter();
        using var app = Application.Create();   // never initialized: no screen was started

        int exit = TuiViewer.Run(Console(err, redirected: false), Options, missing, lineNumbers: false, app);

        Assert.Equal(2, exit);
        Assert.False(app.Initialized);
        Assert.Equal(CliRunner.Run("lines", missing).Err, err.ToString());
        Assert.False(InterruptHandler.Suspended);
    }

    [Fact]
    public void TuiViewer_Run_QuitReturnsZero()
    {
        using var log = new TempLog("first line\nsecond line\n");
        var err = new StringWriter();
        using var ui = new TuiHarness(40, 6);
        string firstRow = "";
        bool suspendedWhileRunning = false;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        EachLoop(ui.App, () =>
        {
            ui.App.LayoutAndDraw(true);
            firstRow = ui.Row(0);
            if (!firstRow.Contains("first line", StringComparison.Ordinal) && clock.Elapsed < TuiHarness.WaitTimeout)
                return false;   // the rows are still loading
            suspendedWhileRunning = InterruptHandler.Suspended;
            ui.App.InjectKey(Key.Q);
            return true;
        });

        int exit = TuiViewer.Run(Console(err, redirected: false), Options, log.Path, lineNumbers: true, ui.App);

        Assert.Equal(0, exit);
        Assert.Equal("", err.ToString());
        Assert.Matches(@"^ *1 first line", firstRow);   // -N: the gutter shows
        Assert.True(suspendedWhileRunning);
        Assert.False(InterruptHandler.Suspended);
        Assert.False(ui.App.Initialized);              // restored: the application was shut down
    }

    [Fact]
    public void TuiViewer_ExceptionInView_RestoresAndReturnsTwo()
    {
        using var log = new TempLog("a\n");
        var err = new StringWriter();
        using var ui = new TuiHarness(40, 6);
        bool restoredBeforeReport = false;
        var console = Console(new ReportProbe(err, () => restoredBeforeReport = !ui.App.Initialized), redirected: false);
        OnLoop(ui.App, () => throw new InvalidOperationException("boom"));

        int exit = TuiViewer.Run(console, Options, log.Path, lineNumbers: false, ui.App);

        Assert.Equal(2, exit);
        Assert.Contains("boom", err.ToString());
        Assert.True(restoredBeforeReport, "the error is printed after the terminal is restored");
        Assert.False(InterruptHandler.Suspended);
    }

    [Theory]
    [InlineData(PosixSignal.SIGTERM)]
    [InlineData(PosixSignal.SIGHUP)]
    public void TuiViewer_StopSignal_StopsTheViewerAndReturnsZero(PosixSignal signal)
    {
        using var log = new TempLog("a\n");
        var err = new StringWriter();
        using var ui = new TuiHarness(40, 6);
        var context = new PosixSignalContext(signal);
        // The signal arrives on another thread, as the runtime delivers it.
        OnLoop(ui.App, () => Task.Run(() => TuiViewer.OnStopSignal(ui.App, context)).Wait(TestContext.Current.CancellationToken));

        int exit = TuiViewer.Run(Console(err, redirected: false), Options, log.Path, lineNumbers: false, ui.App);

        Assert.Equal(0, exit);
        Assert.True(context.Cancel, "the default termination is replaced by a normal stop");
        Assert.False(ui.App.Initialized);
    }

    [Fact]
    public void StopSignal_AfterTheViewerEnded_IsHarmless()
    {
        var app = Application.Create();
        app.Dispose();
        var context = new PosixSignalContext(PosixSignal.SIGTERM);
        TuiViewer.OnStopSignal(app, context);
        Assert.True(context.Cancel);
    }

    [Fact]
    public void StopSignal_UnexpectedFailure_DoesNotEscape()
    {
        // The handler runs on a runtime thread: anything escaping it would end the process with the terminal raw.
        var context = new PosixSignalContext(PosixSignal.SIGHUP);

        TuiViewer.OnStopSignal(() => throw new NotSupportedException("unexpected"), context);

        Assert.True(context.Cancel);
    }

    [Fact]
    public void RunThenRestore_RestoreFailsToo_KeepsTheFirstFailure_AndRunsEveryStep()
    {
        var steps = new List<string>();

        var failure = TuiViewer.RunThenRestore(
            () => throw new InvalidOperationException("viewer failed"),
            () => { steps.Add("app"); throw new InvalidOperationException("restore failed"); },
            () => steps.Add("signals"));

        Assert.Equal("viewer failed", failure?.Message);
        Assert.Equal(["app", "signals"], steps);
        Assert.Equal("restore failed",
            TuiViewer.RunThenRestore(() => { }, () => throw new InvalidOperationException("restore failed"))?.Message);
        Assert.Null(TuiViewer.RunThenRestore(() => { }, () => { }));
    }

    /// <summary>A writer that records, at the first write, whether the terminal was already restored.</summary>
    private sealed class ReportProbe(StringWriter inner, Action onFirstWrite) : StringWriter
    {
        private bool _seen;

        public override void Write(char value)
        {
            Seen();
            inner.Write(value);
        }

        public override void Write(string? value)
        {
            Seen();
            inner.Write(value);
        }

        public override void WriteLine(string? value)
        {
            Seen();
            inner.WriteLine(value);
        }

        private void Seen()
        {
            if (_seen) return;
            _seen = true;
            onFirstWrite();
        }
    }
}
