using System.Diagnostics;
using System.Text;
using LogLens.Cli.Tui;
using LogLens.Core.Documents;
using LogLens.Core.IO;
using Terminal.Gui.App;
using Terminal.Gui.Drivers;
using Terminal.Gui.Input;
using Terminal.Gui.Testing;

namespace LogLens.Benchmarks;

/// <summary>
/// Terminal viewer latencies (spec "Goals": first screen ≤ 200 ms from the open), run headless (Terminal.Gui ANSI driver
/// without a terminal, 80×24) with the real <see cref="ViewerModel"/> and <see cref="ViewerWindow"/>:
/// <c>dotnet run -c Release --project benchmarks/LogLens.Benchmarks -- tui [--sizes 1,10] [--startup &lt;loglens&gt;]</c>.
/// <list type="bullet">
/// <item><b>First screen</b>: from <see cref="LogDocument.Open"/> until all 23 log rows of the screen are drawn with text.</item>
/// <item><b>G while indexing</b>: after the first screen, <c>G</c> is injected while the index is NOT complete (the
/// premise, checked at the key press and recorded again when the screen is drawn); until the last screen of the file is
/// drawn (its last row holds the file's last line).</item>
/// <item><b>Jumps</b>: 100 random <c>go to line</c> on the indexed file, until the new top row is drawn.</item>
/// <item><b>Start-up</b> (with <c>--startup</c>): the real <c>loglens view</c> process under a pseudo-terminal
/// (<c>script -qec</c>): process start → first log line seen in the output, and → exit after <c>q</c>.</item>
/// </list>
/// Not measured here: Terminal.Gui initialisation (<c>app.Init</c>); the start-up figure covers it.
/// Files: LogGen (log4net, seed 1) in <c>LOGLENS_DATA_DIR</c>, warmed in the OS cache, deleted at the end.
/// </summary>
public static class TuiBenchmarks
{
    private const int Width = 80, Height = 24, LogRows = Height - 1;
    private const int Jumps = 100, WarmupJumps = 10, WarmupSeed = 7, MeasuredSeed = 13, StartupRuns = 10;
    private const string LastLineMarker = "END OF LOG";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public static int Run(string[] args)
    {
        int[] sizes = [1, 10];
        int i = Array.IndexOf(args, "--sizes");
        if (i >= 0 && i + 1 < args.Length) sizes = args[i + 1].Split(',').Select(int.Parse).ToArray();
        i = Array.IndexOf(args, "--startup");
        string? loglens = i >= 0 && i + 1 < args.Length ? Path.GetFullPath(args[i + 1]) : null;

        Console.WriteLine($"# TUI benchmarks (headless Terminal.Gui ANSI driver, {Width}×{Height}), {DateTime.Now:yyyy-MM-dd HH:mm}");
        Console.WriteLine($"# .NET {Environment.Version}, {Environment.ProcessorCount} logical CPUs, " +
                          $"GC server={System.Runtime.GCSettings.IsServerGC}, data {LogGen.DataDirectory.Resolve()}");

        using (var small = BenchmarkFile.Create(32L << 20))   // warm-up: JIT, Terminal.Gui, drawing, search code
        {
            FirstScreen(small.Path, 3, report: false, "");
            GEndWhileIndexing(small.Path, 3, report: false, "");
            Jumps_(small.Path, WarmupJumps, WarmupSeed, report: false);
        }

        foreach (int gib in sizes)
        {
            var gen = Stopwatch.StartNew();
            using var file = BenchmarkFile.Create((long)gib << 30);
            Console.WriteLine($"\n## {gib} GiB file: {file.Length:N0} bytes (generated and warmed in {gen.Elapsed.TotalSeconds:F0} s)");
            int runs = gib <= 1 ? 10 : 5;
            FirstScreen(file.Path, runs, report: true, "≤ 200 ms");
            GEndWhileIndexing(file.Path, runs, report: true, "≤ 200 ms");
            Jumps_(file.Path, WarmupJumps, WarmupSeed, report: false);
            Jumps_(file.Path, Jumps, MeasuredSeed, report: true);
            if (loglens is not null) Startup(loglens, file.Path, StartupRuns);
        }
        return 0;
    }

