using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Text.RegularExpressions;
using LogGen;
using LogLens.Core.Csv;
using LogLens.Core.Documents;
using LogLens.Core.Formatting;

namespace LogLens.Core.Tests;

public class LogGeneratorTests
{
    private static byte[] Generate(LogGenOptions options)
    {
        using var ms = new MemoryStream();
        long written = LogGenerator.Generate(options, ms);
        Assert.Equal(ms.Length, written);
        return ms.ToArray();
    }

    [Fact]
    public void SameSeed_GivesIdenticalBytes_DifferentSeed_DoesNot()
    {
        var a = Generate(new LogGenOptions { SizeBytes = 200_000, Seed = 7 });
        var b = Generate(new LogGenOptions { SizeBytes = 200_000, Seed = 7 });
        var c = Generate(new LogGenOptions { SizeBytes = 200_000, Seed = 8 });
        Assert.Equal(SHA256.HashData(a), SHA256.HashData(b));
        Assert.NotEqual(SHA256.HashData(a), SHA256.HashData(c));
    }

    [Fact]
    public void Output_ReachesSize_AndEndsWithMarkerLine()
    {
        var bytes = Generate(new LogGenOptions { SizeBytes = 100_000, Seed = 3 });
        Assert.InRange(bytes.Length, 100_000, 100_000 + 4096);
        var text = Encoding.UTF8.GetString(bytes);
        Assert.EndsWith(LogGenerator.EndMarker(3) + "\n", text);
        Assert.DoesNotContain('\r', text);
    }

    [Fact]
    public void Log4Net_HasHeaderLines_ErrorsWithStackTraces()
    {
        var text = Encoding.UTF8.GetString(Generate(new LogGenOptions { SizeBytes = 2_000_000, Seed = 1 }));
        var lines = text.Split('\n')[..^2]; // drop the marker and the empty tail
        var header = new Regex(@"^2026-12-09 \d\d:\d\d:\d\d,\d{3} \[\d+\] (DEBUG|INFO|WARN|ERROR) [A-Za-z.]+ - .+$");
        var headers = lines.Where(l => header.IsMatch(l)).ToList();
        int errors = headers.Count(l => l.Contains("] ERROR "));
        Assert.InRange(errors / (double)headers.Count, 0.03, 0.07);
        // Every non-header line belongs to a stack trace of 3–10 lines following an ERROR.
        int i = 0;
        while (i < lines.Length)
        {
            Assert.Matches(header, lines[i]);
            int j = i + 1;
            while (j < lines.Length && !header.IsMatch(lines[j])) j++;
            int trace = j - i - 1;
            if (lines[i].Contains("] ERROR ")) Assert.InRange(trace, 3, 10);
            else Assert.Equal(0, trace);
            i = j;
        }
        Assert.Contains(lines, l => l.StartsWith("   at ", StringComparison.Ordinal));
    }

    [Fact]
    public void Crlf_Utf16_Json_Variants()
    {
        var crlf = Encoding.UTF8.GetString(Generate(new LogGenOptions
            { SizeBytes = 50_000, LineEnding = LogLineEnding.Crlf, Format = LogFormat.Plain }));
        Assert.Equal(crlf.Count(c => c == '\n'), crlf.Split("\r\n").Length - 1);

        var utf16 = Generate(new LogGenOptions { SizeBytes = 50_000, Encoding = LogEncoding.Utf16LE });
        Assert.Equal(new byte[] { 0xFF, 0xFE }, utf16[..2]);
        Assert.EndsWith(LogGenerator.EndMarker(1) + "\n", Encoding.Unicode.GetString(utf16, 2, utf16.Length - 2));

        var json = Encoding.UTF8.GetString(Generate(new LogGenOptions { SizeBytes = 50_000, Format = LogFormat.Json }));
        foreach (var line in json.Split('\n')[..^2])
            Assert.Matches(@"^\{""time"":""2026-12-09T[^""]+"",""level"":""[A-Z]+"",.*\}$", line);
    }

    [Fact]
    public void LongLines_AddsOneMegabyteLineEvery100MB()
    {
        // Interval shrunk for the test: a long line each time the output crosses 2 MB, 4 MB, ...
        var bytes = Generate(new LogGenOptions { SizeBytes = 5_000_000, LongLines = true, LongLineInterval = 2_000_000 });
        var lengths = Encoding.UTF8.GetString(bytes).Split('\n').Select(l => l.Length).ToList();
        Assert.Equal(2, lengths.Count(n => n >= LogGenerator.LongLineLength));
        Assert.Equal(100L * 1024 * 1024, new LogGenOptions().LongLineInterval);
    }

    [Fact]
    public void JsonDoc_IsValidJson()
    {
        var bytes = Generate(new LogGenOptions { SizeBytes = 1_000_000, Format = LogFormat.JsonDoc });
        using var doc = JsonDocument.Parse(bytes);
        Assert.True(doc.RootElement.GetProperty("records").GetArrayLength() > 100);
        Assert.Contains((byte)'\n', bytes);
    }

    [Fact]
    public void JsonDocSingleLine_HasOneLine()
    {
        var bytes = Generate(new LogGenOptions { SizeBytes = 1_000_000, Format = LogFormat.JsonDoc, SingleLine = true });
        Assert.DoesNotContain((byte)'\n', bytes);
        using var doc = JsonDocument.Parse(bytes);
        Assert.True(doc.RootElement.GetProperty("records").GetArrayLength() > 100);
    }

    [Fact]
    public void Jsonl_EachLineParses()
    {
        var text = Encoding.UTF8.GetString(Generate(new LogGenOptions { SizeBytes = 1_000_000, Format = LogFormat.Jsonl }));
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.True(lines.Length > 100);
        foreach (var line in lines) using (JsonDocument.Parse(line)) { }
    }

