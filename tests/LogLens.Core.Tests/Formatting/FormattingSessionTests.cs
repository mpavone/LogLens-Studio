using System.Diagnostics;
using System.Text;
using LogLens.Core.Documents;
using LogLens.Core.Formatting;
using LogLens.Core.Tests.TestSupport;

namespace LogLens.Core.Tests.Formatting;

[Collection("CacheDirEnv")]
public sealed class FormattingSessionTests : IDisposable
{
    private const long MiB = 1024 * 1024;
    private static readonly LogDocumentOptions Monitored = new() { MonitorChanges = true, PollInterval = TimeSpan.FromMilliseconds(50) };
    private static readonly FormatDetection Json = new(DocumentFormat.Json);
    private static readonly FormatDetection JsonLines = new(DocumentFormat.JsonLines);

    private readonly TempFolder _cache = new();
    private readonly TempFolder _sources = new();
    private readonly string? _previousCacheDir;

    public FormattingSessionTests()
    {
        _previousCacheDir = Environment.GetEnvironmentVariable(CacheDirectory.EnvironmentVariable);
        Environment.SetEnvironmentVariable(CacheDirectory.EnvironmentVariable, _cache.Path);
        FormattedCopyCache.Clear();
    }

    public void Dispose()
    {
        FormattedCopyCache.Clear();
        Environment.SetEnvironmentVariable(CacheDirectory.EnvironmentVariable, _previousCacheDir);
        _sources.Dispose();
        _cache.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string DataPath(string name) => Path.Combine(AppContext.BaseDirectory, "Formatting", "Data", name);

    /// <summary>Plenty of free space, whatever the real disk has.</summary>
    private static long Plenty(string _) => 1L << 50;

    private static FormattingSession Start(LogDocument source, FormatDetection format, FormattingLimits? limits = null,
        Func<string, bool, FormattedCopyWriter>? createWriter = null, int indent = 2,
        Func<IStreamFormatter>? createFormatter = null) =>
        FormattingSession.Start(source, format, new FormatOptions(indent), limits ?? new FormattingLimits(), Plenty, createWriter,
            createFormatter);

    private string[] CacheFiles() => Directory.GetFiles(_cache.Path);

    /// <summary>One line of JSON (an array of objects) of at least <paramref name="bytes"/> bytes.</summary>
    private string WriteBigJson(string name, long bytes)
    {
        string path = Path.Combine(_sources.Path, name);
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        stream.WriteByte((byte)'[');
        var item = new StringBuilder();
        long objects = 0;
        while (stream.Length < bytes)
        {
            item.Clear();
            for (int i = 0; i < 1000; i++, objects++)
            {
                if (objects > 0) item.Append(',');
                item.Append("{\"id\":").Append(objects).Append(",\"name\":\"item ").Append(objects).Append("\",\"ok\":true}");
            }
            stream.Write(Encoding.UTF8.GetBytes(item.ToString()));
        }
        stream.WriteByte((byte)']');
        return path;
    }

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    [Fact]
    public async Task Start_FirstScreenFast()
    {
        string path = WriteBigJson("huge.json", 200 * MiB);
        try
        {
            using var source = LogDocument.Open(path, Monitored);
            var clock = Stopwatch.StartNew();
            await using var session = Start(source, Json);
            long startMs = clock.ElapsedMilliseconds;
            await Poll.UntilAsync(() => session.Copy.LineCount >= 50, "50 formatted lines");
            long firstScreenMs = clock.ElapsedMilliseconds;
            TestContext.Current.TestOutputHelper?.WriteLine($"Start {startMs} ms, 50 lines after {firstScreenMs} ms");

            Assert.True(startMs <= TimeBudget.Ms(50), $"Start took {startMs} ms");
            Assert.True(firstScreenMs <= TimeBudget.Ms(200), $"50 lines after {firstScreenMs} ms");
            Assert.Equal("[", session.Copy.GetLine(0).Text);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task Completes_And_CopyMatchesFormatter(int indent)
    {
        string path = _sources.WriteBytes("canonical.json", File.ReadAllBytes(DataPath("canonical.json")));
        using var source = LogDocument.Open(path, Monitored);
        await using var session = Start(source, Json, indent: indent);

        await session.Completion;

        Assert.True(session.IsComplete);
        Assert.Null(session.StopReason);
        Assert.Equal(1.0, session.Progress);
        Assert.Empty(session.Errors);
        Assert.False(session.HasComments);
        Assert.Null(session.Records);
        Assert.StartsWith(_cache.Path, session.Copy.Path, StringComparison.Ordinal);
        Assert.Equal(File.ReadAllText(DataPath($"canonical.indent{indent}.txt")), ReadShared(session.Copy.Path));
        string[] expected = File.ReadAllText(DataPath($"canonical.indent{indent}.txt")).Split('\n')[..^1];
        await Poll.UntilAsync(() => session.Copy.LineCount == expected.Length, "the copy document to show every line");
        Assert.Equal(expected[^1], session.Copy.GetLine(expected.Length - 1).Text);
    }

    [Fact]
    public async Task Json_WithComment_HasComments()
    {
        string path = _sources.Write("c.json", "{ // note\n\"a\": 1 }");
        using var source = LogDocument.Open(path, Monitored);
        await using var session = Start(source, Json);
        await session.Completion;
        Assert.True(session.HasComments);
    }

    [Fact]
    public async Task Xml_Completes()
    {
        string path = _sources.Write("a.xml", "<a><b>x</b></a>");
        using var source = LogDocument.Open(path, Monitored);
        await using var session = Start(source, new FormatDetection(DocumentFormat.Xml));
        await session.Completion;
        Assert.True(session.IsComplete);
        Assert.Equal("<a>\n  <b>x</b>\n</a>\n", ReadShared(session.Copy.Path));
    }

    [Fact]
    public void UnsupportedFormat_Throws()
    {
        string path = _sources.Write("a.csv", "a,b\n1,2\n");
        using var source = LogDocument.Open(path, Monitored);
        Assert.Throws<NotSupportedException>(() => Start(source, new FormatDetection(DocumentFormat.Csv, ',')));
        Assert.Empty(CacheFiles());
    }

    [Fact]
    public void InsufficientSpace_Refused()
    {
        string path = _sources.Write("a.json", "[1,2,3]");
        using var source = LogDocument.Open(path, Monitored);

        var ex = Assert.Throws<InsufficientSpaceException>(() => Start(source, Json, new FormattingLimits(MaxTempBytes: 1)));

        Assert.Equal(21, ex.NeededBytes);
        Assert.Equal(1, ex.LimitBytes);
        Assert.True(ex.IsOverLimit);
        Assert.Equal("Formatted view needs about 21 B, more than the 1 B limit set in settings", ex.Message);
        Assert.Empty(CacheFiles());
    }

    [Fact]
    public void InsufficientSpace_FreeSpaceBelowMargin_RefusedWithNumbers()
    {
        string path = _sources.Write("a.json", "[1,2,3]");
        using var source = LogDocument.Open(path, Monitored);

        var ex = Assert.Throws<InsufficientSpaceException>(() => FormattingSession.Start(source, Json, new FormatOptions(),
            new FormattingLimits(), _ => (1L << 30) + 20));

        Assert.Equal(21, ex.NeededBytes);
        Assert.Equal((1L << 30) + 20, ex.AvailableBytes);
        Assert.Equal("Not enough disk space for the formatted view: needs about 21 B, 1.0 GB free", ex.Message);
        Assert.False(ex.IsOverLimit);
        Assert.Empty(CacheFiles());
    }

    [Fact]
    public async Task FreeSpaceJustEnough_Starts()
    {
        string path = _sources.Write("a.json", "[1,2,3]");
        using var source = LogDocument.Open(path, Monitored);
        await using var session = FormattingSession.Start(source, Json, new FormatOptions(),
            new FormattingLimits(MaxTempBytes: 21), _ => (1L << 30) + 21);
        await session.Completion;
        Assert.True(session.IsComplete);
    }

    [Fact]
    public async Task DiskFull_StopsKeepsCopy()
    {
        string path = WriteBigJson("big.json", 8 * MiB);
        using var source = LogDocument.Open(path, Monitored);
        int enospc = OperatingSystem.IsWindows() ? unchecked((int)0x80070070) : 28;
        FormattedCopyWriter CreateWriter(string copy, bool track) => new(
            () => new FailingStream(new FileStream(copy, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete),
                MiB, () => new IOException("No space left on device", enospc)),
            () => new FileStream(copy + ".depth", FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete),
            () => new FileStream(copy + ".offsets", FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete),
            track, copy + ".offsets");
        await using var session = Start(source, Json, createWriter: CreateWriter);

        await session.Completion;

        Assert.Equal("disk full", session.StopReason);
        Assert.False(session.IsComplete);
        Assert.True(File.Exists(session.Copy.Path));
        await Poll.UntilAsync(() => session.Copy.LineCount > 1000, "the copy so far to be readable");
        Assert.Equal("[", session.Copy.GetLine(0).Text);
    }

    [Fact]
    public async Task OtherIoError_StopsWithMessage()
    {
        string path = WriteBigJson("big.json", 4 * MiB);
        using var source = LogDocument.Open(path, Monitored);
        FormattedCopyWriter CreateWriter(string copy, bool track) => new(
            () => new FailingStream(new FileStream(copy, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete),
                256 * 1024, () => new IOException("device gone")),
            () => new FileStream(copy + ".depth", FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete),
            () => new FileStream(copy + ".offsets", FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete),
            track, copy + ".offsets");
        await using var session = Start(source, Json, createWriter: CreateWriter);

        await session.Completion;

        Assert.Equal("I/O error: device gone", session.StopReason);
        Assert.True(File.Exists(session.Copy.Path));
    }

    [Fact]
    public async Task UnexpectedException_FaultsCompletion()
    {
        string path = _sources.Write("a.json", "[1,2,3]");
        using var source = LogDocument.Open(path, Monitored);
        var session = Start(source, Json, createFormatter: () => new ThrowingFormatter());

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => session.Completion);
        Assert.Equal("a formatter bug", ex.Message);
        Assert.Null(session.StopReason);
        Assert.False(session.IsComplete);
        await session.DisposeAsync();   // never throws
        Assert.Empty(CacheFiles());
    }

    [Fact]
    public async Task ThrowingHandler_DoesNotStopFormatting()
    {
        string path = WriteBigJson("big.json", 4 * MiB);
        using var source = LogDocument.Open(path, Monitored);
        await using var session = Start(source, Json);
        int calls = 0;
        session.Changed += (_, _) => throw new InvalidOperationException("a handler bug");
        session.Changed += (_, _) => Interlocked.Increment(ref calls);

        await session.Completion;

        Assert.True(session.IsComplete);
        Assert.True(Volatile.Read(ref calls) > 0, "the handler after the throwing one still runs");
    }

    [Theory]
    [InlineData(unchecked((int)0x80070070), true)]   // ERROR_DISK_FULL as an HRESULT
    [InlineData(unchecked((int)0x80070027), true)]   // ERROR_HANDLE_DISK_FULL as an HRESULT
    [InlineData(unchecked((int)0x80070005), false)]  // access denied
    [InlineData(unchecked((int)0x80131620), false)]  // COR_E_IO, a plain IOException
    public void DiskFull_Recognised_HResults(int hresult, bool expected) =>
        Assert.Equal(expected, FormattingSession.IsDiskFull(new IOException("x", hresult)));

    [Fact]
    public void DiskFull_Recognised_PlatformCodes()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.True(FormattingSession.IsDiskFull(new IOException("x", 0x70)));
            Assert.True(FormattingSession.IsDiskFull(new IOException("x", 0x27)));
        }
        else
        {
            Assert.True(FormattingSession.IsDiskFull(new IOException("x", 28)));    // ENOSPC, as .NET reports it (raw errno)
            Assert.False(FormattingSession.IsDiskFull(new IOException("x", 0x70)));  // errno 112 is not disk full
        }
        Assert.False(FormattingSession.IsDiskFull(new IOException("x", 5)));
    }

