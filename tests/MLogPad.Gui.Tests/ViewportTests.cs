using MLogPad.Gui.TextView;

namespace MLogPad.Gui.Tests;

public sealed class ViewportTests
{
    // 10 visible rows (height 200 / line 20), width 500.
    private static Viewport Make(long rows)
    {
        var v = new Viewport();
        v.SetSize(500, 200, 20);
        v.SetRowCount(rows);
        return v;
    }

    [Fact]
    public void VisibleRows_FloorAndRenderedRows_Ceil()
    {
        var v = new Viewport();
        v.SetSize(500, 205, 20);
        Assert.Equal(10, v.VisibleRows);
        Assert.Equal(11, v.RenderedRows);
    }

    [Fact]
    public void ClampsAtBothEnds()
    {
        var v = Make(100);
        v.ScrollRows(-5);
        Assert.Equal(0, v.TopRow);
        v.ScrollRows(1000);
        Assert.Equal(90, v.TopRow);
        Assert.True(v.IsAtEnd);
        v.ScrollRows(long.MaxValue);
        Assert.Equal(90, v.TopRow);
        v.ScrollRows(long.MinValue);
        Assert.Equal(0, v.TopRow);
        Assert.False(v.IsAtEnd);
    }

    [Fact]
    public void FewerRowsThanScreen_TopIsZeroAndAtEnd()
    {
        var v = Make(3);
        v.ScrollRows(5);
        Assert.Equal(0, v.TopRow);
        Assert.True(v.IsAtEnd);
    }

    [Fact]
    public void ScrollPages_MovesByPageMinusOne()
    {
        var v = Make(1000);
        v.ScrollPages(1);
        Assert.Equal(9, v.TopRow);
        v.ScrollPages(-1);
        Assert.Equal(0, v.TopRow);
    }

    [Fact]
    public void ScrollTo_Top_Center()
    {
        var v = Make(1000);
        v.ScrollTo(500, ScrollAlign.Top);
        Assert.Equal(500, v.TopRow);
        v.ScrollTo(500, ScrollAlign.Center);
        Assert.Equal(496, v.TopRow); // row 500 is within the middle of rows 496..505
        v.ScrollTo(2, ScrollAlign.Center);
        Assert.Equal(0, v.TopRow);
        v.ScrollTo(999, ScrollAlign.Center);
        Assert.Equal(990, v.TopRow);
    }

    [Fact]
    public void ScrollTo_MinimalReveal()
    {
        var v = Make(1000);
        v.ScrollTo(100, ScrollAlign.Top);
        v.ScrollTo(105, ScrollAlign.MinimalReveal);
        Assert.Equal(100, v.TopRow);          // already visible
        v.ScrollTo(109, ScrollAlign.MinimalReveal);
        Assert.Equal(100, v.TopRow);          // last fully visible row
        v.ScrollTo(110, ScrollAlign.MinimalReveal);
        Assert.Equal(101, v.TopRow);          // minimal movement down
        v.ScrollTo(50, ScrollAlign.MinimalReveal);
        Assert.Equal(50, v.TopRow);           // minimal movement up
    }

    [Fact]
    public void ScrollTo_OutOfRangeRow_Clamps()
    {
        var v = Make(100);
        v.ScrollTo(5000, ScrollAlign.Top);
        Assert.Equal(90, v.TopRow);
        v.ScrollTo(-3, ScrollAlign.Top);
        Assert.Equal(0, v.TopRow);
    }

    [Fact]
    public void SmallDocument_ScrollBarIsExact()
    {
        var v = Make(1000);
        Assert.Equal(990, v.ScrollBarMaximum);
        v.ScrollTo(123, ScrollAlign.Top);
        Assert.Equal(123, v.ScrollBarValue);
        v.SetFromScrollBar(456);
        Assert.Equal(456, v.TopRow);
    }

    [Fact]
    public void FiveBillionRows_ScrollBarReachesFirstAndLastRow()
    {
        var v = Make(5_000_000_000);
        Assert.True(v.ScrollBarMaximum <= 1e9);
        v.SetFromScrollBar(v.ScrollBarMaximum);
        Assert.Equal(5_000_000_000 - 10, v.TopRow);
        Assert.True(v.IsAtEnd);
        Assert.Equal(v.ScrollBarMaximum, v.ScrollBarValue);
        v.SetFromScrollBar(0);
        Assert.Equal(0, v.TopRow);
        Assert.Equal(0, v.ScrollBarValue);
        v.SetFromScrollBar(v.ScrollBarMaximum / 2);
        Assert.InRange(v.TopRow, 2_499_999_000L, 2_500_000_100L);
        Assert.InRange(v.ScrollBarValue, v.ScrollBarMaximum / 2 - 1, v.ScrollBarMaximum / 2 + 1);
    }

    [Fact]
    public void ScrollBar_BeyondRange_Clamps()
    {
        var v = Make(5_000_000_000);
        v.SetFromScrollBar(double.MaxValue);
        Assert.True(v.IsAtEnd);
        v.SetFromScrollBar(-5);
        Assert.Equal(0, v.TopRow);
        v.SetFromScrollBar(double.NaN);
        Assert.Equal(0, v.TopRow);
    }

    [Fact]
    public void ScrollBar_ThresholdBoundary_StaysExactAndReachable()
    {
        var v = Make(1_000_000_000 + 10);               // range exactly 1e9
        Assert.Equal(1e9, v.ScrollBarMaximum);
        v.SetFromScrollBar(1e9);
        Assert.Equal(1_000_000_000, v.TopRow);
        v = Make(1_000_000_000 + 11);                   // range 1e9 + 1: scaled
        Assert.True(v.ScrollBarMaximum <= 1e9);
        v.SetFromScrollBar(v.ScrollBarMaximum);
        Assert.True(v.IsAtEnd);
    }

