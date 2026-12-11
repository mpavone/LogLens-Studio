using LogLens.Core.Documents;

namespace LogLens.Gui.TextView;

/// <summary>Identity rows over a whole <see cref="LogDocument"/>: row n is line n. <see cref="Version"/> is
/// the document <see cref="LogDocument.Generation"/>, so it changes on every reload or rotation.</summary>
public sealed class DocumentRowSource : IRowSource, IDisposable
{
    private readonly LogDocument _doc;

    public DocumentRowSource(LogDocument doc)
    {
        _doc = doc ?? throw new ArgumentNullException(nameof(doc));
        _doc.Changed += OnDocumentChanged;
    }

    public long RowCount => _doc.LineCount;

    public long Version => _doc.Generation;

    public long DocumentLine(long row) => row;

    public long RowOfLine(long documentLine)
    {
        long count = _doc.LineCount;
        if (count == 0 || documentLine >= count) return -1;
        return Math.Max(0, documentLine);
    }

    public event EventHandler? Changed;

    public void Dispose() => _doc.Changed -= OnDocumentChanged;

    private void OnDocumentChanged(object? sender, DocumentChangedEventArgs e)
    {
        if (e.Kind is DocumentChangeKind.IndexProgress or DocumentChangeKind.IndexCompleted
            or DocumentChangeKind.Appended or DocumentChangeKind.Reloaded or DocumentChangeKind.Rotated)
            Changed?.Invoke(this, EventArgs.Empty);
    }
}
