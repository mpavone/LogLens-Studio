using System.Text;
using LogLens.Core.Csv;
using LogLens.Core.Documents;
using LogLens.Core.Tests.TestSupport;

namespace LogLens.Core.Tests.Csv;

public class CsvRecordReaderTests
{
    private static readonly LogDocumentOptions Manual = new() { MonitorChanges = false };
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(TempFile File, LogDocument Doc, CsvRecordIndex Index)> Open(string text, CsvDialect dialect, Encoding? enc = null)
    {
        var f = TempFile.WithText(text, enc);
        var doc = LogDocument.Open(f.Path, Manual);
        var index = CsvRecordIndex.Start(doc, dialect);
        await index.WaitForCompleteAsync(Ct);
        return (f, doc, index);
    }

    [Fact]
    public async Task Reader_UnescapesQuotes()
    {
        var (f, doc, index) = await Open("\"a \"\"b\"\" c\",d\n", new CsvDialect(','));
        using (f) using (doc) using (index)
        {
            var r = CsvRecordReader.Read(doc, index, 0);
            Assert.Equal(["a \"b\" c", "d"], r.Cells.Select(c => c.Text));
            Assert.False(r.Malformed);
        }
    }

    [Fact]
    public async Task Reader_MultiLineCell_HasLineBreak()
    {
        var (f, doc, index) = await Open("1,\"x\r\ny\"\n2,z\n", new CsvDialect(','));
        using (f) using (doc) using (index)
        {
            var r = CsvRecordReader.Read(doc, index, 0);
            Assert.True(r.Cells[1].HasLineBreak);
            Assert.False(r.Cells[0].HasLineBreak);
            Assert.Equal("x\r\ny", r.Cells[1].Text);
            Assert.Equal("x↵y", CsvColumns.Display(r.Cells[1].Text));
            Assert.Equal("z", CsvRecordReader.Read(doc, index, 1).Cells[1].Text);
        }
    }

    [Fact]
    public async Task Reader_RaggedRows()
    {
        var (f, doc, index) = await Open("a,b,c\n1,2,3,4,5\nx\n\n", new CsvDialect(',', '"', true));
        using (f) using (doc) using (index)
        {
            Assert.Equal(3, CsvRecordReader.Read(doc, index, 0).Cells.Count);
            Assert.Equal(5, CsvRecordReader.Read(doc, index, 1).Cells.Count);
            Assert.Single(CsvRecordReader.Read(doc, index, 2).Cells);
            Assert.Equal(4, index.RecordCount);   // the empty line is a record of one empty field
            var empty = CsvRecordReader.Read(doc, index, 3);
            Assert.Equal("", Assert.Single(empty.Cells).Text);
        }
    }

    [Fact]
    public async Task Reader_ExcelItalian_DecimalCommaIsNumber()
    {
        var dialect = new CsvDialect(';', '"', true);
        var (f, doc, index) = await Open("Nome;Importo\r\nRossi;1.234,50\r\n", dialect, new UTF8Encoding(true));
        using (f) using (doc) using (index)
        {
            Assert.Equal(2, index.RecordCount);
            var header = CsvRecordReader.Read(doc, index, 0);
            Assert.Equal("Nome", header.Cells[0].Text);
            var row = CsvRecordReader.Read(doc, index, 1);
            Assert.Equal(["Rossi", "1.234,50"], row.Cells.Select(c => c.Text));
            Assert.All(row.Cells.Concat(header.Cells), c => Assert.DoesNotContain('\r', c.Text));
            Assert.True(CsvColumns.IsNumber(row.Cells[1].Text, dialect));
            Assert.False(CsvColumns.IsNumber(row.Cells[0].Text, dialect));
        }
    }

    [Fact]
    public async Task Reader_Utf16Tsv()
    {
        var (f, doc, index) = await Open("a\tb\r\nc\td\r\n", new CsvDialect('\t'), new UnicodeEncoding(false, true));
        using (f) using (doc) using (index)
        {
            Assert.Equal(["a", "b"], CsvRecordReader.Read(doc, index, 0).Cells.Select(c => c.Text));
            Assert.Equal(["c", "d"], CsvRecordReader.Read(doc, index, 1).Cells.Select(c => c.Text));
        }
    }

    [Fact]
    public async Task Reader_UnclosedQuote_DoesNotThrow()
    {
        var (f, doc, index) = await Open("a,\"b\nc\nd\n", new CsvDialect(','));
        using (f) using (doc) using (index)
        {
            var r = CsvRecordReader.Read(doc, index, 0);
            Assert.Equal(2, r.Cells.Count);
        }
    }

    [Fact]
    public async Task Reader_LongCell_TruncatedFlag()
    {
        var (f, doc, index) = await Open("short," + new string('x', 100) + "\n", new CsvDialect(','));
        using (f) using (doc) using (index)
        {
            var r = CsvRecordReader.Read(doc, index, 0, maxCellChars: 10);
            Assert.False(r.Cells[0].Truncated);
            Assert.True(r.Cells[1].Truncated);
            Assert.Equal(10, r.Cells[1].Text.Length);
            Assert.False(r.Truncated);
            var cut = CsvRecordReader.Read(doc, index, 0, maxRecordBytes: 20);
            Assert.True(cut.Truncated);
        }
    }

    [Fact]
    public async Task ReadCell_Returns64KiBMax()
    {
        var (f, doc, index) = await Open("a,\"" + new string('y', 100_000) + "\",c\n", new CsvDialect(','));
        using (f) using (doc) using (index)
        {
            Assert.Equal(65536, CsvRecordReader.ReadCell(doc, index, 0, 1).Length);
            Assert.Equal("c", CsvRecordReader.ReadCell(doc, index, 0, 2));
            Assert.Equal("", CsvRecordReader.ReadCell(doc, index, 0, 9));
        }
    }

    [Fact]
    public async Task Reader_CellCut_NeverSplitsASurrogatePair()
    {
        var (f, doc, index) = await Open("ab😀c,d\n", new CsvDialect(','));
        using (f) using (doc) using (index)
        {
            var cut = CsvRecordReader.Read(doc, index, 0, maxCellChars: 3).Cells[0];
            Assert.Equal("ab", cut.Text);
            Assert.True(cut.Truncated);
            Assert.Equal("ab😀", CsvRecordReader.Read(doc, index, 0, maxCellChars: 4).Cells[0].Text);
            Assert.Equal("ab", CsvRecordReader.ReadCell(doc, index, 0, 0, maxChars: 3));
        }
    }

    [Fact]
    public async Task Reader_NonPositiveLimits_DoNotThrow()
    {
        var (f, doc, index) = await Open("a,b\n", new CsvDialect(','));
        using (f) using (doc) using (index)
        {
            var none = CsvRecordReader.Read(doc, index, 0, maxRecordBytes: 0);
            Assert.True(none.Truncated);
            Assert.Equal("", Assert.Single(none.Cells).Text);
            Assert.True(CsvRecordReader.Read(doc, index, 0, maxRecordBytes: -5).Truncated);
            Assert.All(CsvRecordReader.Read(doc, index, 0, maxCellChars: 0).Cells, c => Assert.Equal("", c.Text));
        }
    }
}
