namespace LogLens.Core.Viewing;

/// <summary>Optional text shown beside a document line (for example the source line number of a formatted record).</summary>
public interface ILineLabels
{
    /// <summary>The label of <paramref name="documentLine"/> (0-based), or null when the line has none.</summary>
    string? Label(long documentLine);
}
