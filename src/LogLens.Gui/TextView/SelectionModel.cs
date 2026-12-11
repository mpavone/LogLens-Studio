namespace LogLens.Gui.TextView;

/// <summary>
/// Caret and selection of the text view (UI thread only). The selection is logical: everything between
/// <see cref="Anchor"/> (where it started) and <see cref="Caret"/> (where it ends, and where the caret is drawn), in
/// either order; it is drawn as possibly discontinuous visual ranges on bidi lines. Positions are not validated
/// against the text: the view snaps them to grapheme boundaries and to the displayed text.
/// </summary>
public sealed class SelectionModel
{
    public TextPosition Caret { get; private set; }

    public TextPosition Anchor { get; private set; }

    public bool IsEmpty => Caret == Anchor;

    /// <summary>The selection with its earlier end first.</summary>
    public (TextPosition Start, TextPosition End) Ordered => Caret < Anchor ? (Caret, Anchor) : (Anchor, Caret);

    /// <summary>Raised when the caret or the anchor changed.</summary>
    public event EventHandler? Changed;

    /// <summary>Moves the caret to <paramref name="p"/>; the anchor stays when <paramref name="extend"/>, otherwise
    /// it follows (empty selection).</summary>
    public void MoveTo(TextPosition p, bool extend) => Set(extend ? Anchor : p, p);

    /// <summary>Selects rows [0, <paramref name="rowCount"/>) whole: from the first row's start to the last row's
    /// <see cref="TextPosition.LineEnd"/>, caret at the end. No rows: an empty selection at the start. The row count
    /// is taken now: rows appended later (indexing, follow) are not selected until select-all is repeated.</summary>
    public void SelectAll(long rowCount)
    {
        var start = new TextPosition(0, 0);
        Set(start, rowCount > 0 ? new TextPosition(rowCount - 1, TextPosition.LineEnd) : start);
    }

    /// <summary>Sets both ends.</summary>
    public void Select(TextPosition anchor, TextPosition caret) => Set(anchor, caret);

    private void Set(TextPosition anchor, TextPosition caret)
    {
        if (anchor == Anchor && caret == Caret) return;
        Anchor = anchor;
        Caret = caret;
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
