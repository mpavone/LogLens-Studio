# Phase 3 performance results (GUI)

Date: 2026-12-10. Branch `phase3-gui`.

## Machine

Same machine as [Phase 1](phase1.md):

| | |
|---|---|
| CPU | 12th Gen Intel(R) Core(TM) i7-12700H (14 cores: 6 P + 8 E, 20 threads, max 4.7 GHz) |
| RAM | 30 GiB |
| Disk | Samsung PM9A1 NVMe, 1 TB (ext4 root; files in `$HOME/.cache/loglens-bench`) |
| OS | Ubuntu 26.04.1 LTS, Linux 7.0.0-48-generic (GNOME on Wayland; the desktop session was in use, load ≈ 1.5) |
| .NET | SDK 10.0.405, runtime 10.0.16, x64 RyuJIT, Concurrent Workstation GC |
| Avalonia | 12.2.1, `Avalonia.Headless` + `Avalonia.Skia` (real Skia drawing, software raster) |

## Method

Benchmark: `benchmarks/LogLens.Benchmarks/GuiBenchmarks.cs`, a headless run of the real view model
(`DocumentViewModel`) and the real tab view (`DocumentView` with `LogTextView`) in a 1280×800 window,
on a dedicated Avalonia UI thread. It is not a BenchmarkDotNet class: the targets are per-operation
latencies (mean and p95), measured with a Stopwatch.

```
dotnet run -c Release --project benchmarks/LogLens.Benchmarks -- gui --sizes 1,5,10
```

- Test data: `LogGen` (log4net, UTF-8, LF, seed 1) of 1 GiB (same file as Phases 1–2), 5 GiB (same as
  Phase 2) and 10 GiB, created in `LOGLENS_DATA_DIR` (default `$HOME/.cache/loglens-bench`, NVMe),
  read once to warm the OS cache, deleted at the end. Generating and warming took 2 s, 7 s and 15 s.
- Warm-up: a 32 MiB file goes through every operation first (JIT, fonts, templates).
- **First frame**: `DocumentViewModel.OpenAsync` start (the open, encoding detection and binary check
  on the thread pool) → window shown → the first page drawn with every visible row's text. Indexing
  starts with the open and is not waited for: the page comes from the lines known so far. 10 runs
  (1 GiB) or 5 runs (5, 10 GiB), each a fresh open and close.
- **Indexing**: `OpenAsync` start → `WaitForIndexAsync` complete, with the tab shown.
- **Jump**: 100 jumps to random rows (seed 13) of the indexed document with `ScrollToRow(row, Top)`,
  50 ms apart; time until that page is drawn with all its text. They follow 10 warm-up jumps with a
  different seed (7), so no measured row is cached by the warm-up.
- **Page scroll**: 100 × `ScrollPages(1)` (Page Down) from a third of the file, 33 ms apart
  (keyboard auto-repeat pace), after 10 warm-up pages from two thirds of the file.
- The jump and page-scroll figures come from a second run, `-- gui --sizes 1,5,10 --nav-only`
  (22:48), made after the first run's warm-up had been found to reuse the measured rows; all other
  figures come from the full run (22:39). Both raw outputs are below.
