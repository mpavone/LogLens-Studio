using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LogLens.Core.IO;
using LogLens.Core.Search;
using LogLens.Gui;
using LogLens.Gui.Settings;
using LogLens.Gui.TextView;
using LogLens.Gui.ViewModels;
using LogLens.Gui.Views;

namespace LogLens.Benchmarks;

/// <summary>
/// GUI latency benchmarks (spec §11), run headless with real Skia rendering on a dedicated Avalonia UI thread:
/// <c>dotnet run -c Release --project benchmarks/LogLens.Benchmarks -- gui [--sizes 1,5,10] [--nav-only]</c> (sizes in GiB; --nav-only: jumps and page scrolls only).
/// Not BenchmarkDotNet: the targets are per-operation latencies (first frame, mean and p95 of jumps), measured with
/// a Stopwatch around the real view model and the real <see cref="DocumentView"/>.
/// <para>
/// Headless frames are rendered on demand, by the UI thread, in software. Every frame of a 1280×800 window costs
/// about 12 ms there even when the window is a blank <see cref="Border"/> (see the calibration line of the output):
/// compositing and rasterising the whole surface in software and reading it back, platform work that the desktop
/// does on its render thread (GPU). So each operation reports two figures:
/// <list type="bullet">
/// <item><b>view</b>: from the operation until the <see cref="LogTextView"/> has drawn the complete page (every
/// visible row with its text): the line fetch on the thread pool, then the view's Render (shaping, drawing) into a
/// <see cref="RenderTargetBitmap"/> of its size, i.e. including the Skia software raster of the view's area. This is
/// the figure compared with the target.</item>
/// <item><b>headless end-to-end</b>: until that frame has been composited, rasterised in software and read back.</item>
/// </list>
/// </para>
/// Files: LogGen (log4net, seed 1) in <c>LOGLENS_DATA_DIR</c>, warmed in the OS cache, deleted at the end.
/// </summary>
public static class GuiBenchmarks
{
    private const double WindowWidth = 1280, WindowHeight = 800;
    private const int Jumps = 100, Pages = 100, WarmupOps = 10, FindAllRuns = 5;
    private const int WarmupSeed = 7, MeasuredSeed = 13;          // jumps: different rows for warm-up and measurement
    private const double WarmupStart = 2.0 / 3, MeasuredStart = 1.0 / 3;   // page scrolls: start at this fraction of the rows
    private const string FewHitsPattern = "for order 42";   // ~0.01 % of the lines (see docs/perf/phase2.md)
    private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(10);
    private static readonly AppSettings Settings = new();

