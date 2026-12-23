using System.Diagnostics;
using System.Text;
using LogLens.Cli.Commands;
using LogLens.Cli.Tests.TestSupport;
using LogLens.Core.Documents;

namespace LogLens.Cli.Tests;

public class FormatCommandTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("loglens-format").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Make(string name, string content)
    {
        var p = Path.Combine(_dir, name);
        File.WriteAllText(p, content, new UTF8Encoding(false));
        return p;
    }

    [Fact]
    public void Format_Json_Indented()
    {
        var r = CliRunner.Run("format", Make("a.json", "{\"a\":[1,2]}"));
        Assert.Equal(0, r.Exit);
        Assert.Equal("{\n  \"a\": [\n    1,\n    2\n  ]\n}\n", r.Out);
        Assert.Equal("", r.Err);
    }

    [Fact]
    public void Format_Indent4()
    {
        var r = CliRunner.Run("format", Make("a.json", "{\"a\":[1]}"), "--indent", "4");
        Assert.Equal(0, r.Exit);
        Assert.Equal("{\n    \"a\": [\n        1\n    ]\n}\n", r.Out);
    }

    [Fact]
    public void Format_Indent3_IsUsageError()
    {
        var r = CliRunner.Run("format", Make("a.json", "{}"), "--indent", "3");
        Assert.Equal(2, r.Exit);
        Assert.Equal("", r.Out);
    }

    [Fact]
    public void Format_JsonLines_BlankLineBetweenRecords()
    {
        var r = CliRunner.Run("format", Make("a.jsonl", "{\"a\":1}\n{\"b\":2}\n"));
        Assert.Equal(0, r.Exit);
        Assert.Equal("{\n  \"a\": 1\n}\n\n{\n  \"b\": 2\n}\n", r.Out);
    }

    [Fact]
    public void Format_AsOverridesDetection()
    {
        var r = CliRunner.Run("format", Make("a.txt", "{\"a\":1}\n{\"b\":2}\n"), "--as", "jsonl");
        Assert.Equal(0, r.Exit);
        Assert.Equal("{\n  \"a\": 1\n}\n\n{\n  \"b\": 2\n}\n", r.Out);
    }

    [Fact]
    public void Format_Xml()
    {
        var r = CliRunner.Run("format", Make("a.xml", "<a><b>1</b><c/></a>"));
        Assert.Equal(0, r.Exit);
        Assert.Equal("<a>\n  <b>1</b>\n  <c/>\n</a>\n", r.Out);
    }

    [Fact]
    public void Format_Csv_AlignedColumns()
    {
        var r = CliRunner.Run("format", Make("a.csv", "name,age,city\nAlice,30,Paris\nBob,5,Rome\n"));
        Assert.Equal(0, r.Exit);
        Assert.Equal("name   age   city\nAlice  30    Paris\nBob    5     Rome\n", r.Out);
    }

    [Fact]
    public void Format_Csv_SemicolonDetected_QuotedLineBreakShown()
    {
        var r = CliRunner.Run("format", Make("a.csv", "a;b;c\n\"x\ny\";2;3\n4;5;6\n"));
        Assert.Equal(0, r.Exit);
        Assert.Equal("a     b     c\nx↵y   2     3\n4     5     6\n", r.Out);
    }

    [Fact]
    public void Format_Csv_WideCellPrintedWhole()
    {
        string wide = new('w', 50);
        var r = CliRunner.Run("format", Make("a.csv", $"a,b\n{wide},2\nx,y\n"));
        Assert.Equal(0, r.Exit);
        Assert.Contains($"{wide}  2", r.Out);
    }

    [Fact]
    public void Format_AsCsv_SemicolonFile_UsesDetectedDelimiter()
    {
        var r = CliRunner.Run("format", Make("a.txt", "a;b;c\nx;2;3\n4;5;6\n"), "--as", "csv");
        Assert.Equal(0, r.Exit);
        Assert.Equal("a     b     c\nx     2     3\n4     5     6\n", r.Out);
    }

    [Fact]
    public void Format_AsCsv_NotCsvLike_FallsBackToComma()
    {
        var r = CliRunner.Run("format", Make("a.txt", "a,b\n"), "--as", "csv");
        Assert.Equal(0, r.Exit);
        Assert.Equal("a     b\n", r.Out);
    }

    [Fact]
    public void Format_AsTsv_StaysTab()
    {
        var r = CliRunner.Run("format", Make("a.txt", "a;b\tc\nd;e\tf\n"), "--as", "tsv");
        Assert.Equal(0, r.Exit);
        Assert.Equal("a;b   c\nd;e   f\n", r.Out);
    }

    [Fact]
    public void Format_Csv_RecordOver16MiB_CutWithWarning_Exit3()
    {
        var path = Path.Combine(_dir, "big.csv");
        using (var w = new StreamWriter(path, false, new UTF8Encoding(false)))
        {
            w.Write("a,b\n1,2\nx,");
            w.Write(new string('w', 17 * 1024 * 1024));
            w.Write("\n3,4\n");
        }
        var output = new StringWriter();
        var r = CliRunner.RunWithOut(output, null, "format", path);
        Assert.Equal(3, r.Exit);
        Assert.Equal("CSV record at line 3 was longer than 16 MiB and was cut\n", r.Err);
        Assert.EndsWith("3     4\n", output.ToString());
    }

    [Fact]
    public void Format_Yaml_StopReason_Exit3()
    {
        var path = Path.Combine(_dir, "long.yaml");
        using (var w = new StreamWriter(path, false, new UTF8Encoding(false)))
        {
            w.Write("a: ");
            w.Write(new string('x', 17 * 1024 * 1024));
            w.Write('\n');
        }
        var r = CliRunner.RunWithOut(TextWriter.Null, null, "format", path);
        Assert.Equal(3, r.Exit);
        Assert.Equal("YAML: check stopped: a line is longer than 16 MiB\n", r.Err);
    }

    [Fact]
    public void Format_Yaml_UnclosedFlow_ErrorWithPosition_Exit3()
    {
        var r = CliRunner.Run("format", Make("a.yaml", "a: 1\nb: [1, 2\nc: 3\n"));
        Assert.Equal(3, r.Exit);
        Assert.Matches(@"^YAML error at line 3, column 1: .+\n$", r.Err);
    }

    [Fact]
    public void Format_Csv_LongCellInTheWidthSample_PrintedWhole_WidthCapped()
    {
        string longCell = new('x', 5000);
        var r = CliRunner.Run("format", Make("a.csv", $"a,b\n{longCell},1\nshort,2\n"));
        Assert.Equal(0, r.Exit);
        string[] lines = r.Out.Split('\n');
        Assert.Equal(longCell + "  1", lines[1]);   // whole, though the sample keeps only the start of a cell
        Assert.Equal("short" + new string(' ', 40 - 5) + "  2", lines[2]);   // the column is 40 wide at most
    }

    [Fact]
    public void Format_Tsv()
    {
        var r = CliRunner.Run("format", Make("a.tsv", "a\tb\nc\td\n"));
        Assert.Equal(0, r.Exit);
        Assert.Equal("a     b\nc     d\n", r.Out);
    }

    [Fact]
    public void Format_Yaml_ValidUnchanged_Exit0()
    {
        const string yaml = "a: 1\nb:\n  - x\n  -   y\n";
        var r = CliRunner.Run("format", Make("a.yaml", yaml));
        Assert.Equal(0, r.Exit);
        Assert.Equal(yaml, r.Out);
        Assert.Equal("", r.Err);
    }

    [Fact]
    public void Format_Yaml_Errors_Exit3_StderrPositions()
    {
        const string yaml = "a: 1\n  b: 2\nc: 3\n";
        var r = CliRunner.Run("format", Make("a.yaml", yaml));
        Assert.Equal(3, r.Exit);
        Assert.Equal(yaml, r.Out);
        Assert.Matches(@"^YAML error at line [1-9]\d*, column [1-9]\d*: .+", r.Err);
    }

    [Fact]
    public void Format_InvalidJson_Exit3_OutputStillProduced_StderrLine()
    {
        var r = CliRunner.Run("format", Make("a.json", "{\"a\" 1}\n"), "--as", "json");
        Assert.Equal(3, r.Exit);
        Assert.Contains("⚠ JSON error at line 1", r.Out);
        Assert.Matches(@"^JSON error at line 1: .+\n$", r.Err);
    }

    [Fact]
    public void Format_Line_Payload()
    {
        var r = CliRunner.Run("format", Make("a.log", "first\n2026-12-23 INFO started {\"x\":1}\n"), "--line", "2");
        Assert.Equal(0, r.Exit);
        Assert.Equal("{\n  \"x\": 1\n}\n", r.Out);
    }

    [Fact]
    public void Format_Line_NoPayload_Exit3()
    {
        var r = CliRunner.Run("format", Make("a.log", "hello\nworld\n"), "--line", "2");
        Assert.Equal(3, r.Exit);
        Assert.Equal("", r.Out);
        Assert.Equal("No JSON or XML found on line 2\n", r.Err);
    }

    [Fact]
    public void Format_Line_OutOfRange_Exit2()
    {
        var r = CliRunner.Run("format", Make("a.log", "hello\n"), "--line", "5");
        Assert.Equal(2, r.Exit);
        Assert.Contains("line 5", r.Err);
    }

    [Fact]
    public void Format_TextNoAs_Exit1()
    {
        var r = CliRunner.Run("format", Make("a.log", "hello\nworld\n"));
        Assert.Equal(1, r.Exit);
        Assert.Equal("", r.Out);
        Assert.Equal("No format detected; use --as json|jsonl|yaml|xml|csv|tsv\n", r.Err);
    }

    [Fact]
    public void Format_BrokenJson_NotDetected_JsonByExtension_Exit3WithPosition()
    {
        var r = CliRunner.Run("format", Make("bad.json", "{\"a\":1,\"b\":}"));
        Assert.Equal(3, r.Exit);
        Assert.Contains("⚠ JSON error at line 1", r.Out);
        Assert.Matches(@"^JSON error at line 1: .+\n$", r.Err);
    }

    [Theory]
    [InlineData("bad.jsonl")]
    [InlineData("bad.ndjson")]
    public void Format_BrokenJsonLines_NotDetected_JsonLinesByExtension_Exit3WithPosition(string name)
    {
        var r = CliRunner.Run("format", Make(name, "{\"a\":1}\n{bad\n{\"b\":2}\n"));
        Assert.Equal(3, r.Exit);
        Assert.Contains("\"b\": 2", r.Out);   // the records after the bad line are formatted too
        Assert.Matches(@"^JSON error at line 2: .+\n$", r.Err);
    }

    [Fact]
    public void Format_BrokenJson_UnknownExtension_Exit1()
    {
        var r = CliRunner.Run("format", Make("bad.txt", "{\"a\":1,\"b\":}"));
        Assert.Equal(1, r.Exit);
        Assert.Equal("", r.Out);
        Assert.Equal("No format detected; use --as json|jsonl|yaml|xml|csv|tsv\n", r.Err);
    }

    [Fact]
    public void Format_MissingFile_Exit2()
    {
        var path = Path.Combine(_dir, "nope.json");
        var r = CliRunner.Run("format", path);
        Assert.Equal(2, r.Exit);
        Assert.Equal($"loglens: {path}: No such file or directory\n", r.Err);
    }

    [Fact]
    public void Format_IgnoresDisabledSetting()
    {
        var config = Path.Combine(_dir, "config");
        Directory.CreateDirectory(Path.Combine(config, "loglens"));
        File.WriteAllText(Path.Combine(config, "loglens", "settings.json"), "{\"formattedView\":{\"enabled\":false}}");
        var old = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", config);
        try
        {
            var r = CliRunner.Run("format", Make("a.json", "{\"a\":1}"));
            Assert.Equal(0, r.Exit);
            Assert.Equal("{\n  \"a\": 1\n}\n", r.Out);
        }
        finally { Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", old); }
    }

    [Fact]
    public void Format_PipeClosed_InProcess_ExitsQuietly()
    {
        var sb = new StringBuilder("[");
        for (int i = 0; i < 50_000; i++) sb.Append(i == 0 ? "" : ",").Append("{\"i\":").Append(i).Append('}');
        var r = CliRunner.RunWithOut(new ClosedPipeWriter(), null, "format", Make("a.json", sb.Append(']').ToString()));
        Assert.Equal("", r.Err);
        Assert.Equal(0, r.Exit);
    }

    [Fact]
    [Trait("Category", "Process")]
    public async Task Format_PipeClosed_ExitsQuietly()
    {
        var path = Path.Combine(_dir, "big.json");
        await using (var w = new StreamWriter(path))
        {
            await w.WriteAsync("[".AsMemory(), Ct);
            for (int i = 0; i < 300_000; i++)
                await w.WriteAsync($"{(i == 0 ? "" : ",")}{{\"id\":{i},\"name\":\"item {i}\",\"tags\":[\"a\",\"b\"]}}".AsMemory(), Ct);
            await w.WriteAsync("]".AsMemory(), Ct);
        }

        using var p = LoglensProcess.Start(["format", path]);
        Assert.Equal("[", await p.StandardOutput.ReadLineAsync(Ct));
        p.StandardOutput.Close();

        Assert.Equal(0, await LoglensProcess.WaitForExitAsync(p, TimeSpan.FromSeconds(15), "format after the reader closed"));
        Assert.Equal("", await p.StandardError.ReadToEndAsync(Ct));
    }

    [Fact]
    public async Task Format_HugeSingleLine_BoundedMemory()
    {
        var path = Path.Combine(_dir, "huge.json");
        long items = 0;
        await using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
        {
            fs.WriteByte((byte)'[');
            var sb = new StringBuilder();
            while (fs.Length < 100L * 1024 * 1024)
            {
                sb.Clear();
                for (int k = 0; k < 2000; k++, items++)
                    sb.Append(items == 0 ? "" : ",").Append($"{{\"id\":{items},\"name\":\"item {items}\",\"tags\":[\"a\",\"b\"]}}");
                await fs.WriteAsync(Encoding.UTF8.GetBytes(sb.ToString()), Ct);
            }
            fs.WriteByte((byte)']');
        }

        // 1. In process: the first output comes before the formatter has read half of the source.
        var progress = new LastValue();
        var output = new FirstWriteProbe(progress);
        var console = new CliConsole(output, new StringWriter(), new StringReader(""), IsOutputRedirected: true, IsInputRedirected: false);
        int exit;
        using (var doc = LogDocument.Open(path, new LogDocumentOptions { MonitorChanges = false }))
            exit = await FormatCommand.FormatDocumentAsync(console, doc, path, "json", 2, null, progress, Ct);
        Assert.Equal(0, exit);
        Assert.True(output.Characters > 100L * 1024 * 1024, "the output holds the whole document");
        Assert.True(output.ProgressAtFirstWrite is >= 0 and < 0.5, $"first output at progress {output.ProgressAtFirstWrite}");

        // 2. As a process whose managed heap is capped at 128 MB (hex): it runs out of memory if it holds the line.
        using var p = LoglensProcess.Start(["format", path], new Dictionary<string, string> { ["DOTNET_GCHeapHardLimit"] = "8000000" });
        long bytes = 0;
        var buffer = new byte[1 << 16];
        int n;
        while ((n = await p.StandardOutput.BaseStream.ReadAsync(buffer, Ct)) > 0) bytes += n;
        Assert.Equal(0, await LoglensProcess.WaitForExitAsync(p, TimeSpan.FromSeconds(TimeBudget.Ms(30_000) / 1000.0), "format of 100 MB"));
        Assert.Equal("", await p.StandardError.ReadToEndAsync(Ct));
        Assert.True(bytes > 100L * 1024 * 1024);
    }

    private sealed class LastValue : IProgress<double>
    {
        public volatile float Value;
        public void Report(double value) => Value = (float)value;
    }

    private sealed class FirstWriteProbe(LastValue progress) : TextWriter
    {
        public double ProgressAtFirstWrite { get; private set; } = -1;
        public long Characters { get; private set; }
        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value) => Write(new[] { value });

        public override void Write(ReadOnlySpan<char> buffer)
        {
            if (ProgressAtFirstWrite < 0) ProgressAtFirstWrite = progress.Value;
            Characters += buffer.Length;
        }

        public override void Write(string? value) => Write(value.AsSpan());
    }
}
