using System.Text;
using LogLens.Core.Documents;
using LogLens.Core.Formatting;
using LogLens.Core.Tests.TestSupport;

namespace LogLens.Core.Tests.Formatting;

public class FormatDetectorTests
{
    private static FormatDetection Detect(string text, string fileName = "x.log", Encoding? encoding = null)
    {
        using var file = TempFile.WithText(text, encoding);
        using var doc = LogDocument.Open(file.Path);
        return FormatDetector.Detect(doc, fileName);
    }

    [Theory]
    [InlineData("{\"a\":1}")]
    [InlineData("[1,2]")]
    [InlineData("  \n{\"a\":")]
    [InlineData("{ // c\n \"a\": 1, }")]
    [InlineData("{\"a\":1}\n")]
    public void Json(string text) => Assert.Equal(DocumentFormat.Json, Detect(text).Format);

    [Fact]
    public void JsonLines() =>
        Assert.Equal(DocumentFormat.JsonLines, Detect("{\"a\":1}\n{\"b\":2}\n{\"c\":3}\n").Format);

    [Fact]
    public void JsonLines_ToleratesOneBadLineInTwenty()
    {
        string text = string.Concat(Enumerable.Repeat("{\"a\":1}\n", 19)) + "oops\n";
        Assert.Equal(DocumentFormat.JsonLines, Detect(text).Format);
    }

    [Fact]
    public void LogLinesStartingWithBracket_AreText() =>
        Assert.Equal(DocumentFormat.Text, Detect("[INFO] started\n[WARN] x\n").Format);

    [Theory]
    [InlineData("<?xml version=\"1.0\"?><a/>", DocumentFormat.Xml)]
    [InlineData("<root><b>", DocumentFormat.Xml)]
    [InlineData("<a x=\"1\"><!-- c --><![CDATA[ < ]]><b/></a>\n", DocumentFormat.Xml)]
    [InlineData("<not xml", DocumentFormat.Text)]
    [InlineData("<a></b>", DocumentFormat.Text)]
    [InlineData("<a></a> trailing text\n", DocumentFormat.Text)]
    [InlineData("<134>Dec 17 12:00:00 host app: started\n", DocumentFormat.Text)]
    [InlineData("<!DOCTYPE r [<!ENTITY x \"a]>b\">]>\n<r>&x;</r>", DocumentFormat.Xml)]
    [InlineData("<?xml version=\"1.0\"?><a/>\n<?xml version=\"1.0\"?><b/>\n", DocumentFormat.Xml)]
    [InlineData("<a x=1/>", DocumentFormat.Text)]
    [InlineData("<!-- only a comment -->\n", DocumentFormat.Text)]
    [InlineData("<?xml version=\"1.0\"?>\n<!-- c -->\n<a/>", DocumentFormat.Xml)]
    public void Xml(string text, DocumentFormat expected) => Assert.Equal(expected, Detect(text).Format);

    [Fact]
    public void Yaml_ByExtension_And_Content()
    {
        const string yaml = "a: 1\nb:\n  - x\n";
        Assert.Equal(DocumentFormat.Yaml, Detect(yaml, "cfg.yaml").Format);
        Assert.Equal(DocumentFormat.Yaml, Detect(yaml, "x.txt").Format);
        Assert.Equal(DocumentFormat.Text, Detect("hello world\n", "x.txt").Format);
    }

    [Fact]
    public void Csv_Delimiters()
    {
        Assert.Equal(new FormatDetection(DocumentFormat.Csv, ',', true), Detect("a,b,c\n1,2,3\n4,5,6\n", "x.txt"));
        Assert.Equal(new FormatDetection(DocumentFormat.Csv, ';', true), Detect("a;b\n1;2\n", "x.csv"));
        Assert.Equal(new FormatDetection(DocumentFormat.Tsv, '\t', true), Detect("a\tb\n1\t2\n", "x.tsv"));
        var quoted = Detect("\"x,y\",z,w\n\"1\n2\",3,4\n", "x.txt");
        Assert.Equal(DocumentFormat.Csv, quoted.Format);
        Assert.Equal(',', quoted.Delimiter);
    }

    [Fact]
    public void Csv_NoHeader_WhenFirstRecordIsNumeric() =>
        Assert.False(Detect("1,2,3\n3,4,5\n5,6,7\n", "x.txt").HasHeader);

