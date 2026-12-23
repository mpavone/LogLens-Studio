namespace LogLens.Core.Folding;

/// <summary>Nesting depth (0 to 255) of each line of a formatted view, known for a growing prefix of the lines.
/// A reload or rotation of the underlying document makes a new source. All members are thread-safe.</summary>
public interface IDepthSource
{
    /// <summary>Lines whose depth is known now; it only grows.</summary>
    long Count { get; }

    /// <summary>No more lines will come: the formatting ended or the index reached the end of the document.</summary>
    bool IsComplete { get; }

    /// <summary>Copies the depths of lines [<paramref name="firstLine"/>, firstLine + n) into
    /// <paramref name="into"/>, never past <see cref="Count"/>; returns n.</summary>
    int Read(long firstLine, Span<byte> into);

    /// <summary>Raised, on any thread, when <see cref="Count"/> or <see cref="IsComplete"/> may have changed.</summary>
    event EventHandler? Changed;
}
