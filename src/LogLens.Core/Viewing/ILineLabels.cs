namespace LogLens.Core.Viewing;

/// <summary>Optional text shown beside a document line (for example the source line number of a formatted record).</summary>
public interface ILineLabels
{
    /// <summary>The label of <paramref name="documentLine"/> (0-based), or null when the line has none.</summary>
    string? Label(long documentLine);

    /// <summary>The label of the last labelled line so far (labels grow with the lines: the view seeds its gutter width
    /// with it), or null when there is none.</summary>
    string? LastLabel { get; }
}
