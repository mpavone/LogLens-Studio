using System.Text;
using LogLens.Cli.Tests.TestSupport;

namespace LogLens.Cli.Tests;

public class StatsCommandTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("loglens-stats").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private string Make(string name, byte[] content)
    {
        var p = Path.Combine(_dir, name);
        File.WriteAllBytes(p, content);
        return p;
    }

    private string Make(string name, string content) => Make(name, new UTF8Encoding(false).GetBytes(content));

    private static string Value(string output, string key) =>
        output.Split('\n').First(l => l.StartsWith(key + ": ", StringComparison.Ordinal))[(key.Length + 2)..];

    [Fact]
    public void SingleFile_AllFieldsInOrder_NoHeader()
    {
        var f = Make("a.log", "ab\ncdef\ng\n");
        var r = CliRunner.Run("stats", f);
        Assert.Equal(0, r.Exit);
        var lines = r.Out.TrimEnd('\n').Split('\n');
        Assert.Equal($"File: {f}", lines[0]);
        Assert.Equal("Size: 10 bytes (10 B)", lines[1]);
        Assert.Equal("Lines: 3", lines[2]);
        Assert.Equal("Encoding: UTF-8", lines[3]);
        Assert.Equal("Line endings: LF", lines[4]);
        Assert.Equal("Longest line: 5 bytes (line 2)", lines[5]);
        Assert.Equal("Format: Text", lines[6]);
        Assert.Matches(@"^Indexing time: \d+ ms$", lines[7]);
        Assert.Equal(8, lines.Length);
    }

    [Fact]
    public void Stats_ShowsFormat()
    {
        Assert.Equal("JSON Lines", Value(CliRunner.Run("stats", Make("a.jsonl", "{\"a\":1}\n{\"b\":2}\n")).Out, "Format"));
        Assert.Equal("JSON", Value(CliRunner.Run("stats", Make("a.json", "{\"a\":[1,2]}")).Out, "Format"));
        Assert.Equal("CSV (;)", Value(CliRunner.Run("stats", Make("a.csv", "a;b;c\n1;2;3\n4;5;6\n")).Out, "Format"));
        Assert.Equal("TSV", Value(CliRunner.Run("stats", Make("a.tsv", "a\tb\n1\t2\n")).Out, "Format"));
    }

    [Fact]
    public void CrLfOnly()
    {
        var r = CliRunner.Run("stats", Make("a.log", "a\r\nb\r\n"));
        Assert.Equal("CRLF", Value(r.Out, "Line endings"));
    }

    [Fact]
    public void Mixed_ShowsCounts()
    {
        var r = CliRunner.Run("stats", Make("a.log", "a\nb\r\nc\r\nd"));
        Assert.Equal("mixed (1 LF, 2 CRLF)", Value(r.Out, "Line endings"));
    }

    [Fact]
    public void NoTerminators_None()
    {
        var r = CliRunner.Run("stats", Make("a.log", "abc"));
        Assert.Equal("none", Value(r.Out, "Line endings"));
        Assert.Equal("1", Value(r.Out, "Lines"));
    }

    [Fact]
    public void Utf16LeBom()
    {
        var r = CliRunner.Run("stats", Make("a.log", [0xFF, 0xFE, (byte)'a', 0, 10, 0, (byte)'b', 0, 10, 0]));
        Assert.Equal("UTF-16 LE", Value(r.Out, "Encoding"));
        Assert.Equal("LF", Value(r.Out, "Line endings"));
    }

    [Fact]
    public void Utf8Bom()
    {
        var r = CliRunner.Run("stats", Make("a.log", [0xEF, 0xBB, 0xBF, (byte)'a', 10]));
        Assert.Equal("UTF-8 (BOM)", Value(r.Out, "Encoding"));
    }

    [Fact]
    public void Latin1_ShowsCodePageName()
    {
        // 0xE9 alone is invalid UTF-8, so the fallback code page (Windows-1252) is used.
        var r = CliRunner.Run("stats", Make("a.log", [(byte)'c', (byte)'a', (byte)'f', 0xE9, 10]));
        Assert.Equal("windows-1252", Value(r.Out, "Encoding"));
    }

    [Fact]
    public void LongestLine_PartialLastLine()
    {
        var r = CliRunner.Run("stats", Make("a.log", "a\nbb\nccccccc"));
        Assert.Equal("7 bytes (line 3)", Value(r.Out, "Longest line"));
    }

    [Fact]
    public void TwoFiles_HeadersAndBlankLine()
    {
        var a = Make("a.log", "x\n");
        var b = Make("b.log", "y\nz\n");
        var r = CliRunner.Run("stats", a, b);
        Assert.Equal(0, r.Exit);
        Assert.StartsWith($"==> {a} <==\nFile: {a}\n", r.Out);
        Assert.Contains($"\n\n==> {b} <==\nFile: {b}\n", r.Out);
        Assert.DoesNotContain("\n\n\n", r.Out);
    }

    [Fact]
    public void Size_HumanFormat()
    {
        var r = CliRunner.Run("stats", Make("big.log", new byte[1_234_567]));
        Assert.Equal("1234567 bytes (1.2 MB)", Value(r.Out, "Size"));
    }

    [Fact]
    public void MissingFile_ErrorContinues_Exit2()
    {
        var a = Make("a.log", "x\n");
        var r = CliRunner.Run("stats", Path.Combine(_dir, "nope.log"), a);
        Assert.Equal(2, r.Exit);
        Assert.Contains("nope.log: No such file or directory", r.Err);
        Assert.Contains($"File: {a}", r.Out);
    }

    [Fact]
    public void EmptyFile_LongestLineNone()
    {
        var r = CliRunner.Run("stats", Make("empty.log", ""));
        Assert.Equal(0, r.Exit);
        Assert.Equal("none", Value(r.Out, "Longest line"));
        Assert.Equal("0", Value(r.Out, "Lines"));
    }

    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(1023, "1023 B")]
    [InlineData(1024, "1.0 KB")]
    [InlineData(1048575, "1.0 MB")]        // 1023.999 KB rounds to 1024.0: next unit
    [InlineData(1048524, "1023.9 KB")]
    [InlineData(1073741823, "1.0 GB")]
    public void HumanSize_PromotesUnitWhenRoundedValueReaches1024(long bytes, string expected) =>
        Assert.Equal(expected, Commands.StatsCommand.HumanSize(bytes));
}
