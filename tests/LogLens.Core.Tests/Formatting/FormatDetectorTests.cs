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
        Assert.Equal(new FormatDetection(DocumentFormat.Csv, ',', true), Detect("a,b,c\n1,2,3\n4,5,6\n"));
        Assert.Equal(new FormatDetection(DocumentFormat.Csv, ';', true), Detect("a;b\n1;2\n"));
        Assert.Equal(new FormatDetection(DocumentFormat.Tsv, '\t', true), Detect("a\tb\n1\t2\n", "x.tsv"));
        var quoted = Detect("\"x,y\",z\n\"1\n2\",3\n");
        Assert.Equal(DocumentFormat.Csv, quoted.Format);
        Assert.Equal(',', quoted.Delimiter);
    }

    [Fact]
    public void Csv_NoHeader_WhenFirstRecordIsNumeric() =>
        Assert.False(Detect("1,2\n3,4\n5,6\n").HasHeader);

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
}
