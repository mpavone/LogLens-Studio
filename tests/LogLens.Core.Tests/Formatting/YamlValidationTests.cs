using System.Diagnostics;
using System.Text;
using LogLens.Core.Documents;
using LogLens.Core.Formatting;
using LogLens.Core.Tests.TestSupport;

namespace LogLens.Core.Tests.Formatting;

public sealed class YamlValidationTests
{
    private static readonly LogDocumentOptions Manual = new() { MonitorChanges = false };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string DataPath(string name) =>
        Path.Combine(AppContext.BaseDirectory, "Formatting", "Data", "yaml", name);

    private readonly record struct Result(long Count, IReadOnlyList<YamlError> Errors, bool Complete, string? Stop,
        double Progress);

    private static async Task<Result> Run(string text, Encoding? encoding = null)
    {
        using var file = TempFile.WithText(text, encoding);
        return await RunFile(file.Path);
    }

    private static async Task<Result> RunFile(string path)
    {
        using var doc = LogDocument.Open(path, Manual);
        using var validation = YamlValidation.Start(doc);
        await validation.Completion.WaitAsync(TimeSpan.FromMilliseconds(TimeBudget.Ms(30000)), Ct);
        return new Result(validation.ErrorCount, validation.Errors, validation.IsComplete, validation.StopReason,
            validation.Progress);
    }

    private const string TwoLines = "a: 1\n  b: 2\n";

    [Theory]
    [InlineData("k8s.yaml")]
    [InlineData("compose.yaml")]
    [InlineData("ci.yaml")]
    public async Task Valid_NoErrors_Complete(string name)
    {
        var r = await RunFile(DataPath(name));
        Assert.Equal(0, r.Count);
        Assert.True(r.Complete);
        Assert.Equal(1.0, r.Progress);
    }

    [Fact]
    public async Task Error_LineAndColumn()
    {
        var r = await Run(TwoLines);
        YamlError e = Assert.Single(r.Errors);
        Assert.Equal(1, r.Count);
        Assert.Equal(1, e.Line);
        Assert.Equal(3, e.Column);
        Assert.DoesNotContain("(Line:", e.Message);
    }

    [Fact]
    public async Task Error_InFirstDocument_LaterDocumentsStillChecked()
    {
        var r = await Run("a: [\n---\nb: 1\n---\nc: : :\n");
        Assert.Equal(2, r.Count);
        Assert.Equal(4, r.Errors[1].Line);
    }

    [Fact]
    public async Task Error_WithoutLaterDocument_StopsCleanly()
    {
        var r = await Run("a: b: c\nd: 1\n");
        Assert.Equal(1, r.Count);
        Assert.True(r.Complete);
    }

    [Fact]
    public async Task AliasBomb_IsNotExpanded()
    {
        var sb = new StringBuilder();
        sb.Append("a: &a [").Append(string.Join(", ", Enumerable.Repeat("\"lol\"", 9))).Append("]\n");
        for (int i = 1; i < 9; i++)
        {
            char prev = (char)('a' + i - 1), cur = (char)('a' + i);
            sb.Append(cur).Append(": &").Append(cur).Append(" [")
              .Append(string.Join(", ", Enumerable.Repeat("*" + prev, 9))).Append("]\n");
        }
        var sw = Stopwatch.StartNew();
        var r = await Run(sb.ToString());
        Assert.True(sw.ElapsedMilliseconds < TimeBudget.Ms(500), $"took {sw.ElapsedMilliseconds} ms");
        Assert.Equal(0, r.Count);
    }

    [Fact]
    public async Task Tags_AreNotResolved()
    {
        var r = await Run("x: !!python/object/apply:os.system [\"echo hi\"]\ny: !<tag:yaml.org,2002:int> 12\n");
        Assert.Equal(0, r.Count);
        Assert.True(r.Complete);
    }

    [Fact]
    public async Task Utf16_Source_ErrorLinesMatch()
    {
        var r = await Run(TwoLines, new UnicodeEncoding(false, true));
        YamlError e = Assert.Single(r.Errors);
        Assert.Equal(1, e.Line);
    }

