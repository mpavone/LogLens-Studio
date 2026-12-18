using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using LogLens.Core.Formatting.Syntax;

namespace LogLens.Gui.TextView;

/// <summary>The syntax colours of the theme: the brush <c>LogLens.Syntax.&lt;TokenClass&gt;</c> of each
/// <see cref="TokenClass"/>, as seen from a control (its theme variant).</summary>
internal static class SyntaxBrushes
{
    private static readonly TokenClass[] TokenClasses = Enum.GetValues<TokenClass>();

    /// <summary>The brushes indexed by <see cref="TokenClass"/>; <paramref name="fallback"/> for a missing one.</summary>
    public static IBrush[] Resolve(StyledElement element, IBrush fallback) =>
        [.. TokenClasses.Select(c => element.TryFindResource("LogLens.Syntax." + c, element.ActualThemeVariant, out object? value)
                                     && value is IBrush brush ? brush : fallback)];
}
