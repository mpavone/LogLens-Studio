using System.Diagnostics;
using System.Text;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LogLens.Core.Documents;
using LogLens.Core.Formatting;
using LogLens.Core.Formatting.Syntax;
using LogLens.Gui.Settings;
using LogLens.Gui.Tests.TestSupport;
using LogLens.Gui.TextView;
using LogLens.Gui.ViewModels;
using LogLens.Gui.Views;

namespace LogLens.Gui.Tests;

/// <summary>Format Line (Task 12): the payload of the caret line, formatted and coloured in a docked panel that
/// follows the caret, works off the UI thread (latest wins) and exists only while the feature is on.</summary>
public sealed class FormatLinePanelTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("loglens-fl-").FullName;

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

    internal static async Task<(MainWindowViewModel Main, DocumentViewModel Tab)> OpenAsync(string path, AppSettings? settings = null)
    {
        var main = new MainWindowViewModel { Settings = settings ?? new AppSettings() };
        var tab = await main.OpenFileAsync(path, ct: Ct);
        Assert.NotNull(tab);
        await tab.FormatReady;
        await tab.Document.WaitForIndexAsync(Ct);
        return (main, tab);
    }

    private static void Caret(DocumentViewModel tab, long row, int col = 0) =>
        tab.ReportSelection(new TextPosition(row, col), new TextPosition(row, col));

    private static IBrush Theme(Control control, TokenClass tokenClass)
    {
        Assert.True(control.TryFindResource("LogLens.Syntax." + tokenClass, control.ActualThemeVariant, out object? value));
        return Assert.IsAssignableFrom<IBrush>(value);
    }

    [Fact]
    public void FormatLine_ShowsPayload() => HeadlessApp.RunAsync(async () =>
    {
        var (main, tab) = await OpenAsync(NewFile("a.log", "first line\n2026-12-17 INFO got {\"id\":5} done\n"));
        Caret(tab, 1, 3);
        var window = new Window { Width = 800, Height = 600, Content = new DocumentView { DataContext = tab } };
        window.Show();
        var panel = window.GetVisualDescendants().OfType<FormatLinePanel>().Single();
        Assert.False(panel.IsVisible);

        main.FormatLineCommand.Execute(null);
        Assert.True(tab.FormatLine.IsOpen);
        await tab.FormatLine.Pending;

        Assert.Null(tab.FormatLine.Message);
        Assert.Equal(["{", "  \"id\": 5", "}"], tab.FormatLine.Lines);
        Assert.Equal(DocumentFormat.Json, tab.FormatLine.Format);
        var colours = tab.FormatLine.Colors;
        Assert.Equal(3, colours.Count);
        Assert.Contains(colours[1], s => s.Class == TokenClass.Key && "  \"id\": 5".Substring(s.Start, s.Length) == "\"id\"");
        Assert.Contains(colours[1], s => s.Class == TokenClass.Number && "  \"id\": 5".Substring(s.Start, s.Length) == "5");
        Assert.Equal("{\n  \"id\": 5\n}", tab.FormatLine.CopyText);

        // The panel shows the lines in the theme's syntax brushes.
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Assert.True(panel.IsVisible);
        var keyBrush = Theme(panel, TokenClass.Key);
        var numberBrush = Theme(panel, TokenClass.Number);
        var runs = panel.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.Inlines is { Count: > 0 }).SelectMany(t => t.Inlines!.OfType<Run>()).ToList();
        Assert.Contains(runs, r => r.Text == "\"id\"" && ReferenceEquals(r.Foreground, keyBrush));
        Assert.Contains(runs, r => r.Text == "5" && ReferenceEquals(r.Foreground, numberBrush));

        window.Close();
        await main.CloseAllAsync();
    });

    [Fact]
    public void FormatLine_NoPayload_Message() => HeadlessApp.RunAsync(async () =>
    {
        var (main, tab) = await OpenAsync(NewFile("a.log", "2026-12-17 INFO [pool-1] nothing here\n"));
        Caret(tab, 0);
        main.FormatLineCommand.Execute(null);
        await tab.FormatLine.Pending;

        Assert.True(tab.FormatLine.IsOpen);
        Assert.Equal("No JSON or XML found on this line", tab.FormatLine.Message);
        Assert.Equal(FormatLineViewModel.NothingFoundMessage, tab.FormatLine.Message);
        Assert.Empty(tab.FormatLine.Lines);
        Assert.Null(tab.FormatLine.Format);
        await main.CloseAllAsync();
    });

    [Fact]
    public void FormatLine_FollowsCaret() => HeadlessApp.RunAsync(async () =>
    {
        var (main, tab) = await OpenAsync(NewFile("a.log",
            "a {\"x\":1}\nb <r k=\"v\"><c/></r>\nc plain\nd [1,2]\n"));
        Caret(tab, 0);
        main.FormatLineCommand.Execute(null);
        await tab.FormatLine.Pending;
        Assert.Equal(["{", "  \"x\": 1", "}"], tab.FormatLine.Lines);

        Caret(tab, 1, 4);
        await tab.FormatLine.Pending;
        Assert.Equal(DocumentFormat.Xml, tab.FormatLine.Format);
        Assert.Equal("<r k=\"v\">", tab.FormatLine.Lines[0]);
        Assert.Contains(tab.FormatLine.Colors[0], s => s.Class == TokenClass.ElementName);

        Caret(tab, 2);
        await tab.FormatLine.Pending;
        Assert.Equal(FormatLineViewModel.NothingFoundMessage, tab.FormatLine.Message);
        Assert.Empty(tab.FormatLine.Lines);

        // A selection: its first line.
        tab.ReportSelection(new TextPosition(3, 2), new TextPosition(0, 1));
        await tab.FormatLine.Pending;
        Assert.Equal(["{", "  \"x\": 1", "}"], tab.FormatLine.Lines);
        Assert.Null(tab.FormatLine.Message);

        // Closed: the caret is not followed.
        tab.FormatLine.CloseCommand.Execute(null);
        Assert.False(tab.FormatLine.IsOpen);
        Caret(tab, 3);
        await tab.FormatLine.Pending;
        Assert.Empty(tab.FormatLine.Lines);
        await main.CloseAllAsync();
    });

    [Fact]
    public void FormatLine_FeatureOff_Hidden() => HeadlessApp.RunAsync(async () =>
    {
        var (main, tab) = await OpenAsync(NewFile("a.log", "x {\"id\":5}\n"));
        var window = new MainWindow { DataContext = main };
        window.Show();
        Caret(tab, 0);
        main.FormatLineCommand.Execute(null);
        await tab.FormatLine.Pending;
        Dispatcher.UIThread.RunJobs();
        var panel = window.GetVisualDescendants().OfType<FormatLinePanel>().Single();
        var view = window.GetVisualDescendants().OfType<DocumentView>().Single();
        var item = view.FindControl<MenuItem>("FormatLineItem")!;
        Assert.True(panel.IsVisible);
        Assert.True(item.IsVisible);
        Assert.Same(main.FormatLineCommand, item.Command);

        await main.ToggleFormattedViewEnabledCommand.ExecuteAsync(null);   // off
        Dispatcher.UIThread.RunJobs();
        Assert.False(tab.FormatLine.IsOpen);
        Assert.False(panel.IsVisible);
        Assert.False(item.IsVisible);
        Assert.False(main.FormatLineCommand.CanExecute(null));
        main.FormatLineCommand.Execute(null);
        Assert.False(tab.FormatLine.IsOpen);

        window.Close();
        await main.CloseAllAsync();

        // Off from the start: no item, no panel.
        var (main2, tab2) = await OpenAsync(NewFile("b.log", "x {\"id\":5}\n"),
            new AppSettings { FormattedView = new FormattedViewSettings { Enabled = false } });
        var window2 = new MainWindow { DataContext = main2 };
        window2.Show();
        Dispatcher.UIThread.RunJobs();
        var view2 = window2.GetVisualDescendants().OfType<DocumentView>().Single();
        Assert.False(view2.FindControl<MenuItem>("FormatLineItem")!.IsVisible);
        Assert.False(window2.GetVisualDescendants().OfType<FormatLinePanel>().Single().IsVisible);
        Assert.False(main2.FormatLineCommand.CanExecute(null));
        window2.Close();
        await main2.CloseAllAsync();
    });

    [Fact]
    public void FormatLine_WorksOffTheUiThread_LatestWins() => HeadlessApp.RunAsync(async () =>
    {
        string path = NewFile("a.log", "a {\"first\":1}\nb {\"second\":2}\nc {\"third\":3}\n");
        using var doc = LogDocument.Open(path, new LogDocumentOptions { MonitorChanges = false });
        await doc.WaitForIndexAsync(Ct);
        using var gate = new ManualResetEventSlim(false);
        int uiReads = 0;
        var hooked = new HookedTextDocument(doc, n =>
        {
            if (Dispatcher.UIThread.CheckAccess()) Interlocked.Increment(ref uiReads);
            if (n == 1) gate.Wait(TimeSpan.FromSeconds(30));   // the first read stalls: the UI thread goes on
        });
        long line = 0;
        var vm = new FormatLineViewModel(hooked, () => line);

        vm.Open(new FormatOptions());
        Assert.True(vm.IsOpen);
        var first = vm.Pending;
        Assert.False(first.IsCompleted);   // the read is blocked on the pool, not here

        line = 2;
        vm.CaretMoved();                    // the newer line wins
        line = 1;
        vm.CaretMoved();
        gate.Set();
        await first;
        await vm.Pending;
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(0, Volatile.Read(ref uiReads));
        Assert.Equal(["{", "  \"second\": 2", "}"], vm.Lines);
        Assert.Null(hooked.ReadFailure);
        vm.CloseCommand.Execute(null);
    });
}