    [Fact]
    public async Task LongLine_StopsWithReason()
    {
        string path = TempPath("yaml-long");
        try
        {
            using (var fs = File.Create(path))
            {
                byte[] chunk = new byte[1 << 20];
                Array.Fill(chunk, (byte)'x');
                fs.Write("k: "u8);
                for (int i = 0; i < 17; i++) fs.Write(chunk);
                fs.Write("\n"u8);
            }
            using var doc = LogDocument.Open(path, Manual);
            using var validation = YamlValidation.Start(doc);
            await validation.Completion.WaitAsync(TimeSpan.FromMilliseconds(TimeBudget.Ms(2000)), Ct);
            Assert.Equal("a line is longer than 16 MiB", validation.StopReason);
            Assert.False(validation.IsComplete);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task ManyErrors_KeepsFirstThousand_CountsAll()
    {
        var sb = new StringBuilder();
        for (int i = 0; i < 1500; i++) sb.Append("x: [\n---\n");
        var r = await Run(sb.ToString());
        Assert.Equal(1500, r.Count);
        Assert.Equal(YamlValidation.MaxKeptErrors, r.Errors.Count);
        Assert.True(r.Errors.Zip(r.Errors.Skip(1)).All(p => p.First.Line < p.Second.Line));
    }

    private static string TempPath(string prefix)
    {
        string path = Path.Combine(Path.GetTempPath(), "loglens-tests", prefix + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return path;
    }

    private static string WriteYaml(long bytes)
    {
        string path = TempPath("yaml-big");
        using var w = new StreamWriter(path, false, new UTF8Encoding(false), 1 << 20);
        long written = 0;
        for (long i = 0; written < bytes; i++)
        {
            string line = $"key{i}: value number {i} with some text\n";
            w.Write(line);
            written += line.Length;
        }
        return path;
    }

    [Fact]
    public async Task Dispose_CancelsPromptly()
    {
        string path = WriteYaml(200L * 1000 * 1000);
        try
        {
            using var doc = LogDocument.Open(path, Manual);
            var validation = YamlValidation.Start(doc);
            await Task.Delay(50, Ct);
            var sw = Stopwatch.StartNew();
            validation.Dispose();
            await validation.Completion.WaitAsync(TimeSpan.FromMilliseconds(TimeBudget.Ms(200)), Ct);
            Assert.True(sw.ElapsedMilliseconds < TimeBudget.Ms(200));
            Assert.False(validation.IsComplete);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Changed_IsRaised_WithProgress()
    {
        string path = WriteYaml(20L * 1000 * 1000);
        try
        {
            using var doc = LogDocument.Open(path, Manual);
            int raised = 0;
            double last = 0;
            using var validation = YamlValidation.Start(doc);
            validation.Changed += (s, _) => { Interlocked.Increment(ref raised); last = ((YamlValidation)s!).Progress; };
            await validation.Completion.WaitAsync(TimeSpan.FromMilliseconds(TimeBudget.Ms(60000)), Ct);
            Assert.True(raised >= 2, $"raised {raised}");
            Assert.Equal(1.0, last);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task ThrowingChangedHandler_DoesNotFaultOrStopValidation()
    {
        using var file = TempFile.WithText("a: [\n---\nb: 1\n---\nc: : :\n");
        using var doc = LogDocument.Open(file.Path, Manual);
        using var validation = YamlValidation.Start(doc);
        validation.Changed += (_, _) => throw new InvalidOperationException("subscriber bug");
        await validation.Completion.WaitAsync(TimeSpan.FromMilliseconds(TimeBudget.Ms(30000)), Ct);
        Assert.Equal(TaskStatus.RanToCompletion, validation.Completion.Status);
        Assert.True(validation.IsComplete);
        Assert.Equal(2, validation.ErrorCount);
    }

    [Fact]
    public async Task UnexpectedException_CompletesWithStopReason()
    {
        using var file = TempFile.WithText("a: 1\n");
        using var inner = LogDocument.Open(file.Path, Manual);
        var throwing = new RecordingDocument(inner)
        {
            ByteLengthOverride = () => throw new InvalidOperationException("boom"),
        };
        using var validation = YamlValidation.Start(throwing);
        await validation.Completion.WaitAsync(TimeSpan.FromMilliseconds(TimeBudget.Ms(30000)), Ct);
        Assert.Equal(TaskStatus.RanToCompletion, validation.Completion.Status);
        Assert.False(validation.IsComplete);
        Assert.Equal("the check failed unexpectedly", validation.StopReason);
    }
}