    [Fact]
    public void XmlDoc_IsWellFormed()
    {
        var bytes = Generate(new LogGenOptions { SizeBytes = 1_000_000, Format = LogFormat.XmlDoc });
        using var reader = XmlReader.Create(new MemoryStream(bytes), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
        int records = 0;
        while (reader.Read())
            if (reader.NodeType == XmlNodeType.Element && reader.Name == "record") records++;
        Assert.True(records > 100);
    }

    private static async Task<(long Records, long Lines)> IndexCsvAsync(byte[] bytes, CsvDialect dialect)
    {
        string path = Path.Combine(Path.GetTempPath(), "loggen-csv-" + Guid.NewGuid().ToString("N") + ".csv");
        try
        {
            File.WriteAllBytes(path, bytes);
            using var doc = LogDocument.Open(path, new LogDocumentOptions { MonitorChanges = false });
            await doc.WaitForIndexAsync();
            using var index = CsvRecordIndex.Start(doc, dialect);
            await index.WaitForCompleteAsync(TestContext.Current.CancellationToken);
            for (long r = 0; r < index.RecordCount; r++) Assert.False(index.IsMalformed(r));
            return (index.RecordCount, doc.LineCount);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Csv_ParsesWithRecordIndex()
    {
        var bytes = Generate(new LogGenOptions { SizeBytes = 1_000_000, Format = LogFormat.Csv });
        string text = Encoding.UTF8.GetString(bytes);
        Assert.StartsWith("time,level,thread,logger,message\n", text);
        Assert.EndsWith(LogGenerator.EndMarker(1) + "\n", text);
        int events = Regex.Count(text, @"^\d{4}-\d\d-\d\d \d\d:", RegexOptions.Multiline);
        Assert.True(events > 100);

        var (records, lines) = await IndexCsvAsync(bytes, new CsvDialect(',', '"', true));
        Assert.Equal(events + 2, records); // header, events, end marker
        Assert.True(lines > records, "ERROR records span several lines");
        Assert.Contains("\n   at Contoso.", text);   // a stack trace inside a quoted message
        Assert.Contains("\"\"user", text);          // an escaped quote
    }

    [Fact]
    public async Task Csv_Semicolon()
    {
        var bytes = Generate(new LogGenOptions { SizeBytes = 500_000, Format = LogFormat.Csv, Delimiter = ';' });
        string text = Encoding.UTF8.GetString(bytes);
        Assert.StartsWith("time;level;thread;logger;message\n", text);
        int events = Regex.Count(text, @"^\d{4}-\d\d-\d\d \d\d:", RegexOptions.Multiline);
        var (records, _) = await IndexCsvAsync(bytes, new CsvDialect(';', '"', true));
        Assert.Equal(events + 2, records);
        Assert.Matches("(?m)^[^\"\n]*;INFO;[^\"\n]*;Processed batch \\d+ with \\d+ items$", text); // a plain message stays unquoted
    }

    [Fact]
    public async Task Csv_Utf16le()
    {
        var bytes = Generate(new LogGenOptions { SizeBytes = 500_000, Format = LogFormat.Csv, Encoding = LogEncoding.Utf16LE, LineEnding = LogLineEnding.Crlf });
        Assert.Equal(new byte[] { 0xFF, 0xFE }, bytes[..2]);
        string text = Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        int events = Regex.Count(text, @"^\d{4}-\d\d-\d\d \d\d:", RegexOptions.Multiline);
        var (records, _) = await IndexCsvAsync(bytes, new CsvDialect(',', '"', true));
        Assert.Equal(events + 2, records);
    }

    [Fact]
    public void Csv_TabDelimiter_Header()
    {
        var text = Encoding.UTF8.GetString(Generate(new LogGenOptions { SizeBytes = 10_000, Format = LogFormat.Csv, Delimiter = '\t' }));
        Assert.StartsWith("time\tlevel\tthread\tlogger\tmessage\n", text);
    }

    [Fact]
    public async Task Yaml_IsValidAndSized()
    {
        var opts = new LogGenOptions { SizeBytes = 1_000_000, Format = LogFormat.Yaml, Seed = 1 };
        var bytes = Generate(opts);
        Assert.InRange(bytes.Length, 1_000_000, 1_000_000 + 4096);
        Assert.Equal(SHA256.HashData(bytes), SHA256.HashData(Generate(opts)));
        string text = Encoding.UTF8.GetString(bytes);
        Assert.StartsWith("---\n", text);
        Assert.Contains("\ncontext:\n  ", text);
        Assert.Contains("\ntags: [", text);
        Assert.Contains("\nstack: |\n  ", text);
        Assert.Contains("\n# batch checkpoint ", text);

        string path = Path.Combine(Path.GetTempPath(), "loggen-yaml-" + Guid.NewGuid().ToString("N") + ".yaml");
        try
        {
            File.WriteAllBytes(path, bytes);
            using var doc = LogDocument.Open(path, new LogDocumentOptions { MonitorChanges = false });
            await doc.WaitForIndexAsync(TestContext.Current.CancellationToken);
            using var validation = YamlValidation.Start(doc);
            await validation.Completion.WaitAsync(TestContext.Current.CancellationToken);
            Assert.True(validation.IsComplete);
            Assert.Null(validation.StopReason);
            Assert.Equal(0, validation.ErrorCount);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("10MB", 10L * 1024 * 1024)]
    [InlineData("2GB", 2L * 1024 * 1024 * 1024)]
    [InlineData("512KB", 512L * 1024)]
    [InlineData("1.5GB", 3L * 512 * 1024 * 1024)]
    [InlineData("1234", 1234L)]
    public void ParseSize(string text, long expected) => Assert.Equal(expected, LogGenOptions.ParseSize(text));
}
