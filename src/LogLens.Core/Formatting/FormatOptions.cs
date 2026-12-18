namespace LogLens.Core.Formatting;

/// <summary>Layout options of a formatter. <see cref="Indent"/> is 2 or 4 spaces.</summary>
public sealed record FormatOptions(int Indent = 2)
{
    /// <summary>Lines deeper than this many levels are indented as this level (the depth itself is kept), so deep
    /// nesting cannot blow the copy up quadratically.</summary>
    public const int MaxIndentLevels = 64;

    private readonly int _indent = Validate(Indent);

    public int Indent
    {
        get => _indent;
        init => _indent = Validate(value);
    }

    private static int Validate(int indent) =>
        indent is 2 or 4 ? indent : throw new ArgumentOutOfRangeException(nameof(Indent), indent, "Indent must be 2 or 4.");
}
