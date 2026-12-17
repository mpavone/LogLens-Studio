using Avalonia;
using Avalonia.Media;
using LogLens.Core.Formatting.Syntax;
using LogLens.Core.Viewing;

namespace LogLens.Gui.TextView;

/// <summary>
/// Syntax colouring (<see cref="Colorizer"/>): the <see cref="VisibleLineCache"/> colours the lines it fetches on the
/// thread pool (<see cref="DisplayLine.Colors"/>), and rows are shaped with those colours in the theme brushes
/// <c>LogLens.Syntax.&lt;TokenClass&gt;</c>. A row whose line has no colours yet is drawn uncoloured; the UI thread never
/// runs the colorizer. Spans index the display text, as search highlights do, so tabs, wide chars and the display cap
/// map the same way.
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
}