    [Fact]
    public async Task Dispose_WhileRunning_DeletesFiles()
    {
        string path = WriteBigJson("big.json", 64 * MiB);
        using var source = LogDocument.Open(path, Monitored);
        var session = Start(source, Json);
        string copy = session.Copy.Path;
        await Poll.UntilAsync(() => File.Exists(copy) && new FileInfo(copy).Length > 0, "formatting to start");
        Assert.False(session.IsComplete);

        await session.DisposeAsync();
        await session.DisposeAsync();   // idempotent

        Assert.False(File.Exists(copy));
        Assert.False(File.Exists(copy + ".depth"));
        Assert.False(File.Exists(copy + ".offsets"));
        Assert.Empty(CacheFiles());
        await session.Completion;       // cancelled sessions complete without throwing
    }

    [Fact]
    public async Task JsonSourceChanged_MarkedStale()
    {
        string path = _sources.Write("a.json", "{\"a\": 1}\n");
        using var source = LogDocument.Open(path, Monitored);
        await using var session = Start(source, Json);
        await session.Completion;
        Assert.False(session.IsStale);
        int changed = 0;
        session.Changed += (_, _) => Interlocked.Increment(ref changed);

        File.AppendAllText(path, "\n\n");

        await Poll.UntilAsync(() => session.IsStale, "IsStale after the source grew");
        await Poll.UntilAsync(() => Volatile.Read(ref changed) > 0, "Changed after the source grew");
    }

