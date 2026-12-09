namespace MLogPad.Core.Documents;

public enum DocumentChangeKind { IndexProgress, IndexCompleted, Appended, Reloaded, Rotated, Deleted }

/// <summary>Raised on a thread-pool thread. Lengths are document byte lengths.</summary>
public sealed class DocumentChangedEventArgs(DocumentChangeKind kind, long oldLength, long newLength) : EventArgs
{
    public DocumentChangeKind Kind { get; } = kind;
    public long OldLength { get; } = oldLength;
    public long NewLength { get; } = newLength;
}