    /// <summary>A viewer on <paramref name="path"/>: the timer starts before the document is opened.</summary>
    private sealed class Viewer : IDisposable
    {
        private readonly IApplication _app;
        private readonly ViewerWindow _window;

        public Viewer(string path, out long start)
        {
            _app = Application.Create();
            _app.Init(DriverRegistry.Names.ANSI);
            _app.Driver!.SetScreenSize(Width, Height);
            start = Stopwatch.GetTimestamp();
            Doc = LogDocument.Open(path, new LogDocumentOptions());
            Model = new ViewerModel(Doc, LogRows, Width);
            _window = new ViewerWindow(Model, _app);
            _app.Begin(_window);
        }

        public LogDocument Doc { get; }
        public ViewerModel Model { get; }

        public void Pump()
        {
            _app.TimedEvents!.RunTimers();   // work queued by background threads for the UI thread
            _app.LayoutAndDraw(true);
        }

        public void Press(char c)
        {
            _app.InjectKey(new Key(c));
            Pump();
        }

        public string Row(int row)
        {
            var cells = _app.Driver!.GetOutputBuffer().Contents!;
            var sb = new StringBuilder();
            for (int col = 0; col < cells.GetLength(1); col++) sb.Append(cells[row, col].Grapheme);
            return sb.ToString();
        }

        /// <summary>Pumps until <paramref name="done"/> (checked before each pump, so that it describes what that pump
        /// drew); returns the ms from <paramref name="start"/>.</summary>
        public double PumpUntil(long start, Func<bool> done, string what)
        {
            while (true)
            {
                bool ready = done();
                Pump();
                if (ready) return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (Stopwatch.GetElapsedTime(start) > Timeout) throw new TimeoutException($"{what} not drawn within {Timeout}");
            }
        }

        public bool ScreenFilled()
        {
            for (int r = 0; r < LogRows; r++)
                if (string.IsNullOrWhiteSpace(Row(r))) return false;
            return true;
        }

        public void Dispose()
        {
            _window.Dispose();
            Model.Dispose();
            Doc.Dispose();
            _app.Dispose();
        }
    }

    private static void FirstScreen(string path, int runs, bool report, string target)
    {
        var ms = new List<double>();
        int incomplete = 0;
        for (int i = 0; i < runs; i++)
        {
            ForceGc();
            using var v = new Viewer(path, out long start);
            ms.Add(v.PumpUntil(start, v.ScreenFilled, "first screen"));
            if (!v.Doc.IsIndexComplete) incomplete++;
        }
        if (!report) return;
        Print("first screen (LogDocument.Open → 23 rows drawn)", ms, target);
        Console.WriteLine($"  premise: index not complete when the first screen was drawn in {incomplete} of {runs} runs " +
                          "(the page comes from the lines known so far)");
    }

    private static void GEndWhileIndexing(string path, int runs, bool report, string target)
    {
        var ms = new List<double>();
        int incompleteAtPress = 0, incompleteAtDrawn = 0, endMode = 0;
        for (int i = 0; i < runs; i++)
        {
            ForceGc();
            using var v = new Viewer(path, out long open);
            v.PumpUntil(open, v.ScreenFilled, "first screen");
            bool premise = !v.Doc.IsIndexComplete;
            long start = Stopwatch.GetTimestamp();
            v.Press('G');
            ms.Add(v.PumpUntil(start, () => v.Row(LogRows - 1).Contains(LastLineMarker) && v.ScreenFilled(), "last screen"));
            if (premise) incompleteAtPress++;
            if (!v.Doc.IsIndexComplete) incompleteAtDrawn++;
            if (v.Model.IsEndMode) endMode++;
            if (!premise && report) Console.WriteLine($"  run {i + 1}: index already complete at the key press (not counted)");
            if (!premise) ms.RemoveAt(ms.Count - 1);
        }
        if (!report) return;
        if (ms.Count > 0) Print("G while indexing (key press → last screen of the file drawn)", ms, target);
        Console.WriteLine($"  premise: index not complete at the key press in {incompleteAtPress} of {runs} runs " +
                          $"(only those are in the figures), still not complete when the screen was drawn in {incompleteAtDrawn}; " +
                          $"end mode (rows read from bytes) at that point in {endMode}");
    }

