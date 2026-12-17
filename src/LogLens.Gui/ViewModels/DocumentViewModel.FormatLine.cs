namespace LogLens.Gui.ViewModels;

/// <summary>The Format Line panel of a tab: it formats the payload of the current line and follows the selection.</summary>
public partial class DocumentViewModel
{
    /// <summary>The Format Line panel of this tab.</summary>
    public FormatLineViewModel FormatLine { get; }

    /// <summary>UI thread: the document line of the caret, or of the selection's first row; -1 when there are no rows.</summary>
    private long CurrentFormatLine()
    {
        var rows = Rows;
        long row = SelectionAnchor == SelectionCaret ? SelectionCaret.Row : Math.Min(SelectionAnchor.Row, SelectionCaret.Row);
        return row >= 0 && row < rows.RowCount ? rows.DocumentLine(row) : -1;
    }
}
