namespace LogLens.Gui.Grid;

/// <summary>
/// Cell selection of the CSV grid (UI thread only): the rectangle of cells between <see cref="Anchor"/> (where it
/// started) and <see cref="Caret"/> (the current cell, where keys move from), in any direction. Rows are rows of the
/// grid's row source (view rows), not record indices. Positions are not validated: the grid clamps them.
/// </summary>
public sealed class CellSelection
{
    public GridPosition Caret { get; private set; }

    public GridPosition Anchor { get; private set; }

    /// <summary>One cell selected (the caret's).</summary>
    public bool IsSingleCell => Caret == Anchor;

    /// <summary>The selected rectangle as its top-left and bottom-right cells.</summary>
    public (GridPosition TopLeft, GridPosition BottomRight) Ordered =>
        (new GridPosition(Math.Min(Anchor.Row, Caret.Row), Math.Min(Anchor.Column, Caret.Column)),
            new GridPosition(Math.Max(Anchor.Row, Caret.Row), Math.Max(Anchor.Column, Caret.Column)));

    /// <summary>True when <paramref name="p"/> is inside the selected rectangle.</summary>
    public bool Contains(GridPosition p)
    {
        var (topLeft, bottomRight) = Ordered;
        return p.Row >= topLeft.Row && p.Row <= bottomRight.Row && p.Column >= topLeft.Column && p.Column <= bottomRight.Column;
    }

    /// <summary>Raised when the caret or the anchor changed.</summary>
    public event EventHandler? Changed;

    /// <summary>Moves the caret to <paramref name="p"/>; the anchor stays when <paramref name="extend"/>, otherwise
    /// it follows (one cell).</summary>
    public void MoveTo(GridPosition p, bool extend) => Select(extend ? Anchor : p, p);

    /// <summary>Sets both ends.</summary>
    public void Select(GridPosition anchor, GridPosition caret)
    {
        if (anchor == Anchor && caret == Caret) return;
        Anchor = anchor;
        Caret = caret;
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
