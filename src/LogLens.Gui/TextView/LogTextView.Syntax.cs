using System.Diagnostics;
using Avalonia;
using Avalonia.Media;
using LogLens.Core.Documents;
using LogLens.Core.Formatting.Syntax;
using LogLens.Core.Viewing;

namespace LogLens.Gui.TextView;

/// <summary>
/// Syntax colouring (<see cref="Colorizer"/>): rows are shaped with their tokens' colours, the theme brushes
/// <c>LogLens.Syntax.&lt;TokenClass&gt;</c>. Each frame colours the rows it is about to shape, with one
/// <see cref="ISyntaxColorizer.ColorizeRange(ITextDocument, long, IReadOnlyList{string})"/> call per
/// run of consecutive document lines (a filter skips lines); the colours are kept with the shaped rows, so a row is
/// coloured once while it stays cached. Spans index the display text, as search highlights do, so tabs, wide chars and
/// the display cap map the same way.
/// </summary>
public sealed partial class LogTextView
{
    /// <summary>The colorizer of the rows (the formatted view's format); null = uncoloured.</summary>
    public static readonly StyledProperty<ISyntaxColorizer?> ColorizerProperty =
        AvaloniaProperty.Register<LogTextView, ISyntaxColorizer?>(nameof(Colorizer));

    private static readonly TokenClass[] TokenClasses = Enum.GetValues<TokenClass>();

    public ISyntaxColorizer? Colorizer
    {
        get => GetValue(ColorizerProperty);
        set => SetValue(ColorizerProperty, value);
    }

    /// <summary>The theme brush of each <see cref="TokenClass"/>, indexed by class (the text brush when missing).</summary>
    private IBrush[] SyntaxBrushes(IBrush foreground) =>
        [.. TokenClasses.Select(c => Brush("LogLens.Syntax." + c, foreground))];

    /// <summary>Colours the rendered rows that have text but are not shaped yet, before the frame shapes them: one
    /// colorizer call per run of consecutive document lines. Rows whose colours cannot be read (the document went away)
    /// are shown uncoloured.</summary>
    private void ColorRows(VisibleLineCache lines, long version, long top, int rendered, long count, Stopwatch timing)
    {
        if (_shaped.Colorizer is not { } colorizer || Document is not { } doc) return;
        List<DisplayLine>? run = null;
        for (int i = 0; i < rendered && top + i < count; i++)
        {
            if (!lines.TryGet(top + i, out var line) || !_shaped.NeedsColors(version, line))
            {
                ColorRun(colorizer, doc, version, run, timing);
                continue;
            }
            if (run is { Count: > 0 } && line.DocumentLine != run[^1].DocumentLine + 1) ColorRun(colorizer, doc, version, run, timing);
            (run ??= []).Add(line);
        }
        ColorRun(colorizer, doc, version, run, timing);
    }

    private void ColorRun(ISyntaxColorizer colorizer, ITextDocument doc, long version,
        List<DisplayLine>? run, Stopwatch timing)
    {
        if (run is not { Count: > 0 }) return;
        timing.Start();
        IReadOnlyList<IReadOnlyList<ColorSpan>>? spans;
        try
        {
            spans = colorizer.ColorizeRange(doc, run[0].DocumentLine, [.. run.Select(l => l.Text)]);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or UnauthorizedAccessException)
        {
            spans = null;   // the look-back could not read the document (closed or swapped meanwhile)
        }
        for (int k = 0; k < run.Count; k++) _shaped.AddColors(version, run[k], spans?[k] ?? []);
        timing.Stop();
        run.Clear();
    }
}