- **Memory**: `GC.GetTotalMemory(true)` with the tab open, minus the same figure measured just before
  opening (the "UI baseline": the app, a closed warm-up tab's leftovers, pooled buffers). Limit:
  64 MiB (block cache) + 4 B × lines; the rest of the UI is on top of that by the spec's definition,
  so checking the whole delta against the limit is stricter than required. The document's block cache
  size is read too (by reflection, diagnostics only).
- **Find all responsiveness**: 5 find-all runs of the literal `for order 42` (about 0.01 % of the lines,
  as in Phase 2) with the panel shown, while the UI thread also renders a full frame every 16 ms. A
  background thread posts a probe to the UI dispatcher every 10 ms at `Input` priority and records how
  long it waited; p95 over all probes during the 5 runs.

### What "render" means headless (two figures per operation)

Headless Avalonia renders a frame only on demand, on the UI thread, by compositing the whole window
surface in software and reading it back. That costs about **11 ms per frame for a 1280×800 window
even when the window is a blank `Border`** (calibration line of the output: mean 10.9 ms, p95 12.3 ms;
it scales with the window area: 0.2 ms for 100×100). It is platform work, done on the render thread
(GPU) on a desktop, and no application code runs in it. Moreover each measured operation pays it about
twice (the headless pipeline composites the previous state before the new one). So each operation is
reported twice:

- **view** (compared with the target): from the operation to the moment the text view has drawn the
  complete page. This covers the line fetch on the thread pool, the view's `Render` (layout of the
  visible rows, shaping with `TextLayout`, drawing) and the **Skia software raster of the view's
  area**: the harness renders the view into a `RenderTargetBitmap` of its size as soon as the visible
  rows are in the line cache, again until a render draws every row with text (deferred shaping
  included).
- **headless end-to-end**: until the window frame has also been composited and read back by the
  headless platform; shown for transparency, it is not a desktop latency.

