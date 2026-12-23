namespace LogLens.Core.Folding;

/// <summary>How a foldable region of a formatted view ends.</summary>
public enum FoldKind
{
    /// <summary>The region ends with a closing line (a bracket or tag) at the depth of the opening line.</summary>
    Closing,

    /// <summary>The region is made of the following lines indented deeper than the opening line.</summary>
    Indented,
}
