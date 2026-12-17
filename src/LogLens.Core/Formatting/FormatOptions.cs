namespace LogLens.Core.Formatting;

/// <summary>Layout options of a formatter. <see cref="Indent"/> is 2 or 4 spaces.</summary>
public sealed record FormatOptions(int Indent = 2)
{
    private readonly int _indent = Validate(Indent);

    public int Indent
    {
        get => _indent;
        init => _indent = Validate(value);
    }

    private static int Validate(int indent) =>
        indent is 2 or 4 ? indent : throw new ArgumentOutOfRangeException(nameof(Indent), indent, "Indent must be 2 or 4.");
}