**Target interpretation (pending the product owner's decision):** the 16 ms jump and scroll target is
judged on the **view** figure. The headless end-to-end figure misses it (24–27 ms, almost all of it
the ~11 ms per-frame headless composite paid twice), and the frame latency on a real desktop was not
measured.

The first diagnostic runs, before this split, measured window captures only and gave jump
23–25 ms and page scroll ~25 ms; the breakdown showed that the view's own render took about 1 ms of
that and a blank window cost the same ~11 ms per frame, so they were not defects of LogLens. Line reads
in Core were measured at 0.14 ms for 150 lines at random positions.

## Results vs targets

| Metric | Target | 1 GiB | 5 GiB | 10 GiB | Status |
|---|---|---|---|---|---|
| Lines | — | 9,345,653 | 46,727,449 | 93,454,414 | |
| `OpenAsync` alone | (part of first frame) | 0.73 ms | 0.82 ms | 0.77 ms | |
| First frame, view (mean / p95) | ≤ 200 ms | 10.9 / 17.2 ms | 7.8 / 10.2 ms | 7.6 / 8.7 ms | PASS |
| First frame, headless end-to-end (mean / p95) | (≤ 200 ms) | 36.3 / 45.2 ms | 29.4 / 36.8 ms | 29.4 / 37.5 ms | PASS |
| Full indexing (open → index complete) | — (Phase 1: ≥ 1 GB/s) | 246 ms = 4.36 GB/s | 937 ms = 5.73 GB/s | 1,854 ms = 5.79 GB/s | PASS |
| Jump to a random line + render, view (mean / p95) | ≤ 16 ms | 3.89 / 5.56 ms | 3.82 / 5.19 ms | 3.85 / 4.89 ms | PASS (view figure, see Method) |
| Jump, headless end-to-end (mean / p95) | ≤ 16 ms | 26.5 / 28.9 ms | 26.4 / 29.0 ms | 27.1 / 31.4 ms | MISS headless (see Method); desktop frame latency not measured |
| Scroll one page + render, view (mean / p95) | ≤ 16 ms | 1.51 / 3.52 ms | 1.37 / 2.35 ms | 1.30 / 2.00 ms | PASS (view figure, see Method) |
| Scroll one page, headless end-to-end (mean / p95) | ≤ 16 ms | 25.4 / 28.3 ms | 25.5 / 28.6 ms | 25.3 / 27.6 ms | MISS headless (see Method); desktop frame latency not measured |
| Managed memory after indexing (delta) | ≤ 64 MiB + 4 B/line + UI | 13.5 MB | 68.1 MB | 136.2 MB | PASS |
| … after 110 jumps and 100 page scrolls (full run) | same | 24.5 MB | 59.9 MB | 123.0 MB | PASS |
| … after 5 find-all runs (block cache full) | same | 102.7 MB | 139.1 MB | 207.3 MB | PASS |
| Limit 64 MiB + 4 B × lines | | 104.5 MB | 254.0 MB | 440.9 MB | |
| Find all `for order 42`: hits, mean time | — | 914, 135 ms | 4,852, 516 ms | 9,766, 1,004 ms | |
| UI dispatcher latency during find all, p95 (max) | p95 ≤ 50 ms | 28.9 ms (31.3) | 40.1 ms (57.3) | 41.0 ms (57.1) | PASS |
| UI dispatcher latency, idle with a frame every 16 ms, p95 | (reference) | 10.3 ms | | | |

Notes:

- The memory after indexing is mostly the line index (about 1.46 B/line) plus the view's caches. For
  5 and 10 GiB the delta is lower after the jumps than right after indexing (−8 and −13 MB); this was
  not investigated further (most likely memory of the index build still referenced at the first
  measurement).
- Find all fills the document's 64 MiB block cache (66.9–67.0 MB measured in each case, at its budget),
  hence the step after find all. The remaining ~20 MB on top (pooled search buffers kept by
  `ArrayPool.Shared`, the find-all list) are the "UI" part of the budget; with them the 1 GiB case is
  within 2 MB of a limit that does not include the UI at all.
- The dispatcher latency includes the 11 ms headless frames rendered on the UI thread during the search
  (the idle reference p95 is 10.3 ms for that reason), so it is pessimistic; on a desktop the raster runs
  on the render thread. The search itself uses one worker per logical CPU.
- The first-frame view time varies between runs (5.7–17.2 ms for 1 GiB), presumably with the indexer
  start-up: the page can only be drawn once the first index progress covers it. All runs are far below
  the target.

## Defects found and fixed

None. No metric missed its target on the figure it is judged on (see the target interpretation in
Method), so there are no `perf:` commits in this task.

## Manual smoke test on the desktop

Release build of `src/LogLens.Gui`, run on the real GNOME desktop (XWayland, `DISPLAY=:0`) with a
throw-away configuration folder (`XDG_CONFIG_HOME` pointed at a scratch directory, so the user's
recent-files list was not touched); screenshots taken with GStreamer `ximagesrc` of the app window.

- `loglens-studio <10 GiB LogGen file>`: the window showed the first page at once; after indexing the
  status bar read `93,454,414 lines  10.0 GB  UTF-8  LF  Follow: off`. Screenshot:
  [screenshots/phase3-10gib.png](screenshots/phase3-10gib.png).
- `loglens-studio <Unicode corpus>` (`tools/LogGen` `UnicodeCorpus`, UTF-8): accented Latin, CJK, Korean,
  emoji (including a flag), Arabic and Hebrew (right-to-left), Devanagari and Thai, visible control
  characters, an invalid sequence as `�` and combining marks all rendered; the corpus contains a NUL, so
  the "This looks like a binary file" notice is shown, as designed. Screenshot:
  [screenshots/phase3-unicode-corpus.png](screenshots/phase3-unicode-corpus.png).

The native open/save dialogs, the overwrite prompt, drag and drop and macOS shortcuts were not driven
(see "Manual checks" in [docs/gui.md](../gui.md)).

## Raw output

Full run (all metrics; its jump and page figures are superseded by the second run):

```
# GUI benchmarks (headless Skia, window 1280×800), 2026-12-10 22:39
# .NET 10.0.16, 20 logical CPUs, GC server=False, data /home/martin/.cache/loglens-bench
calibration: headless frame of a blank window (composite + software raster + read back): n=20 mean 10.87 ms, median 10.68, p95 12.26, min 10.07, max 13.23; target n/a

## 1 GiB file: 1,073,741,889 bytes (generated and warmed in 2 s)
OpenAsync (open, encoding detection, binary check): n=10 mean 0.73 ms, median 0.73, p95 1.14, min 0.46, max 1.14; target part of the first frame
OpenAsync start → first page drawn (view): n=10 mean 10.91 ms, median 9.64, p95 17.18, min 5.70, max 17.18; target ≤ 200 ms
OpenAsync start → first page, headless end-to-end: n=10 mean 36.26 ms, median 38.72, p95 45.21, min 23.85, max 45.21; target ≤ 200 ms
lines 9,345,653; OpenAsync start → index complete 246 ms = 4.36 GB/s
managed memory after indexing: 24,368,640 B total, 13,546,840 B over the UI baseline 10,821,800 B (document block cache 65,536 B); limit 64 MiB + 4 B × 9,345,653 lines = 104,491,476 B → PASS
jump to a random line (view, 100 jumps): n=100 mean 3.70 ms, median 3.53, p95 5.24, min 3.03, max 6.69; target ≤ 16 ms mean and p95
jump to a random line, headless end-to-end: n=100 mean 25.06 ms, median 25.53, p95 28.39, min 15.12, max 32.59; target ≤ 16 ms mean and p95
scroll one page (view, 100 pages 33 ms apart): n=100 mean 1.55 ms, median 1.21, p95 3.59, min 1.06, max 3.91; target ≤ 16 ms
scroll one page, headless end-to-end: n=100 mean 24.61 ms, median 24.37, p95 26.58, min 22.78, max 28.34; target ≤ 16 ms
managed memory after jumps and page scrolls: 35,327,048 B total, 24,505,248 B over the UI baseline 10,821,800 B (document block cache 8,716,288 B); limit 64 MiB + 4 B × 9,345,653 lines = 104,491,476 B → PASS
UI dispatcher latency, idle with a frame every 16 ms: n=138 mean 4.34 ms, median 6.43, p95 10.31, min 0.01, max 11.25; target reference
find all 'for order 42': 914 matching lines; 5 runs, mean 135 ms (min 96, max 173)
UI dispatcher latency during find all: n=36 mean 7.33 ms, median 1.93, p95 28.85, min 0.01, max 31.28; target p95 ≤ 50 ms
managed memory after find all, results kept: 113,518,544 B total, 102,696,744 B over the UI baseline 10,821,800 B (document block cache 67,043,393 B); limit 64 MiB + 4 B × 9,345,653 lines = 104,491,476 B → PASS
managed memory after find all, results cleared: 113,359,032 B total, 102,537,232 B over the UI baseline 10,821,800 B (document block cache 67,043,393 B); limit 64 MiB + 4 B × 9,345,653 lines = 104,491,476 B → PASS

## 5 GiB file: 5,368,709,164 bytes (generated and warmed in 7 s)
OpenAsync (open, encoding detection, binary check): n=5 mean 0.82 ms, median 0.75, p95 1.04, min 0.63, max 1.04; target part of the first frame
OpenAsync start → first page drawn (view): n=5 mean 7.82 ms, median 7.56, p95 10.21, min 6.48, max 10.21; target ≤ 200 ms
OpenAsync start → first page, headless end-to-end: n=5 mean 29.42 ms, median 31.67, p95 36.75, min 21.76, max 36.75; target ≤ 200 ms
lines 46,727,449; OpenAsync start → index complete 937 ms = 5.73 GB/s
managed memory after indexing: 98,059,256 B total, 68,058,120 B over the UI baseline 30,001,136 B (document block cache 65,536 B); limit 64 MiB + 4 B × 46,727,449 lines = 254,018,660 B → PASS
jump to a random line (view, 100 jumps): n=100 mean 3.93 ms, median 3.45, p95 5.87, min 3.00, max 26.95; target ≤ 16 ms mean and p95
jump to a random line, headless end-to-end: n=100 mean 24.36 ms, median 24.71, p95 27.82, min 14.60, max 50.69; target ≤ 16 ms mean and p95
scroll one page (view, 100 pages 33 ms apart): n=100 mean 1.36 ms, median 1.19, p95 2.61, min 1.09, max 4.02; target ≤ 16 ms
scroll one page, headless end-to-end: n=100 mean 24.77 ms, median 24.19, p95 27.30, min 22.81, max 39.24; target ≤ 16 ms
managed memory after jumps and page scrolls: 89,881,216 B total, 59,880,080 B over the UI baseline 30,001,136 B (document block cache 8,781,824 B); limit 64 MiB + 4 B × 46,727,449 lines = 254,018,660 B → PASS
find all 'for order 42': 4,852 matching lines; 5 runs, mean 516 ms (min 503, max 534)
UI dispatcher latency during find all: n=105 mean 11.92 ms, median 5.57, p95 40.10, min 0.02, max 57.34; target p95 ≤ 50 ms
managed memory after find all, results kept: 169,089,416 B total, 139,088,280 B over the UI baseline 30,001,136 B (document block cache 67,043,372 B); limit 64 MiB + 4 B × 46,727,449 lines = 254,018,660 B → PASS
managed memory after find all, results cleared: 168,929,120 B total, 138,927,984 B over the UI baseline 30,001,136 B (document block cache 67,043,372 B); limit 64 MiB + 4 B × 46,727,449 lines = 254,018,660 B → PASS

## 10 GiB file: 10,737,419,137 bytes (generated and warmed in 15 s)
OpenAsync (open, encoding detection, binary check): n=5 mean 0.77 ms, median 0.65, p95 1.54, min 0.42, max 1.54; target part of the first frame
OpenAsync start → first page drawn (view): n=5 mean 7.57 ms, median 8.09, p95 8.66, min 6.33, max 8.66; target ≤ 200 ms
OpenAsync start → first page, headless end-to-end: n=5 mean 29.40 ms, median 32.23, p95 37.46, min 20.83, max 37.46; target ≤ 200 ms
lines 93,454,414; OpenAsync start → index complete 1854 ms = 5.79 GB/s
managed memory after indexing: 167,290,648 B total, 136,234,656 B over the UI baseline 31,055,992 B (document block cache 65,536 B); limit 64 MiB + 4 B × 93,454,414 lines = 440,926,520 B → PASS
jump to a random line (view, 100 jumps): n=100 mean 3.61 ms, median 3.45, p95 5.01, min 3.02, max 6.70; target ≤ 16 ms mean and p95
jump to a random line, headless end-to-end: n=100 mean 24.39 ms, median 24.81, p95 28.47, min 14.50, max 29.67; target ≤ 16 ms mean and p95
scroll one page (view, 100 pages 33 ms apart): n=100 mean 1.26 ms, median 1.19, p95 1.51, min 1.04, max 4.02; target ≤ 16 ms
scroll one page, headless end-to-end: n=100 mean 24.40 ms, median 24.19, p95 26.55, min 22.51, max 27.95; target ≤ 16 ms
managed memory after jumps and page scrolls: 154,074,624 B total, 123,018,632 B over the UI baseline 31,055,992 B (document block cache 9,043,968 B); limit 64 MiB + 4 B × 93,454,414 lines = 440,926,520 B → PASS
find all 'for order 42': 9,766 matching lines; 5 runs, mean 1004 ms (min 979, max 1016)
UI dispatcher latency during find all: n=210 mean 11.09 ms, median 1.70, p95 40.98, min 0.02, max 57.05; target p95 ≤ 50 ms
managed memory after find all, results kept: 238,306,384 B total, 207,250,392 B over the UI baseline 31,055,992 B (document block cache 67,044,225 B); limit 64 MiB + 4 B × 93,454,414 lines = 440,926,520 B → PASS
managed memory after find all, results cleared: 238,146,088 B total, 207,090,096 B over the UI baseline 31,055,992 B (document block cache 67,044,225 B); limit 64 MiB + 4 B × 93,454,414 lines = 440,926,520 B → PASS
```

Second run, jumps and page scrolls only (`--nav-only`, separate warm-up rows; its memory lines have a
different baseline because no first-frame runs precede them and are not used above):

```
# GUI benchmarks (headless Skia, window 1280×800), 2026-12-10 22:48
# .NET 10.0.16, 20 logical CPUs, GC server=False, data /home/martin/.cache/loglens-bench
calibration: headless frame of a blank window (composite + software raster + read back): n=20 mean 11.64 ms, median 11.40, p95 13.40, min 10.43, max 13.76; target n/a

## 1 GiB file: 1,073,741,889 bytes (generated and warmed in 2 s)
lines 9,345,653; OpenAsync start → index complete 246 ms = 4.37 GB/s
managed memory after indexing: 24,390,984 B total, 16,708,832 B over the UI baseline 7,682,152 B (document block cache 65,536 B); limit 64 MiB + 4 B × 9,345,653 lines = 104,491,476 B → PASS
jump to a random line (view, 100 jumps): n=100 mean 3.89 ms, median 3.59, p95 5.56, min 3.22, max 6.72; target ≤ 16 ms mean and p95
jump to a random line, headless end-to-end: n=100 mean 26.49 ms, median 26.25, p95 28.90, min 23.45, max 32.01; target ≤ 16 ms mean and p95
scroll one page (view, 100 pages 33 ms apart): n=100 mean 1.51 ms, median 1.18, p95 3.52, min 1.05, max 5.75; target ≤ 16 ms
scroll one page, headless end-to-end: n=100 mean 25.38 ms, median 25.14, p95 28.26, min 23.00, max 32.82; target ≤ 16 ms
managed memory after jumps and page scrolls: 36,264,304 B total, 28,582,152 B over the UI baseline 7,682,152 B (document block cache 9,633,792 B); limit 64 MiB + 4 B × 9,345,653 lines = 104,491,476 B → PASS

## 5 GiB file: 5,368,709,164 bytes (generated and warmed in 7 s)
lines 46,727,449; OpenAsync start → index complete 990 ms = 5.42 GB/s
managed memory after indexing: 77,945,536 B total, 45,281,720 B over the UI baseline 32,663,816 B (document block cache 65,536 B); limit 64 MiB + 4 B × 46,727,449 lines = 254,018,660 B → PASS
jump to a random line (view, 100 jumps): n=100 mean 3.82 ms, median 3.59, p95 5.19, min 3.25, max 5.91; target ≤ 16 ms mean and p95
jump to a random line, headless end-to-end: n=100 mean 26.41 ms, median 26.15, p95 29.04, min 23.62, max 32.26; target ≤ 16 ms mean and p95
scroll one page (view, 100 pages 33 ms apart): n=100 mean 1.37 ms, median 1.19, p95 2.35, min 1.07, max 3.98; target ≤ 16 ms
scroll one page, headless end-to-end: n=100 mean 25.54 ms, median 25.09, p95 28.61, min 22.88, max 37.17; target ≤ 16 ms
managed memory after jumps and page scrolls: 86,582,256 B total, 53,918,440 B over the UI baseline 32,663,816 B (document block cache 9,699,328 B); limit 64 MiB + 4 B × 46,727,449 lines = 254,018,660 B → PASS

## 10 GiB file: 10,737,419,137 bytes (generated and warmed in 14 s)
lines 93,454,414; OpenAsync start → index complete 1890 ms = 5.68 GB/s
managed memory after indexing: 142,902,864 B total, 58,854,136 B over the UI baseline 84,048,728 B (document block cache 65,536 B); limit 64 MiB + 4 B × 93,454,414 lines = 440,926,520 B → PASS
jump to a random line (view, 100 jumps): n=100 mean 3.85 ms, median 3.62, p95 4.89, min 3.14, max 6.99; target ≤ 16 ms mean and p95
jump to a random line, headless end-to-end: n=100 mean 27.07 ms, median 26.43, p95 31.39, min 23.45, max 40.02; target ≤ 16 ms mean and p95
scroll one page (view, 100 pages 33 ms apart): n=100 mean 1.30 ms, median 1.17, p95 2.00, min 1.07, max 5.83; target ≤ 16 ms
scroll one page, headless end-to-end: n=100 mean 25.32 ms, median 24.95, p95 27.60, min 23.03, max 31.46; target ≤ 16 ms
managed memory after jumps and page scrolls: 155,066,552 B total, 71,017,824 B over the UI baseline 84,048,728 B (document block cache 10,027,008 B); limit 64 MiB + 4 B × 93,454,414 lines = 440,926,520 B → PASS
```
