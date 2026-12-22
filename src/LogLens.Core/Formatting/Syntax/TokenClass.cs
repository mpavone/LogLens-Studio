namespace LogLens.Core.Formatting.Syntax;

/// <summary>The colour class of a token in a formatted line.</summary>
public enum TokenClass { Key, String, Number, Literal, Punctuation, ElementName, AttributeName, AttributeValue, Comment, Error }

/// <summary>A coloured run of <see cref="Length"/> chars from char <see cref="Start"/> of a line's text.</summary>
public readonly record struct ColorSpan(int Start, int Length, TokenClass Class);

/// <summary>The lexer state at the end of a line (opaque): carried into the next line's colouring to skip its
/// look-back.</summary>
public readonly record struct SyntaxState
{
    internal SyntaxState(int value) => Value = value;

    internal int Value { get; }
}

/// <summary>The colours of consecutive lines: <see cref="Spans"/> per line and the state at each line's end (null:
/// unknown).</summary>
public sealed record SyntaxRange(IReadOnlyList<IReadOnlyList<ColorSpan>> Spans, IReadOnlyList<SyntaxState?> EndStates);
