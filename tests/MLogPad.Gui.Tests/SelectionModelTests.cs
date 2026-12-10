using MLogPad.Gui.TextView;

namespace MLogPad.Gui.Tests;

public sealed class SelectionModelTests
{
    [Fact]
    public void TextPosition_OrdersByRowThenChar()
    {
        Assert.True(new TextPosition(1, 9) < new TextPosition(2, 0));
        Assert.True(new TextPosition(2, 1) > new TextPosition(2, 0));
        Assert.Equal(0, new TextPosition(3, 3).CompareTo(new TextPosition(3, 3)));
    }

    [Fact]
    public void MoveTo_WithoutExtend_CollapsesSelection()
    {
        var s = new SelectionModel();
        s.MoveTo(new TextPosition(2, 5), extend: false);
        Assert.Equal(new TextPosition(2, 5), s.Caret);
        Assert.Equal(new TextPosition(2, 5), s.Anchor);
        Assert.True(s.IsEmpty);
    }

    [Fact]
    public void MoveTo_Extend_KeepsAnchor()
    {
        var s = new SelectionModel();
        s.MoveTo(new TextPosition(1, 2), extend: false);
        s.MoveTo(new TextPosition(3, 4), extend: true);
        Assert.Equal(new TextPosition(1, 2), s.Anchor);
        Assert.Equal(new TextPosition(3, 4), s.Caret);
        Assert.False(s.IsEmpty);
        Assert.Equal((new TextPosition(1, 2), new TextPosition(3, 4)), s.Ordered);
    }

    [Fact]
    public void Ordered_CaretBeforeAnchor_IsSwapped()
    {
        var s = new SelectionModel();
        s.MoveTo(new TextPosition(5, 7), extend: false);
        s.MoveTo(new TextPosition(5, 1), extend: true);
        Assert.Equal((new TextPosition(5, 1), new TextPosition(5, 7)), s.Ordered);
        s.MoveTo(new TextPosition(0, 9), extend: true);
        Assert.Equal((new TextPosition(0, 9), new TextPosition(5, 7)), s.Ordered);
    }

    [Fact]
    public void SelectAll_SpansFirstRowStartToLastRowEnd()
    {
        var s = new SelectionModel();
        s.SelectAll(3);
        Assert.Equal(new TextPosition(0, 0), s.Anchor);
        Assert.Equal(new TextPosition(2, TextPosition.LineEnd), s.Caret);
        Assert.False(s.IsEmpty);
    }

    [Fact]
    public void SelectAll_NoRows_IsEmpty()
    {
        var s = new SelectionModel();
        s.SelectAll(0);
        Assert.True(s.IsEmpty);
        Assert.Equal(new TextPosition(0, 0), s.Caret);
    }

    [Fact]
    public void Changed_IsRaisedOnlyOnChange()
    {
        var s = new SelectionModel();
        int changes = 0;
        s.Changed += (_, _) => changes++;
        s.MoveTo(new TextPosition(0, 0), extend: false);
        Assert.Equal(0, changes);
        s.MoveTo(new TextPosition(0, 1), extend: true);
        Assert.Equal(1, changes);
    }
}