    [Fact]
    public void IsAtEnd_StaysTrueWhenRowsGrow_AfterScrollToEnd()
    {
        var v = Make(100);
        v.ScrollToEnd();
        Assert.True(v.IsAtEnd);
        v.SetRowCount(150);
        Assert.False(v.IsAtEnd);        // growth alone does not move
        v.ScrollToEnd();
        Assert.True(v.IsAtEnd);
        Assert.Equal(140, v.TopRow);
    }

    [Fact]
    public void RowCountShrink_Clamps()
    {
        var v = Make(1000);
        v.ScrollToEnd();
        v.SetRowCount(50);
        Assert.Equal(40, v.TopRow);
        v.SetRowCount(0);
        Assert.Equal(0, v.TopRow);
    }

    [Fact]
    public void Resize_ReclampsTop()
    {
        var v = Make(100);
        v.ScrollToEnd();                 // top 90
        v.SetSize(500, 100, 20);         // 5 visible -> max 95
        Assert.Equal(90, v.TopRow);
        v.SetSize(500, 400, 20);         // 20 visible -> max 80
        Assert.Equal(80, v.TopRow);
    }

    [Fact]
    public void Horizontal_ClampsToWidestMinusWidth()
    {
        var v = Make(10);
        v.SetHorizontal(100);
        Assert.Equal(0, v.HorizontalOffset);       // nothing wider than the area yet
        v.ReportLineWidth(800);
        Assert.Equal(800, v.WidestLine);
        v.SetHorizontal(1000);
        Assert.Equal(300, v.HorizontalOffset);
        v.SetHorizontal(-4);
        Assert.Equal(0, v.HorizontalOffset);
    }

    [Fact]
    public void ReportLineWidth_KeepsMax()
    {
        var v = Make(10);
        v.ReportLineWidth(800);
        v.ReportLineWidth(300);
        Assert.Equal(800, v.WidestLine);
    }

    [Fact]
    public void Horizontal_ReclampsWhenAreaWidens()
    {
        var v = Make(10);
        v.ReportLineWidth(800);
        v.SetHorizontal(300);
        v.SetSize(700, 200, 20);
        Assert.Equal(100, v.HorizontalOffset);
    }

    [Fact]
    public void Changed_RaisedOnRealChangesOnly()
    {
        var v = Make(1000);
        int n = 0;
        v.Changed += (_, _) => n++;

        v.ScrollRows(5);            Assert.Equal(1, n);
        v.ScrollRows(0);            Assert.Equal(1, n);
        v.SetRowCount(1000);        Assert.Equal(1, n);
        v.SetRowCount(2000);        Assert.Equal(2, n);
        v.SetSize(500, 200, 20);    Assert.Equal(2, n);
        v.SetSize(500, 300, 20);    Assert.Equal(3, n);
        v.ReportLineWidth(900);     Assert.Equal(4, n);
        v.ReportLineWidth(10);      Assert.Equal(4, n);
        v.SetHorizontal(50);        Assert.Equal(5, n);
        v.SetHorizontal(50);        Assert.Equal(5, n);
    }

    [Fact]
    public void DegenerateSize_DoesNotThrow()
    {
        var v = new Viewport();
        v.SetSize(0, 0, 0);
        v.SetRowCount(10);
        v.ScrollRows(3);
        v.ScrollPages(1);
        Assert.Equal(0, v.VisibleRows);
        Assert.InRange(v.TopRow, 0, 10);
    }

    [Fact]
    public void ZeroVisibleRows_EndFollowKeepsLastRowAsTop()
    {
        var v = new Viewport();
        v.SetSize(500, 0, 20);          // transient 0-height layout
        v.SetRowCount(100);
        v.ScrollToEnd();
        Assert.Equal(99, v.TopRow);
        Assert.True(v.IsAtEnd);
        v.SetRowCount(103);            // rows grow while minimized
        Assert.False(v.IsAtEnd);
        v.ScrollToEnd();
        Assert.Equal(102, v.TopRow);
        Assert.Equal(102, v.ScrollBarMaximum);
    }

    [Fact]
    public void ResetHorizontalExtent_ClearsWidestAndOffset()
    {
        var v = Make(10);
        v.ReportLineWidth(2000);
        v.SetHorizontal(700);
        int n = 0;
        v.Changed += (_, _) => n++;
        v.ResetHorizontalExtent();
        Assert.Equal(0, v.WidestLine);
        Assert.Equal(0, v.HorizontalOffset);
        Assert.Equal(1, n);
        v.ResetHorizontalExtent();      // nothing to reset: no event
        Assert.Equal(1, n);
        v.ReportLineWidth(600);
        Assert.Equal(600, v.WidestLine);
    }

    [Fact]
    public void ScrollBarViewportSize_IsVisibleRowsInScrollBarUnits()
    {
        var v = Make(100);
        Assert.Equal(10, v.ScrollBarViewportSize);

        var huge = Make(5_000_000_000);
        long maxTop = 5_000_000_000 - 10;
        Assert.Equal(10.0 / maxTop * Viewport.MaxScrollSteps, huge.ScrollBarViewportSize, 6);

        var empty = new Viewport();
        Assert.Equal(0, empty.ScrollBarViewportSize);
    }
}
