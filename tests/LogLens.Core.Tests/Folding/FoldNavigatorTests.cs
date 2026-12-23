using LogLens.Core.Folding;
using LogLens.Core.Tests.TestSupport;

namespace LogLens.Core.Tests.Folding;

/// <summary>The node a line belongs to, and the state that reveals a line hidden in collapsed nodes.</summary>
public sealed class FoldNavigatorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // 0 {   1 "a": {   2 "b": {   3 "c": 1   4 }   5 }   6 "s": {   7 "t": 1   8 }   9 }
    private static MemoryDepthSource ThreeLevels() => new(0, 1, 2, 3, 2, 1, 1, 2, 1, 0);

    [Fact]
    public async Task Enclosing_OfAMember_IsItsNode()
    {
        var depths = ThreeLevels();

        Assert.Equal(2, await FoldNavigator.EnclosingOpenerAsync(depths, FoldKind.Closing, 3, Ct));
        Assert.Equal(6, await FoldNavigator.EnclosingOpenerAsync(depths, FoldKind.Closing, 7, Ct));
    }

    [Fact]
    public async Task Enclosing_OfAnOpener_IsTheLineItself()
    {
        var depths = ThreeLevels();

        Assert.Equal(0, await FoldNavigator.EnclosingOpenerAsync(depths, FoldKind.Closing, 0, Ct));
        Assert.Equal(6, await FoldNavigator.EnclosingOpenerAsync(depths, FoldKind.Closing, 6, Ct));
    }

    [Fact]
    public async Task Enclosing_OfAClosingLine_IsItsOwnOpener()
    {
        var depths = ThreeLevels();

        Assert.Equal(2, await FoldNavigator.EnclosingOpenerAsync(depths, FoldKind.Closing, 4, Ct));
        Assert.Equal(1, await FoldNavigator.EnclosingOpenerAsync(depths, FoldKind.Closing, 5, Ct));
        Assert.Equal(0, await FoldNavigator.EnclosingOpenerAsync(depths, FoldKind.Closing, 9, Ct));
    }

    [Fact]
    public async Task Enclosing_AtTopLevel_IsMinusOne()
    {
        var depths = new MemoryDepthSource(0, 1, 0, 0);

        Assert.Equal(-1, await FoldNavigator.EnclosingOpenerAsync(depths, FoldKind.Indented, 2, Ct));
        Assert.Equal(-1, await FoldNavigator.EnclosingOpenerAsync(depths, FoldKind.Indented, 3, Ct));
        Assert.Equal(0, await FoldNavigator.EnclosingOpenerAsync(depths, FoldKind.Indented, 1, Ct));
    }

    [Fact]
    public async Task Reveal_ExpandsEveryCollapsedAncestor()
    {
        var depths = ThreeLevels();
        depths.Complete();
        using var rows = new FoldingRowSource(depths, FoldKind.Closing, FoldState.None.WithLevel(0));
        Assert.True(rows.IsHidden(3));

        var state = await FoldNavigator.RevealAsync(rows, 3, Ct);
        rows.SetState(state);

        Assert.False(rows.IsHidden(3));
        Assert.False(rows.IsHidden(2));
        Assert.True(rows.IsHidden(7));   // the unrelated collapsed sibling stays collapsed
        Assert.Equal(FoldMarker.Collapsed, rows.MarkerOf(6));
    }

    [Fact]
    public async Task Reveal_ExpandsAncestorsCollapsedByToggle()
    {
        var depths = ThreeLevels();
        depths.Complete();
        using var rows = new FoldingRowSource(depths, FoldKind.Closing, FoldState.None.Toggle(1).Toggle(6));

        var state = await FoldNavigator.RevealAsync(rows, 3, Ct);
        rows.SetState(state);

        Assert.False(rows.IsHidden(3));
        Assert.True(rows.IsHidden(7));
    }

    [Fact]
    public async Task Reveal_OfAShownLine_ChangesNothing()
    {
        var depths = ThreeLevels();
        depths.Complete();
        using var rows = new FoldingRowSource(depths, FoldKind.Closing, FoldState.None.Toggle(6));

        var state = await FoldNavigator.RevealAsync(rows, 6, Ct);

        Assert.Equal(rows.State.Toggled, state.Toggled);
    }

    [Fact]
    public async Task Reveal_OfAHiddenRecordSeparator_ExpandsTheRecord()
    {
        // 0 {  1 "a": 1  2 }  3 (separator)  4 {  5 "b": 2  6 }
        var depths = new MemoryDepthSource(0, 1, 0, 0, 0, 1, 0);
        depths.Complete();
        using var rows = new FoldingRowSource(depths, FoldKind.Closing, FoldState.None.Toggle(0), line => line == 3);
        Assert.True(rows.IsHidden(3));

        var state = await FoldNavigator.RevealAsync(rows, 3, Ct);
        rows.SetState(state);

        Assert.False(rows.IsHidden(3));
    }
}
