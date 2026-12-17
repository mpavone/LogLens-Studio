using LogLens.Core.Formatting;
using LogLens.Core.Viewing;

namespace LogLens.Core.Tests.Viewing;

/// <summary>The filtered view of JSON Lines records: matching lines expanded to their whole records.</summary>
public sealed class RecordRowSourceTests
{
    /// <summary>Records of 3 lines at 0, 4 and 8, each followed by a blank separator but the last (11 lines).</summary>
    private static RecordMap ThreeRecords()
    {
        var map = new RecordMap();
        map.Add(0, 0);
        map.Add(1, 4);
        map.Add(2, 8);
        map.UpdateLinesWritten(11);
        return map;
    }

    private static long[] Lines(IRowSource rows) =>
        Enumerable.Range(0, (int)rows.RowCount).Select(r => rows.DocumentLine(r)).ToArray();

    [Fact]
    public void RecordRowSource_ExpandsMatchesToRecords()
    {
        using var rows = new RecordRowSource(new FilteredRowSource([1, 9]), ThreeRecords());

        Assert.Equal([0, 1, 2, 3, 8, 9, 10], Lines(rows));
        Assert.Equal(-1, rows.DocumentLine(7));
        Assert.Equal(-1, rows.DocumentLine(-1));
        Assert.Equal(0, rows.RowOfLine(0));
        Assert.Equal(3, rows.RowOfLine(3));
        Assert.Equal(4, rows.RowOfLine(5));    // record 1 is not kept: the next shown line is 8
        Assert.Equal(6, rows.RowOfLine(10));
        Assert.Equal(-1, rows.RowOfLine(11));
    }

    [Fact]
    public void RecordRowSource_OneRecordPerManyMatches()
    {
        using var rows = new RecordRowSource(new FilteredRowSource([4, 5, 6]), ThreeRecords());

        Assert.Equal([4, 5, 6, 7], Lines(rows));
    }

    [Fact]
    public void RecordRowSource_GrowsLive()
    {
        var map = ThreeRecords();
        var matches = new FilteredRowSource([1]);
        using var rows = new RecordRowSource(matches, map);
        long version = rows.Version;
        int changed = 0;
        rows.Changed += (_, _) => changed++;
        Assert.Equal([0, 1, 2, 3], Lines(rows));

        // A new record arrives (follow) and one of its lines matches.
        map.Add(3, 12);
        map.UpdateLinesWritten(15);
        matches.Append(13);
        matches.NotifyChanged();

        Assert.Equal([0, 1, 2, 3, 12, 13, 14], Lines(rows));
        Assert.Equal(version, rows.Version);
        Assert.Equal(matches.Version, rows.Version);
        Assert.Equal(1, changed);
    }

    [Fact]
    public void RecordRowSource_LastRecordGrowsWithTheCopy()
    {
        var map = new RecordMap();
        map.Add(0, 0);
        map.UpdateLinesWritten(2);   // the record is still being written
        using var rows = new RecordRowSource(new FilteredRowSource([1]), map);
        Assert.Equal([0, 1], Lines(rows));

        map.UpdateLinesWritten(3);
        Assert.Equal([0, 1, 2], Lines(rows));
    }
}