/// <summary>Format Line timing: a line holding a 1 MB JSON payload is shown within the spec's 100 ms.</summary>
[Collection(SerialCollection.Name)]
public sealed class FormatLinePanelTimingTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("loglens-flt-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    [Fact]
    public void FormatLine_1MBPayload_WithinBudget() => HeadlessApp.RunAsync(async () =>
    {
        var sb = new StringBuilder("2026-12-17 INFO payload {\"items\":[");
        for (int i = 0; sb.Length < 1_000_000; i++)
            sb.Append(i == 0 ? "" : ",").Append("{\"id\":").Append(i).Append(",\"name\":\"item ").Append(i).Append("\",\"ok\":true}");
        sb.Append("]} end\n");
        string path = Path.Combine(_dir, "big.log");
        File.WriteAllText(path, sb.ToString());
        var (main, tab) = await FormatLinePanelTests.OpenAsync(path);
        tab.ReportSelection(default, default);

        // Warm-up (JIT), then the measured run.
        main.FormatLineCommand.Execute(null);
        await tab.FormatLine.Pending;
        tab.FormatLine.CloseCommand.Execute(null);

        var sw = Stopwatch.StartNew();
        main.FormatLineCommand.Execute(null);
        await tab.FormatLine.Pending;
        sw.Stop();
        Assert.Null(tab.FormatLine.Message);
        Assert.True(tab.FormatLine.Lines.Count > 10_000);
        Assert.True(sw.ElapsedMilliseconds <= TimeBudget.Ms(100), $"{sw.ElapsedMilliseconds} ms");
        await main.CloseAllAsync();
    });
}
