using LogLens.Core.Formatting;

namespace LogLens.Core.Tests.Formatting;

public class PositionMapTests
{
    [Fact]
    public void PositionMap_NearestCheckpoint()
    {
        var map = new PositionMap();
        for (long line = 0; line <= 5000; line++) map.Observe(line, line * 10);
        Assert.Equal(2048L * 10, map.SourceOffsetOf(3000));
        Assert.Equal(2048, map.FormattedLineOf(25_000));
    }
}