    /// <summary>Discovered by name by <see cref="HeadlessUnitTestSession.StartNew(Type)"/>.</summary>
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });

    public static int Run(string[] args)
    {
        int[] sizes = [1, 5];
        int i = Array.IndexOf(args, "--sizes");
        if (i >= 0 && i + 1 < args.Length) sizes = args[i + 1].Split(',').Select(int.Parse).ToArray();
        bool navOnly = args.Contains("--nav-only");   // only the jump and page-scroll measurements
        using var session = HeadlessUnitTestSession.StartNew(typeof(GuiBenchmarks));
        session.Dispatch<object?>(async () => { await RunAllAsync(sizes, navOnly); return null; }, CancellationToken.None)
            .GetAwaiter().GetResult();
        return 0;
    }

    private static async Task RunAllAsync(int[] sizesGiB, bool navOnly)
    {
        Console.WriteLine($"# GUI benchmarks (headless Skia, window {WindowWidth}×{WindowHeight}), {DateTime.Now:yyyy-MM-dd HH:mm}");
        Console.WriteLine($"# .NET {Environment.Version}, {Environment.ProcessorCount} logical CPUs, " +
                          $"GC server={System.Runtime.GCSettings.IsServerGC}, data {LogGen.DataDirectory.Resolve()}");
        CalibrateHeadlessFrame();

        // Warm-up on a small file: JIT, fonts, window templates, search code paths.
        using (var small = await CreateFileAsync(32L << 20))
        {
            await OpenToFirstFrameAsync(small.Path, 3, report: false);
            await using var s = await OpenedTab.OpenAsync(small.Path);
            await s.WaitIndexedAsync();
            await JumpsAsync(s, WarmupOps, WarmupSeed, report: false);
            await PagesAsync(s, WarmupOps, WarmupStart, report: false);
            await FindAllLatencyAsync(s, 1, report: false);
        }

        bool idleReported = false;
        foreach (int gib in sizesGiB)
        {
            var gen = Stopwatch.StartNew();
            using var file = await CreateFileAsync((long)gib << 30);
            Console.WriteLine($"\n## {gib} GiB file: {file.Length:N0} bytes (generated and warmed in {gen.Elapsed.TotalSeconds:F0} s)");
            if (!navOnly) await OpenToFirstFrameAsync(file.Path, gib == 1 ? 10 : 5, report: true);

            long baseline = ManagedBytes();
            var open = Stopwatch.StartNew();
            await using var tab = await OpenedTab.OpenAsync(file.Path);
            await tab.WaitIndexedAsync();
            long lines = tab.Vm.Document.LineCount;
            Console.WriteLine($"lines {lines:N0}; OpenAsync start → index complete {open.Elapsed.TotalMilliseconds:F0} ms " +
                              $"= {file.Length / open.Elapsed.TotalSeconds / 1e9:F2} GB/s");
            ReportMemory("after indexing", baseline, lines, tab);

            // Warm-up rows and pages differ from the measured ones, so no measured row is already cached.
            await JumpsAsync(tab, WarmupOps, WarmupSeed, report: false);
            await PagesAsync(tab, WarmupOps, WarmupStart, report: false);
            await JumpsAsync(tab, Jumps, MeasuredSeed, report: true);
            await PagesAsync(tab, Pages, MeasuredStart, report: true);
            ReportMemory("after jumps and page scrolls", baseline, lines, tab);
            if (navOnly) continue;

            if (!idleReported)
            {
                await IdleLatencyAsync(tab);
                idleReported = true;
            }
            await FindAllLatencyAsync(tab, FindAllRuns, report: true);
            ReportMemory("after find all, results kept", baseline, lines, tab);
            tab.Vm.FindAll.Clear();
            ReportMemory("after find all, results cleared", baseline, lines, tab);
        }
    }

    private static Task<BenchmarkFile> CreateFileAsync(long size) => Task.Run(() => BenchmarkFile.Create(size));

    /// <summary>Headless cost of one changed 1280×800 frame of a blank window: the harness overhead (no app code).</summary>
    private static void CalibrateHeadlessFrame()
    {
        var border = new Border { Background = Brushes.White };
        var window = new Window { Width = WindowWidth, Height = WindowHeight, Content = border };
        window.Show();
        var ms = new List<double>();
        for (int i = 0; i < 25; i++)
        {
            var sw = Stopwatch.StartNew();
            border.Background = i % 2 == 0 ? Brushes.WhiteSmoke : Brushes.White;
            Dispatcher.UIThread.RunJobs();
            using (window.CaptureRenderedFrame()) { }
            if (i >= 5) ms.Add(sw.Elapsed.TotalMilliseconds);
        }
        window.Close();
        Print("calibration: headless frame of a blank window (composite + software raster + read back)", ms, "n/a");
    }

    /// <summary>OpenAsync start → complete first page, <paramref name="runs"/> times (open, show, close, dispose). Each
    /// open starts indexing; the frame is rendered from the lines known so far.</summary>
    private static async Task OpenToFirstFrameAsync(string path, int runs, bool report)
    {
        var openMs = new List<double>();
        var view = new List<double>();
        var total = new List<double>();
        for (int i = 0; i < runs; i++)
        {
            ForceGc();
            long start = Stopwatch.GetTimestamp();
            var vm = await DocumentViewModel.OpenAsync(path, LockMode.None, Settings, CancellationToken.None);
            openMs.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            var tab = OpenedTab.Show(vm);
            var (v, t) = await tab.RenderUntilAsync(start, tab.PageHasText);
            view.Add(v);
            total.Add(t);
            await tab.DisposeAsync();
        }
        if (!report) return;
        Print("OpenAsync (open, encoding detection, binary check)", openMs, "part of the first frame");
        Print("OpenAsync start → first page drawn (view)", view, "≤ 200 ms");
        Print("OpenAsync start → first page, headless end-to-end", total, "≤ 200 ms");
    }

    /// <summary>Random row (from <paramref name="seed"/>) at the top of the indexed document → page drawn with text.</summary>
    private static async Task JumpsAsync(OpenedTab tab, int count, int seed, bool report)
    {
        var rnd = new Random(seed);
        var view = new List<double>();
        var total = new List<double>();
        long rows = tab.View.Viewport.RowCount;
        for (int i = 0; i < count; i++)
        {
            long row = rnd.NextInt64(0, Math.Max(1, rows - tab.View.Viewport.VisibleRows));
            long start = Stopwatch.GetTimestamp();
            tab.View.ScrollToRow(row, ScrollAlign.Top);
            var (v, t) = await tab.RenderUntilAsync(start, () => tab.View.LastFrame.FirstRow == row && tab.PageHasText());
            view.Add(v);
            total.Add(t);
            await Task.Delay(50);   // user pace: the prefetch of the neighbouring pages may finish meanwhile
            tab.FlushFrames();
        }
        if (!report) return;
        Print($"jump to a random line (view, {count} jumps)", view, "≤ 16 ms mean and p95");
        Print("jump to a random line, headless end-to-end", total, "≤ 16 ms mean and p95");
    }

    /// <summary>Page Down → new page drawn with text, at keyboard auto-repeat pace (33 ms apart).</summary>
    private static async Task PagesAsync(OpenedTab tab, int count, double startFraction, bool report)
    {
        var lv = tab.View;
        lv.ScrollToRow((long)(lv.Viewport.RowCount * startFraction), ScrollAlign.Top);
        await tab.RenderUntilAsync(Stopwatch.GetTimestamp(), tab.PageHasText);
        var view = new List<double>();
        var total = new List<double>();
        for (int i = 0; i < count; i++)
        {
            long before = lv.Viewport.TopRow;
            long start = Stopwatch.GetTimestamp();
            lv.Viewport.ScrollPages(1);
            long top = lv.Viewport.TopRow;
            if (top == before) throw new InvalidOperationException("page scroll did not move");
            var (v, t) = await tab.RenderUntilAsync(start, () => lv.LastFrame.FirstRow == top && tab.PageHasText());
            view.Add(v);
            total.Add(t);
            await Task.Delay(33);
            tab.FlushFrames();
        }
        if (!report) return;
        Print($"scroll one page (view, {count} pages 33 ms apart)", view, "≤ 16 ms");
        Print("scroll one page, headless end-to-end", total, "≤ 16 ms");
    }

    /// <summary>Dispatcher latency with the UI idle except for rendering at ~60 fps (reference for find all).</summary>
    private static async Task IdleLatencyAsync(OpenedTab tab)
    {
        var probe = DispatcherProbe.Start();
        var until = Stopwatch.StartNew();
        while (until.Elapsed < TimeSpan.FromSeconds(2))
        {
            tab.InvalidateAndRender();
            await Task.Delay(16);
        }
        Print("UI dispatcher latency, idle with a frame every 16 ms", await probe.StopAsync(), "reference");
    }

    /// <summary>Find all (few hits), panel shown, a full frame rendered every 16 ms on the UI thread (as a pessimistic
    /// stand-in for the desktop's render loop); a background thread posts a probe every 10 ms at
    /// <see cref="DispatcherPriority.Input"/> and records how long it waited.</summary>
    private static async Task FindAllLatencyAsync(OpenedTab tab, int runs, bool report)
    {
        var probe = DispatcherProbe.Start();
        var searchMs = new List<double>();
        for (int i = 0; i < runs; i++)
        {
            var sw = Stopwatch.StartNew();
            var run = tab.Vm.FindAll.RunAsync(new SearchQuery(FewHitsPattern));
            while (!run.IsCompleted)
            {
                tab.InvalidateAndRender();
                await Task.Delay(16);
            }
            await run;
            searchMs.Add(sw.Elapsed.TotalMilliseconds);
            if (tab.Vm.FindAll.Error is { } error) throw new InvalidOperationException(error);
        }
        var latencies = await probe.StopAsync();
        if (!report) return;
        Console.WriteLine($"find all '{FewHitsPattern}': {tab.Vm.FindAll.MatchingLines:N0} matching lines; " +
                          $"{runs} runs, mean {searchMs.Average():F0} ms (min {searchMs.Min():F0}, max {searchMs.Max():F0})");
        Print("UI dispatcher latency during find all", latencies, "p95 ≤ 50 ms");
    }

    private static void ReportMemory(string when, long baseline, long lines, OpenedTab tab)
    {
        long now = ManagedBytes();
        long limit = (64L << 20) + 4 * lines;
        long delta = now - baseline;
        Console.WriteLine($"managed memory {when}: {now:N0} B total, {delta:N0} B over the UI baseline {baseline:N0} B " +
                          $"(document block cache {BlockCacheBytes(tab):N0} B); limit 64 MiB + 4 B × {lines:N0} lines = {limit:N0} B " +
                          $"→ {(delta <= limit ? "PASS" : "MISS")}");
    }

    /// <summary>Bytes held by the document's block cache (private field, read by reflection: diagnostics only).</summary>
    private static long BlockCacheBytes(OpenedTab tab)
    {
        var field = typeof(LogLens.Core.Documents.LogDocument).GetField("_cache",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        return field?.GetValue(tab.Vm.Document) is LogLens.Core.IO.BlockCache cache ? cache.CachedBytes : -1;
    }

    private static long ManagedBytes()
    {
        ForceGc();
        return GC.GetTotalMemory(forceFullCollection: true);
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

    /// <summary>A tab shown in its own window (the real <see cref="DocumentView"/> template).</summary>
    private sealed class OpenedTab : IAsyncDisposable
    {
        private readonly Window _window;
        private RenderTargetBitmap? _offscreen;

        private OpenedTab(DocumentViewModel vm, Window window, LogTextView view)
        {
            Vm = vm;
            _window = window;
            View = view;
        }

        public DocumentViewModel Vm { get; }
        public LogTextView View { get; }

        public static async Task<OpenedTab> OpenAsync(string path)
        {
            long start = Stopwatch.GetTimestamp();
            var vm = await DocumentViewModel.OpenAsync(path, LockMode.None, Settings, CancellationToken.None);
            var tab = Show(vm);
            await tab.RenderUntilAsync(start, tab.PageHasText);
            return tab;
        }

        public static OpenedTab Show(DocumentViewModel vm)
        {
            var window = new Window { Width = WindowWidth, Height = WindowHeight, Content = new DocumentView { DataContext = vm } };
            window.Show();
            return new OpenedTab(vm, window, window.GetVisualDescendants().OfType<LogTextView>().Single());
        }

        /// <summary>Every row of the viewport (up to the row count) was drawn with text in the last frame.</summary>
        public bool PageHasText()
        {
            var vp = View.Viewport;
            var frame = View.LastFrame;
            long expected = Math.Min(vp.RenderedRows, vp.RowCount - frame.FirstRow);
            return frame.FirstRow == vp.TopRow && expected > 0 && frame.TextRows == expected;
        }

        /// <summary>The visible rows are in the line cache (a miss schedules their fetch; it never blocks).</summary>
        private bool RowsReady()
        {
            var vp = View.Viewport;
            if (View.LineCache is not { } lines || vp.RowCount == 0) return false;
            long end = Math.Min(vp.TopRow + vp.RenderedRows, vp.RowCount);
            for (long r = vp.TopRow; r < end; r++)
                if (!lines.TryGet(r, out _)) return false;
            return true;
        }

        /// <summary>Renders one frame now: queued UI jobs, then composite, raster and read back (headless).</summary>
        private void RenderFrame()
        {
            Dispatcher.UIThread.RunJobs();
            using var frame = _window.CaptureRenderedFrame();
        }

        /// <summary>Renders what changed while the harness waited (lines that arrived and invalidated the view), as
        /// the desktop's render loop would have done meanwhile; otherwise the next measured frame pays for it.</summary>
        public void FlushFrames()
        {
            RenderFrame();
            RenderFrame();
        }

        public void InvalidateAndRender()
        {
            View.InvalidateVisual();
            RenderFrame();
        }

        /// <summary>Measures one operation started at <paramref name="start"/>: (1) UI jobs run until the visible rows are
        /// in the line cache (fetched on the thread pool); (2) the view is rendered offscreen
        /// (<see cref="RenderTargetBitmap"/>: the view's Render, shaping and the Skia software raster of its area) until
        /// a render satisfies <paramref name="done"/> → <c>View</c>; (3) the window frame is rendered headless (whole
        /// surface composited, rasterised and read back) → <c>Total</c>. All in ms from <paramref name="start"/>.</summary>
        public async Task<(double View, double Total)> RenderUntilAsync(long start, Func<bool> done)
        {
            bool complete = false;
            View.FrameRendered = _ => complete |= done();
            try
            {
                while (!RowsReady())
                {
                    Dispatcher.UIThread.RunJobs();
                    CheckTimeout(start);
                    if (!RowsReady()) await Task.Yield();
                }
                while (!complete)
                {
                    RenderOffscreen();
                    if (complete) break;
                    CheckTimeout(start);
                    Dispatcher.UIThread.RunJobs();
                }
                double view = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                RenderFrame();
                return (view, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
            finally
            {
                View.FrameRendered = null;
            }
        }

        private void RenderOffscreen()
        {
            var size = new PixelSize(Math.Max(1, (int)View.Bounds.Width), Math.Max(1, (int)View.Bounds.Height));
            if (_offscreen is null || _offscreen.PixelSize != size)
            {
                _offscreen?.Dispose();
                _offscreen = new RenderTargetBitmap(size);
            }
            _offscreen.Render(View);
        }

        private static void CheckTimeout(long start)
        {
            if (Stopwatch.GetElapsedTime(start) > OperationTimeout)
                throw new TimeoutException("no complete page within " + OperationTimeout);
        }

        public async Task WaitIndexedAsync()
        {
            await Vm.Document.WaitForIndexAsync(CancellationToken.None);
            await RenderUntilAsync(Stopwatch.GetTimestamp(), PageHasText);
        }

        public async ValueTask DisposeAsync()
        {
            _window.Close();
            _offscreen?.Dispose();
            await Vm.DisposeAsync();
        }
    }

    /// <summary>Posts a timestamped job to the UI thread every 10 ms from a background thread and records the wait.</summary>
    private sealed class DispatcherProbe
    {
        private readonly List<double> _latencies = [];   // UI thread only
        private readonly CancellationTokenSource _stop = new();
        private Task _loop = Task.CompletedTask;

        public static DispatcherProbe Start()
        {
            var p = new DispatcherProbe();
            p._loop = Task.Run(p.LoopAsync);
            return p;
        }

        private async Task LoopAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                long posted = Stopwatch.GetTimestamp();
                await Dispatcher.UIThread.InvokeAsync(
                    () => _latencies.Add(Stopwatch.GetElapsedTime(posted).TotalMilliseconds), DispatcherPriority.Input);
                try { await Task.Delay(10, _stop.Token); } catch (OperationCanceledException) { }
            }
        }

        public async Task<List<double>> StopAsync()
        {
            _stop.Cancel();
            await _loop;   // awaited, not blocked on: the loop's last probe needs the UI thread
            _stop.Dispose();
            return _latencies;
        }
    }
}
