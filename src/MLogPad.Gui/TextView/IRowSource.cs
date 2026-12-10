namespace MLogPad.Gui.TextView;

/// <summary>Maps the rows shown by the text view to 0-based document lines.</summary>
/// <remarks>
/// Thread-safety contract: every member may be called from any thread at any time without external locking (the
/// line cache and the searches read rows on the thread pool while the source grows). A reader never sees a partially
/// added row: a row below the <see cref="RowCount"/> it read maps to its final line. Within one <see cref="Version"/>
/// rows only grow (a row keeps its line); renumbering changes the version. <see cref="DocumentLine"/> of a row outside
/// [0, <see cref="RowCount"/>) may return -1, so readers check the result.
/// </remarks>
public interface IRowSource
{
    /// <summary>Rows available now; may grow (indexing, follow) or reset (reload).</summary>
    long RowCount { get; }

    /// <summary>Changes whenever rows are renumbered (reload, rotation, filter change); rows of different
    /// versions are not comparable. Must be cheap and never block (consumers read it under their locks).</summary>
    long Version { get; }

    /// <summary>0-based document line shown at <paramref name="row"/>.</summary>
    long DocumentLine(long row);

    /// <summary>Nearest row showing <paramref name="documentLine"/> or a later line; -1 if none.</summary>
    long RowOfLine(long documentLine);

    /// <summary>Raised on any thread when <see cref="RowCount"/> or <see cref="Version"/> may have changed;
    /// consumers marshal to their own thread.</summary>
    event EventHandler? Changed;
}