    private static void Jumps_(string path, int count, int seed, bool report)
    {
        ForceGc();
        using var v = new Viewer(path, out long open);
        v.PumpUntil(open, v.ScreenFilled, "first screen");
        v.Doc.WaitForIndexAsync(CancellationToken.None).GetAwaiter().GetResult();
        long lines = v.Doc.LineCount;
        var rnd = new Random(seed);
        var ms = new List<double>();
        for (int i = 0; i < count; i++)
        {
            long line = rnd.NextInt64(0, Math.Max(1, lines - LogRows));   // 0-based line to put on top
            long start = Stopwatch.GetTimestamp();
            _ = v.Model.GoToLineAsync(line + 1, CancellationToken.None);
            ms.Add(v.PumpUntil(start, () => TopRowDrawn(v, line), "jump target"));
            Thread.Sleep(50);   // user pace: the prefetch of the neighbouring pages may finish meanwhile
            v.Pump();
        }
        if (!report) return;
        Console.WriteLine($"lines {lines:N0}");
        Print($"jump to a random line ({count} jumps, to the row drawn)", ms, "(reported)");
    }

    /// <summary>The model's top row is <paramref name="line"/> with its text, and the screen shows that text.</summary>
    private static bool TopRowDrawn(Viewer v, long line)
    {
        var rows = v.Model.VisibleRows();
        if (rows.Count < LogRows || v.Model.TopLine != line || rows[0].Line != line || rows[0].Text.Length == 0) return false;
        string text = rows[0].Text;
        return v.Row(0).StartsWith(text[..Math.Min(text.Length, Width)], StringComparison.Ordinal) && v.ScreenFilled();
    }

    /// <summary>The real process under a pseudo-terminal (<c>script</c>): start → first log line in the output, and → exit
    /// after <c>q</c>.</summary>
    private static void Startup(string loglens, string path, int runs)
    {
        string first;
        using (var r = new StreamReader(path)) first = (r.ReadLine() ?? "")[..23];   // the timestamp: one contiguous run of text
        var seen = new List<double>();
        var exit = new List<double>();
        for (int i = 0; i < runs + 1; i++)   // the first run is a warm-up (disk cache of the executable)
        {
            var psi = new ProcessStartInfo("script")
            {
                RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false,
            };
            psi.ArgumentList.Add("-qec");
            psi.ArgumentList.Add($"stty rows {Height} cols {Width}; exec '{loglens}' view '{path}'");
            psi.ArgumentList.Add("/dev/null");
            psi.Environment.Remove("LOGLENS_NO_TUI");
            long start = Stopwatch.GetTimestamp();
            using var p = Process.Start(psi)!;
            var output = new StringBuilder();
            var buf = new char[4096];
            double? firstSeen = null;
            var reader = p.StandardOutput;
            while (firstSeen is null)
            {
                int n = reader.Read(buf, 0, buf.Length);
                if (n <= 0) throw new InvalidOperationException("loglens ended before drawing: " + output);
                output.Append(buf, 0, n);
                if (output.ToString().Contains(first, StringComparison.Ordinal))
                    firstSeen = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }
            p.StandardInput.Write('q');
            p.StandardInput.Flush();
            while (reader.Read(buf, 0, buf.Length) > 0) { }
            p.WaitForExit();
            double total = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (i == 0) continue;
            seen.Add(firstSeen.Value);
            exit.Add(total);
        }
        Print($"loglens view process under script -qec: start → first log line in the output ({loglens})", seen, "(reported)");
        Print("  … → exit after q", exit, "(reported)");
    }

    private static void ForceGc()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private static void Print(string what, List<double> ms, string target)
    {
        var sorted = ms.Order().ToList();
        double p95 = sorted[Math.Max(0, (int)Math.Ceiling(0.95 * sorted.Count) - 1)];
        Console.WriteLine($"{what}: n={ms.Count} mean {ms.Average():F2} ms, median {sorted[sorted.Count / 2]:F2}, " +
                          $"p95 {p95:F2}, min {sorted[0]:F2}, max {sorted[^1]:F2}; target {target}");
    }
}
