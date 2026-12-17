namespace LogLens.Core.Formatting.Syntax;

/// <summary>The colour class of a token in a formatted line.</summary>
public enum TokenClass { Key, String, Number, Literal, Punctuation, ElementName, AttributeName, AttributeValue, Comment, Error }

/// <summary>A coloured run of <see cref="Length"/> chars from char <see cref="Start"/> of a line's text.</summary>
public readonly record struct ColorSpan(int Start, int Length, TokenClass Class);