    [Fact]
    public async Task JsonLines_FormatsAndFollows()
    {
        string path = _sources.Write("a.jsonl", "{\"a\":1}\n{\"b\":2}\n");
        using var source = LogDocument.Open(path, Monitored);
        await using var session = Start(source, JsonLines);
        await Poll.UntilAsync(() => session.IsComplete, "the first pass");
        Assert.NotNull(session.Records);
        Assert.Equal(2, session.Records!.Count);

        File.AppendAllText(path, "{\"c\":3}\n");

        await Poll.UntilAsync(() => session.Records!.Count == 3, "the appended record");
        await Poll.UntilAsync(() => ReadShared(session.Copy.Path).Contains("\"c\": 3", StringComparison.Ordinal), "the appended record in the copy");
        Assert.False(session.IsStale);
        Assert.False(session.Completion.IsCompleted);
    }

    [Fact]
    public async Task JsonLines_Rotation_RestartsCopy()
    {
        string path = _sources.Write("a.jsonl", "{\"old\":1}\n{\"old\":2}\n");
        using var source = LogDocument.Open(path, Monitored);
        source.Follow = true;
        await using var session = Start(source, JsonLines);
        await Poll.UntilAsync(() => session.IsComplete, "the first pass");
        LogDocument oldCopy = session.Copy;
        string oldPath = oldCopy.Path;
        int changed = 0;
        session.Changed += (_, _) => Interlocked.Increment(ref changed);

        File.Move(path, path + ".1");
        File.WriteAllText(path, "{\"new\":1}\n");

        await Poll.UntilAsync(() => session.Copy.Path != oldPath, "a new copy");
        await Poll.UntilAsync(() => ReadShared(session.Copy.Path).Contains("\"new\": 1", StringComparison.Ordinal), "the new content");
        Assert.DoesNotContain("old", ReadShared(session.Copy.Path), StringComparison.Ordinal);
        Assert.True(Volatile.Read(ref changed) > 0);
        await Poll.UntilAsync(() => !File.Exists(oldPath) && !File.Exists(oldPath + ".depth") && !File.Exists(oldPath + ".offsets") && !File.Exists(oldPath + ".offsets"), "the old copy deleted");
        await Poll.UntilAsync(() => session.Records!.Count == 1, "the new record map");
        Assert.Equal(3, CacheFiles().Length);
    }