    [Fact]
    public void Extension_WinsOverWeakGuess()
    {
        Assert.Equal(DocumentFormat.Text, Detect("[INFO] a", "x.json").Format);
        var csv = Detect("one\ntwo\n", "x.csv");
        Assert.Equal(DocumentFormat.Csv, csv.Format);
        Assert.Equal(',', csv.Delimiter);
    }

    [Fact]
    public void Utf16Le_Json() =>
        Assert.Equal(DocumentFormat.Json, Detect("{\"a\":1}", encoding: new UnicodeEncoding(false, true)).Format);

    [Fact]
    public void BigSingleLineJson_TruncatedSample_IsJson() =>
        Assert.Equal(DocumentFormat.Json,
            Detect("[" + string.Join(",", Enumerable.Range(0, 40000).Select(i => i.ToString())) + "]").Format);

    [Theory]
    [InlineData("x.log")]
    [InlineData("x.txt")]
    public void Log4NetLines_AreText(string name) =>
        Assert.Equal(DocumentFormat.Text,
            Detect("2026-12-17 12:00:00,123 [1] INFO App - started\n2026-12-17 12:00:01,456 [1] INFO App - done\n", name).Format);

    [Fact]
    public void TwoFieldContentIsText_ButCsvByExtension()
    {
        Assert.Equal(DocumentFormat.Text, Detect("a,b\n1,2\n3,4\n", "x.txt").Format);
        Assert.Equal(new FormatDetection(DocumentFormat.Csv, ',', true), Detect("a,b\n1,2\n3,4\n", "x.csv"));
    }

    [Fact]
    public void ThreeFieldContentInTxt_IsCsv() =>
        Assert.Equal(DocumentFormat.Csv, Detect("a,b,c\n1,2,3\n4,5,6\n", "x.txt").Format);
    [Fact]
    public void ThreeFieldContentInLog_IsText() =>
        Assert.Equal(DocumentFormat.Text, Detect("a,b,c\n1,2,3\n4,5,6\n", "x.log").Format);

    [Fact]
    public void JsonDeeperThan64Levels_IsJson() =>
        Assert.Equal(DocumentFormat.Json, Detect(new string('[', 100) + "1" + new string(']', 100), "x.log").Format);

    [Fact]
    public void LogFile_IsNeverYamlByContent()
    {
        const string trace = "System.Exception: boom\n   at X\n   at Y\n";
        Assert.Equal(DocumentFormat.Text, Detect(trace, "x.log").Format);
        Assert.Equal(DocumentFormat.Text, Detect("a: 1\nb:\n  - x\n", "x.log").Format);
    }

    [Fact]
    public void NullPath_Throws()
    {
        using var file = TempFile.WithText("{}");
        using var doc = LogDocument.Open(file.Path);
        Assert.Throws<ArgumentNullException>(() => FormatDetector.Detect(doc, null!));
    }

    [Theory]
    [InlineData("x.txt")]
    [InlineData("x.log")]
    public void PhpProcessingInstruction_IsText(string name) =>
        Assert.Equal(DocumentFormat.Text, Detect("<?php echo 1; ?>\n", name).Format);

    private static LogLens.Core.Csv.CsvDialect? DetectDialect(string text, char? preferred)
    {
        using var file = TempFile.WithText(text);
        using var doc = LogDocument.Open(file.Path);
        return FormatDetector.DetectCsvDialect(doc, preferred);
    }

    [Fact]
    public void DetectCsvDialect_PreferredDelimiterWins_HeaderDetected()
    {
        // The caller's delimiter is used as given; the header flag follows the sample.
        var d = DetectDialect("name;qty\nbolt;15\nnut;25\n", ';');
        Assert.NotNull(d);
        Assert.Equal(';', d.Delimiter);
        Assert.Equal('"', d.Quote);
        Assert.True(d.HasHeader);
        var plain = DetectDialect("just some text\n", '|');
        Assert.Equal('|', plain!.Delimiter);
        Assert.False(plain.HasHeader);
    }

    [Fact]
    public void DetectCsvDialect_NoPreference_DetectsOrReturnsNull()
    {
        var d = DetectDialect("a\tb\tc\n1\t2\t3\n4\t5\t6\n", null);
        Assert.Equal('\t', d!.Delimiter);
        Assert.True(d.HasHeader);
        Assert.Null(DetectDialect("hello world\nsecond line\n", null));
    }
}
