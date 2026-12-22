namespace LogLens.Gui.Grid;

/// <summary>A cell of the CSV grid: the 0-based data row (as numbered by the grid's row source) and the 0-based
/// column.</summary>
public readonly record struct GridPosition(long Row, int Column);
