using LogLens.Core.Formatting.Syntax;
using Terminal.Gui.Drawing;
using Terminal.Gui.Drivers;
using Attribute = Terminal.Gui.Drawing.Attribute;

namespace LogLens.Cli.Tui;

/// <summary>How many colours the terminal viewer may use for syntax colouring.</summary>
internal enum ColourDepth { None, Sixteen, TwoFiftySix }

/// <summary>Maps <see cref="TokenClass"/> to a foreground colour for the terminal: the 16 ANSI colours, or the xterm
/// 256-colour indices nearest to the Studio dark theme's token colours; none on monochrome terminals or with
/// <c>NO_COLOR</c>. Only the foreground changes.</summary>
internal static class TuiPalette
{
    /// <summary>The depth for this process and <paramref name="driver"/>.</summary>
    public static ColourDepth Detect(IDriver? driver) =>
        Detect(Environment.GetEnvironmentVariable("NO_COLOR"), Environment.GetEnvironmentVariable("TERM"),
            Environment.GetEnvironmentVariable("COLORTERM"),
            driver?.ColorCapabilities?.Capability, driver?.SupportsTrueColor ?? false);

    /// <summary>The depth for given environment values (<c>NO_COLOR</c>, <c>TERM</c>) and driver support: none when
    /// <c>NO_COLOR</c> is set (non-empty) or the driver has no colours; "256" (RGB of the xterm indices) only when true
    /// colour is detected (<c>COLORTERM</c> is <c>truecolor</c> / <c>24bit</c>, or the driver says so); else 16.
    /// <paramref name="term"/> is accepted for symmetry but a bare <c>256color</c> does not enable RGB.</summary>
    public static ColourDepth Detect(string? noColor, string? term, string? colorTerm, ColorCapabilityLevel? driverLevel, bool trueColor)
    {
        if (!string.IsNullOrEmpty(noColor) || driverLevel == ColorCapabilityLevel.NoColor) return ColourDepth.None;
        // RGB is emitted only where true colour is known: a 256-colour-only terminal gets the 16-colour palette.
        if (trueColor || driverLevel == ColorCapabilityLevel.TrueColor
            || string.Equals(colorTerm, "truecolor", StringComparison.OrdinalIgnoreCase)
            || string.Equals(colorTerm, "24bit", StringComparison.OrdinalIgnoreCase))
            return ColourDepth.TwoFiftySix;
        return ColourDepth.Sixteen;
    }

    /// <summary>The attribute of a token: <paramref name="normal"/> with a new foreground; null when the class keeps
    /// the default colour or <paramref name="depth"/> is <see cref="ColourDepth.None"/>.</summary>
    public static Attribute? For(TokenClass c, ColourDepth depth, Attribute normal)
    {
        Color? fg = depth switch
        {
            ColourDepth.Sixteen => Sixteen(c),
            ColourDepth.TwoFiftySix => XTerm(TwoFiftySix(c)),
            _ => null,
        };
        return fg is { } f ? new Attribute(f, normal.Background, normal.Style) : null;
    }

    private static Color? Sixteen(TokenClass c) => c switch
    {
        TokenClass.Key or TokenClass.AttributeName => ColorName16.Cyan,
        TokenClass.String or TokenClass.AttributeValue => ColorName16.Green,
        TokenClass.Number => ColorName16.Magenta,
        TokenClass.Literal => ColorName16.Yellow,
        TokenClass.ElementName => ColorName16.BrightBlue,   // dark blue is hard to read on a dark background
        TokenClass.Comment => ColorName16.DarkGray,
        TokenClass.Error => ColorName16.Red,
        _ => null,
    };

    /// <summary>xterm-256 index nearest to the Studio dark theme colour of the class (Key 9CDCFE → 153, String CE9178 →
    /// 174, Number B5CEA8 → 151, Literal 569CD6 → 74, Punctuation A6A6A6 → 248, Comment 6A9955 → 65, Error FF6B6B → 203).</summary>
    internal static int TwoFiftySix(TokenClass c) => c switch
    {
        TokenClass.Key or TokenClass.AttributeName => 153,
        TokenClass.String or TokenClass.AttributeValue => 174,
        TokenClass.Number => 151,
        TokenClass.Literal or TokenClass.ElementName => 74,
        TokenClass.Punctuation => 248,
        TokenClass.Comment => 65,
        _ => 203,
    };

    /// <summary>The RGB of an xterm-256 colour cube (16–231) or grey ramp (232–255) index.</summary>
    internal static Color XTerm(int index)
    {
        if (index >= 232) { int g = 8 + (index - 232) * 10; return new Color(g, g, g); }
        int i = index - 16;
        static int Level(int n) => n == 0 ? 0 : 55 + n * 40;
        return new Color(Level(i / 36), Level(i / 6 % 6), Level(i % 6));
    }
}
