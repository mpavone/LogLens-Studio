namespace MLogPad.Core.Documents;

public enum DocumentChangeKind { IndexProgress, IndexCompleted, Appended, Reloaded, Rotated, Deleted }

/// <summary>
/// Raised on a thread-pool thread. Lengths are document byte lengths, except for
/// <see cref="DocumentChangeKind.IndexProgress"/>: there <see cref="OldLength"/> is the length
/// being indexed and <see cref="NewLength"/> the bytes scanned so far (the run's
/// <see cref="ITextDocument.IndexedBytes"/>; increasing within one content generation, from 0
/// again after <see cref="DocumentChangeKind.Reloaded"/> or <see cref="DocumentChangeKind.Rotated"/>).
/// <see cref="Generation"/> is the <see cref="LogDocument.Generation"/> the event belongs to: for
/// <see cref="DocumentChangeKind.Reloaded"/> and <see cref="DocumentChangeKind.Rotated"/> the new
/// content's generation, for the other kinds the generation current when the event was posted
/// (for <see cref="DocumentChangeKind.IndexProgress"/>/<see cref="DocumentChangeKind.IndexCompleted"/>,
/// the generation being indexed).
/// </summary>
public sealed class DocumentChangedEventArgs(DocumentChangeKind kind, long oldLength, long newLength, long generation = 0)
    : EventArgs
{
    public DocumentChangeKind Kind { get; } = kind;
    public long OldLength { get; } = oldLength;
    public long NewLength { get; } = newLength;
    public long Generation { get; } = generation;
}