    [Fact]
    public async Task JsonLines_KeepForReuse_DeletesCopy()
    {
        string path = _sources.Write("a.jsonl", "{\"a\":1}\n");
        using var source = LogDocument.Open(path, Monitored);
        var session = Start(source, JsonLines);
        await Poll.UntilAsync(() => session.IsComplete, "the first pass");

        await session.DisposeAsync(keepForReuse: true);

        Assert.Empty(CacheFiles());
    }

    [Fact]
    public void RemoveStaleCopies_RemovesOld()
    {
        string old = CacheDirectory.NewCopyPath();
        string fresh = CacheDirectory.NewCopyPath();
        File.WriteAllText(old, "x");
        File.WriteAllText(old + ".depth", "x");
        File.WriteAllText(old + ".offsets", "x");
        File.WriteAllText(fresh, "x");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddHours(-25));
        File.SetLastWriteTimeUtc(old + ".depth", DateTime.UtcNow.AddHours(-25));
        File.SetLastWriteTimeUtc(old + ".offsets", DateTime.UtcNow.AddHours(-25));

        FormattingSession.RemoveStaleCopies();

        Assert.False(File.Exists(old));
        Assert.False(File.Exists(old + ".depth"));
        Assert.False(File.Exists(old + ".offsets"));
        Assert.True(File.Exists(fresh));
    }

    [Fact]
    public async Task Reuse_SameSource_NoReformat()
    {
        string path = _sources.Write("c.json", "{ // note\n\"a\": 1 }");
        using var source = LogDocument.Open(path, Monitored);
        var first = Start(source, Json);
        await first.Completion;
        string copy = first.Copy.Path;
        await first.DisposeAsync(keepForReuse: true);
        Assert.True(File.Exists(copy));
        Assert.True(File.Exists(copy + ".depth"));
        Assert.True(File.Exists(copy + ".offsets"));

        await using var second = Start(source, Json);
        Assert.Equal(first.Positions.ExactSourceOffsetOf(1), second.Positions.ExactSourceOffsetOf(1));

        Assert.True(second.IsComplete);
        Assert.True(second.Completion.IsCompletedSuccessfully);
        Assert.Equal(copy, second.Copy.Path);
        Assert.True(second.HasComments);
        Assert.Equal(1.0, second.Progress);
        Assert.Same(first.Positions, second.Positions);
        await Poll.UntilAsync(() => second.Copy.LineCount >= 3, "the reused copy to be indexed");
        Assert.Equal("{", second.Copy.GetLine(0).Text);
    }

    [Fact]
    public async Task JsonLines_ManyErrors_CountExact_ListCapped()
    {
        string path = _sources.Write("e.jsonl", string.Concat(Enumerable.Range(0, 2000).Select(i => i % 3 == 0 ? $"{{\"i\":{i}}}\n" : "{bad\n")));
        using var source = LogDocument.Open(path, Monitored);
        await using var session = Start(source, JsonLines);
        await Poll.UntilAsync(() => session.IsComplete, "the first pass");

        Assert.Equal(1333, session.ErrorCount);
        Assert.Equal(FormattedCopyWriter.KeptErrors, session.Errors.Count);
        Assert.Equal(1, session.Errors[0].SourceLine);
    }

    [Fact]
    public async Task Reuse_KeepsTheErrorCount()
    {
        string path = _sources.Write("e.json", "{\"a\":[1,2],\"b\":}");
        using var source = LogDocument.Open(path, Monitored);
        var first = Start(source, Json);
        await first.Completion;
        Assert.Equal(1, first.ErrorCount);
        await first.DisposeAsync(keepForReuse: true);

        await using var second = Start(source, Json);
        Assert.True(second.IsComplete);
        Assert.Equal(first.Copy.Path, second.Copy.Path);
        Assert.Equal(1, second.ErrorCount);
        Assert.Single(second.Errors);
    }

    [Fact]
    public async Task DiscardKeptCopy_DeletesTheSourcesCopyOnly()
    {
        string a = _sources.Write("a.json", "[1]");
        string b = _sources.Write("b.json", "[2]");
        using var sourceA = LogDocument.Open(a, Monitored);
        using var sourceB = LogDocument.Open(b, Monitored);
        var first = Start(sourceA, Json);
        var second = Start(sourceB, Json);
        await Task.WhenAll(first.Completion, second.Completion);
        string copyA = first.Copy.Path, copyB = second.Copy.Path;
        await first.DisposeAsync(keepForReuse: true);
        await second.DisposeAsync(keepForReuse: true);

        FormattingSession.DiscardKeptCopy(a);
        Assert.False(File.Exists(copyA));
        Assert.False(File.Exists(copyA + ".depth"));
        Assert.False(File.Exists(copyA + ".offsets"));
        Assert.True(File.Exists(copyB));

        await using var again = Start(sourceA, Json);   // formats again
        await again.Completion;
        Assert.NotEqual(copyA, again.Copy.Path);
    }

    [Fact]
    public async Task DiscardKeptCopies_DeletesEveryKeptCopy()
    {
        string a = _sources.Write("a.json", "[1]");
        string b = _sources.Write("b.json", "[2]");
        using var sourceA = LogDocument.Open(a, Monitored);
        using var sourceB = LogDocument.Open(b, Monitored);
        var first = Start(sourceA, Json);
        var second = Start(sourceB, Json);
        await Task.WhenAll(first.Completion, second.Completion);
        string copyA = first.Copy.Path, copyB = second.Copy.Path;
        await first.DisposeAsync(keepForReuse: true);
        await second.DisposeAsync(keepForReuse: true);

        FormattingSession.DiscardKeptCopies();
        Assert.Empty(CacheFiles());
        Assert.False(File.Exists(copyA));
        Assert.False(File.Exists(copyB));
    }

    [Fact]
    public async Task Reuse_OtherIndent_Reformats()
    {
        string path = _sources.Write("a.json", "{\"a\":1}");
        using var source = LogDocument.Open(path, Monitored);
        var first = Start(source, Json);
        await first.Completion;
        string copy = first.Copy.Path;
        await first.DisposeAsync(keepForReuse: true);

        await using var second = Start(source, Json, indent: 4);
        await second.Completion;

        Assert.NotEqual(copy, second.Copy.Path);
        Assert.Equal("{\n    \"a\": 1\n}\n", ReadShared(second.Copy.Path));
    }

    [Fact]
    public async Task Reuse_CachedFilesGone_Reformats()
    {
        string path = _sources.Write("a.json", "{\"a\":1}");
        using var source = LogDocument.Open(path, Monitored);
        var first = Start(source, Json);
        await first.Completion;
        string copy = first.Copy.Path;
        await first.DisposeAsync(keepForReuse: true);
        File.Delete(copy);

        await using var second = Start(source, Json);
        await second.Completion;

        Assert.NotEqual(copy, second.Copy.Path);
        Assert.False(File.Exists(copy + ".depth"));
        Assert.Equal("{\n  \"a\": 1\n}\n", ReadShared(second.Copy.Path));
    }

    [Fact]
    public async Task Reuse_SourceChanged_Reformats()
    {
        string path = _sources.Write("a.json", "{\"a\":1}");
        using var source = LogDocument.Open(path, Monitored);
        var first = Start(source, Json);
        await first.Completion;
        string copy = first.Copy.Path;
        await first.DisposeAsync(keepForReuse: true);

        File.AppendAllText(path, "\n");
        await Poll.UntilAsync(() => source.ByteLength == 8, "the source document to see the append");
        await using var second = Start(source, Json);
        await second.Completion;

        Assert.NotEqual(copy, second.Copy.Path);
        Assert.False(File.Exists(copy));
        Assert.False(File.Exists(copy + ".depth"));
        Assert.Equal("{\n  \"a\": 1\n}\n", ReadShared(second.Copy.Path));
    }

    [Fact]
    public async Task Reuse_DocumentBehindDisk_NotCached()
    {
        string path = _sources.Write("a.json", "{\"a\":1}");
        using var source = LogDocument.Open(path, new LogDocumentOptions { MonitorChanges = false });
        await source.WaitForIndexAsync(Ct);   // indexing reads the length once more; after it nothing updates it
        File.AppendAllText(path, "\n");       // on disk 8 bytes, the document still shows 7
        Assert.Equal(7, source.ByteLength);
        var first = Start(source, Json);
        await first.Completion;
        Assert.True(first.IsComplete);
        string copy = first.Copy.Path;

        await first.DisposeAsync(keepForReuse: true);

        Assert.False(File.Exists(copy));
        Assert.Empty(CacheFiles());
        await using var second = Start(source, Json);
        Assert.NotEqual(copy, second.Copy.Path);
    }

    [Fact]
    public async Task Reuse_CachedButDocumentBehindDisk_Reformats()
    {
        string path = _sources.Write("a.json", "{\"a\":1}");
        DateTime written = File.GetLastWriteTimeUtc(path);
        using var current = LogDocument.Open(path, Monitored);
        var first = Start(current, Json);
        await first.Completion;
        string copy = first.Copy.Path;
        await first.DisposeAsync(keepForReuse: true);
        Assert.True(File.Exists(copy));

        File.WriteAllText(path, "{\"a\":12}");
        using var lagging = LogDocument.Open(path, new LogDocumentOptions { MonitorChanges = false });
        await lagging.WaitForIndexAsync(Ct);
        File.WriteAllText(path, "{\"a\":1}");
        Assert.Equal(8, lagging.ByteLength);
        File.SetLastWriteTimeUtc(path, written);   // the disk matches the cached key again; the document does not

        await using var second = Start(lagging, Json);
        await second.Completion;

        Assert.NotEqual(copy, second.Copy.Path);
    }

    [Fact]
    public async Task KeepForReuse_Incomplete_Deletes()
    {
        string path = WriteBigJson("big.json", 64 * MiB);
        using var source = LogDocument.Open(path, Monitored);
        var session = Start(source, Json);
        string copy = session.Copy.Path;

        await session.DisposeAsync(keepForReuse: true);

        Assert.False(File.Exists(copy));
        Assert.Empty(CacheFiles());
    }

    /// <summary>A formatter with a bug.</summary>
    private sealed class ThrowingFormatter : IStreamFormatter
    {
        public string FormatName => "JSON";

        public Task FormatAsync(ITextDocument source, IFormatSink sink, FormatOptions options, IProgress<double>? progress,
            CancellationToken ct) => Task.Run(() => throw new InvalidOperationException("a formatter bug"), ct);
    }

    /// <summary>Passes writes through until <paramref name="limit"/> bytes were written, then throws.</summary>
    private sealed class FailingStream(Stream inner, long limit, Func<Exception> failure) : Stream
    {
        private long _written;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (_written + buffer.Length > limit) throw failure();
            inner.Write(buffer);
            _written += buffer.Length;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
