using LogLens.Cli.Tests.TestSupport;
using LogLens.Cli.Tui;
using LogLens.Core.Documents;

namespace LogLens.Cli.Tests.Tui;

/// <summary>The status line keeps what matters most when the screen is narrow (80 columns: PuTTY / ssh default).</summary>
public class StatusLayoutTests
{
    private static readonly SearchOptions Plain = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static int Columns(string s) => CellText.ColumnOf(s, s.Length);

    [Fact]
    public async Task At80Columns_FilterFollowAndNotice_AllShow()
    {
        using var f = new TempLog(string.Concat(Enumerable.Range(1, 100).Select(i => i % 10 == 0 ? $"err {i}\n" : $"line {i}\n")));
        using var doc = LogDocument.Open(f.Path, new LogDocumentOptions { MonitorChanges = false });
        await doc.WaitForIndexAsync(Ct);
        using var model = new ViewerModel(doc, 23, 80);
        await model.SetFilterAsync("err", Plain);
        model.Follow = true;
        model.Notice = ViewerModel.WrappedBottomNotice;   // after Follow: a command clears the notice

        string status = model.StatusTextFor(80);

        Assert.True(Columns(status) <= 80, $"'{status}' is wider than 80 columns");
        Assert.Contains(ViewerModel.WrappedBottomNotice, status);
        Assert.Contains("FOLLOW", status);
        Assert.Contains("filter: err (10 lines)", status);
        Assert.True(Columns(model.StatusText) > 80, "premise: the full status does not fit in 80 columns");
    }

    [Fact]
    public void Fit_ShortensTheNameFirst_ThenDropsLowPrioritySegments()
    {
        string name = "application-server-2026-12-16.log";
        StatusSegment[] segments = [new("line 1 / 9  (100%)", 7), new("FOLLOW", 1), new("Pattern not found", 0)];

        Assert.Equal(name + "  line 1 / 9  (100%)  FOLLOW  Pattern not found", StatusLayout.Fit(name, segments, 200));

        string shortened = StatusLayout.Fit(name, segments, 60);
        Assert.Equal(60, Columns(shortened));
        Assert.Contains("…", shortened);
        Assert.StartsWith("applic", shortened);
        Assert.EndsWith("  line 1 / 9  (100%)  FOLLOW  Pattern not found", shortened);

        string noPosition = StatusLayout.Fit(name, segments, 35);
        Assert.DoesNotContain("line 1", noPosition);
        Assert.EndsWith("FOLLOW  Pattern not found", noPosition);

        Assert.Equal("Pattern not…", StatusLayout.Fit(name, segments, 12));   // the notice alone, cut
    }

    [Fact]
    public void Fit_EveryWidth_NeverWiderAndNeverThrows()
    {
        // RF 5: tiny screens.
        string name = "日本語-wide-名前.log";
        StatusSegment[] segments =
            [new("line 1 / 9  (100%)", 7), new("filter: é́ (2 lines)", 2), new("FOLLOW", 1), new("search hit BOTTOM, continuing at TOP", 0)];
        for (int width = -1; width <= 140; width++)
        {
            string s = StatusLayout.Fit(name, segments, width);
            Assert.True(Columns(s) <= Math.Max(0, width), $"width {width}: '{s}'");
            if (width >= 1) Assert.NotEqual("", s);
        }
    }
}
