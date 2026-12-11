using System.Text;
using LogLens.Core.Documents;
using LogLens.Core.Text;
using LogLens.Gui.Tests.TestSupport;
using LogLens.Gui.TextView;

namespace LogLens.Gui.Tests;

/// <summary>Copy text building off the UI thread: cheap size pre-check, cancellation, row changes.</summary>
public sealed class SelectionTextTests
{
    private static readonly TextPosition Start = new(0, 0);

    [Fact]
    public void HugeContiguousSelection_IsRefusedWithoutReadingTheLines()
    {
        // 100 lines of 4 MB: 400 MB, at least 100 M chars, over the 33.5 M char limit.
        var doc = new ScriptedDocument(100, 4_000_000);
        var rows = new SteppedRows(100);
        var r = SelectionText.Build(doc, rows, 0, Start, new TextPosition(99, TextPosition.LineEnd),
            SelectionText.MaxClipboardChars, null, CancellationToken.None);
        Assert.True(r.TooLarge);
        Assert.Null(r.Text);
        Assert.True(doc.Reads <= 2, $"{doc.Reads} reads");
    }

    [Fact]
    public void FilteredRows_SkipThePreCheck_ButStillRefuse()
    {
        // Every other line: the byte span is not a lower bound, so the rows are read until the limit is hit.
        var doc = new ScriptedDocument(200, 1_000);
        var rows = new SteppedRows(100, step: 2);
        var r = SelectionText.Build(doc, rows, 0, Start, new TextPosition(99, TextPosition.LineEnd),
            maxChars: 50_000, null, CancellationToken.None);
        Assert.True(r.TooLarge);
        Assert.True(doc.Reads > 2);
    }

    [Fact]
    public void SmallContiguousSelection_PassesThePreCheck()
    {
        var doc = new ScriptedDocument(10, 11);   // 10 chars + LF
        var r = SelectionText.Build(doc, new SteppedRows(10), 0, Start, new TextPosition(9, TextPosition.LineEnd),
            SelectionText.MaxClipboardChars, null, CancellationToken.None);
        Assert.False(r.TooLarge);
        Assert.Equal(string.Join("\n", Enumerable.Repeat(new string('x', 10), 10)), r.Text);
    }

    [Fact]
    public void CancellationMidBuild_Throws()
    {
        var doc = new ScriptedDocument(1_000, 11);
        using var cts = new CancellationTokenSource();
        doc.OnRead = n => { if (n == 10) cts.Cancel(); };
        Assert.Throws<OperationCanceledException>(() => SelectionText.Build(doc, new SteppedRows(1_000), 0, Start,
            new TextPosition(999, TextPosition.LineEnd), SelectionText.MaxClipboardChars, null, cts.Token));
        Assert.True(doc.Reads < 100);
    }

    [Fact]
    public void RowsVersionChangeMidBuild_Aborts()
    {
        var doc = new ScriptedDocument(1_000, 11);
        var rows = new SteppedRows(1_000);
        doc.OnRead = n => { if (n == 10) Interlocked.Increment(ref rows.VersionValue); };
        var r = SelectionText.Build(doc, rows, 0, Start, new TextPosition(999, TextPosition.LineEnd),
            SelectionText.MaxClipboardChars, null, CancellationToken.None);
        Assert.Null(r.Text);
        Assert.False(r.TooLarge);
        Assert.True(doc.Reads < 100);
    }

    [Fact]
    public void Progress_IsReported_ForLongBuilds()
    {
        var doc = new ScriptedDocument(200_000, 11);
        var reports = new List<double>();
        var progress = new SyncProgress(reports.Add);
        var r = SelectionText.Build(doc, new SteppedRows(200_000), 0, Start, new TextPosition(199_999, TextPosition.LineEnd),
            SelectionText.MaxClipboardChars, progress, CancellationToken.None, progressInterval: TimeSpan.Zero);
        Assert.NotNull(r.Text);
        Assert.NotEmpty(reports);
        Assert.All(reports, p => Assert.InRange(p, 0, 1));
        Assert.Equal(reports.OrderBy(p => p), reports);
    }

    private sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
