using LogLens.Core.Csv;

namespace LogLens.Core.Tests.Csv;

public class CsvColumnsTests
{
    private static readonly CsvDialect Comma = new(',');
    private static readonly CsvDialect Semi = new(';');

    [Theory]
    [InlineData(0, "A")]
    [InlineData(25, "Z")]
    [InlineData(26, "AA")]
    [InlineData(27, "AB")]
    [InlineData(701, "ZZ")]
    [InlineData(702, "AAA")]
    public void Columns_Names(int column, string name) => Assert.Equal(name, CsvColumns.Name(column));

    [Fact]
    public void Columns_EstimateWidths_Clamped()
    {
        var cells = new[] { 1, 30, 500 }.Select(n => new CsvCell(new string('x', n), false, false)).ToList();
        var widths = CsvColumns.EstimateWidths([new CsvRecord(0, cells, false, false)]);
        Assert.Equal([4, 30, 60], widths);
    }

    [Theory]
    [InlineData("12", ',', true)]
    [InlineData(" -3.5 ", ',', true)]
    [InlineData("1e5", ',', true)]
    [InlineData("1.5E-3", ',', true)]
    [InlineData(".5", ',', true)]
    [InlineData("1,5", ',', false)]
    [InlineData("1.234,50", ',', false)]
    [InlineData("1.234,50", ';', true)]
    [InlineData("-3,5", ';', true)]
    [InlineData("1.234", ';', true)]
    [InlineData("12.34.567", ';', false)]
    [InlineData("1.2345,5", ';', false)]
    [InlineData("", ',', false)]
    [InlineData("   ", ',', false)]
    [InlineData("2024-01-05", ',', false)]
    [InlineData("Rossi", ';', false)]
    [InlineData("NaN", ',', false)]
    [InlineData("1e", ',', false)]
    [InlineData("-", ',', false)]
    public void IsNumber(string cell, char delimiter, bool expected) =>
        Assert.Equal(expected, CsvColumns.IsNumber(cell, new CsvDialect(delimiter)));

    [Fact]
    public void Display_MapsBreaksAndControls()
    {
        Assert.Equal("a↵b↵c↵d", CsvColumns.Display("a\r\nb\rc\nd"));
        Assert.Equal("a␀b", CsvColumns.Display("a\0b"));
        Assert.Equal("plain\t", CsvColumns.Display("plain\t"));
    }
}
