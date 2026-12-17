using LogLens.Core.Formatting;

namespace LogLens.Core.Tests.Formatting;

public class RecordMapTests
{
    [Fact]
    public void RecordMap_Labels_And_Ranges()
    {
        var map = new RecordMap();
        map.Add(0, 0); map.Add(1, 4); map.Add(2, 9);
        map.UpdateLinesWritten(12);
        Assert.Equal("1", map.Label(0));
        Assert.Null(map.Label(1));
        Assert.Equal("2", map.Label(4));
        Assert.Equal(1, map.SourceLineOf(6));
        Assert.Equal((4L, 5L), map.RangeOf(1));
        Assert.Equal((9L, 3L), map.RangeOf(2));
        Assert.Equal(9, map.FirstLineOfSourceLine(2));
        Assert.Equal(-1, map.FirstLineOfSourceLine(7));
    }
}
