# Phase 4 performance results (terminal viewer)

Date: 2026-12-16. Branch `phase4-tui`.

## Machine

Same machine as [Phase 1](phase1.md) and [Phase 3](phase3.md) (checked again with `lscpu`, `free -g`,
`uname -r` and `dotnet --info`):

| | |
|---|---|
| CPU | 12th Gen Intel(R) Core(TM) i7-12700H (14 cores: 6 P + 8 E, 20 threads, max 4.7 GHz) |
| RAM | 30 GiB |
| Disk | Samsung PM9A1 NVMe, 1 TB (ext4 root; files in `$HOME/.cache/loglens-bench`) |
| OS | Ubuntu 26.04.1 LTS, Linux 7.0.0-48-generic (desktop session in use, load < 1) |
| .NET | SDK 10.0.405, runtime 10.0.16, x64 RyuJIT, Concurrent Workstation GC |
| Terminal.Gui | 2.6.0 |

## Method

Benchmark: `benchmarks/LogLens.Benchmarks/TuiBenchmarks.cs`, a headless run of the real `ViewerModel` and
`ViewerWindow` (Terminal.Gui ANSI driver without a terminal, 80x24 screen: 23 log rows and the status
line). Not a BenchmarkDotNet class: the targets are per-operation latencies.

```
dotnet publish src/LogLens.Cli -c Release -r linux-x64 --self-contained -p:PublishSingleFile=true -o <scratch>
dotnet run -c Release --project benchmarks/LogLens.Benchmarks -- tui --sizes 1,10 --startup publish/loglens
```

- Test data: `LogGen` (log4net, UTF-8, LF, seed 1) of 1 GiB and 10 GiB (the same files as Phase 3),
  created in `LOGLENS_DATA_DIR` (default `$HOME/.cache/loglens-bench`, NVMe), read once to warm the OS
  cache, deleted at the end. A 32 MiB file goes through every operation first (JIT, Terminal.Gui).
- **First screen**: `LogDocument.Open` -> `ViewerModel` -> `ViewerWindow` shown -> all 23 log rows drawn
  with text. Indexing starts with the open and is not waited for. 10 runs (1 GiB) or 5 runs (10 GiB), each
  a fresh open. Premise, checked in every run: the index was **not** complete when the screen was drawn.
- **`G` while indexing**: after the first screen, `G` is injected as a key and the time runs until the last
  screen of the file is drawn (its last row holds the file's last line, `END OF LOG`). Premise, checked in
  every run: the index was **not** complete at the key press (a run where it was would be left out of the
  figures and reported), and the model was in end mode (rows read from bytes). 10 / 5 runs.
- **Jumps**: 100 jumps to random lines (seed 13) of the fully indexed file with `GoToLineAsync`,
  50 ms apart; the time runs until the new top row and the whole screen are drawn. They follow 10 warm-up
  jumps with another seed (7).
- **Process start-up**: the real `publish/loglens view <file>` (self-contained single file, Release) under
  a pseudo-terminal made by `script -qec` (`stty rows 24 cols 80; exec loglens view <file>`). Time from
  starting `script` until the first log line (its timestamp) is in the output, and until the process has
  exited after `q`. 10 runs after one discarded warm-up run.
- The headless figures do not include `Application.Init` of Terminal.Gui and do not write to a real
  terminal; the start-up figure covers both. The first screen is judged on the headless figure (the
  spec's "from the open"); the start-up figure is reported on its own.

## Results vs targets

| Metric | Target | 1 GiB | 10 GiB | Status |
|---|---|---|---|---|
| Lines | | 9,345,653 | 93,454,414 | |
| First screen, open -> drawn (mean / p95) | <= 200 ms | 4.90 / 11.76 ms | 5.35 / 13.12 ms | PASS |
| `G` while indexing (mean / p95) | <= 200 ms | 3.65 / 6.92 ms | 2.85 / 2.96 ms | PASS |
| Jump to a random line (mean / p95) | (reported) | 2.47 / 3.00 ms | 2.47 / 2.94 ms | |
| `loglens view` process start -> first log line (mean / p95) | (reported) | 328 / 341 ms | 325 / 337 ms | |
| `loglens view` process start -> exit after `q` (mean) | (reported) | 445 ms | 442 ms | |

Premises: the index was incomplete when the first screen was drawn in 10/10 and 5/5 runs, and at the `G`
key press (and when its screen was drawn) in 10/10 and 5/5 runs, with the model in end mode.

Notes:

- The first screen and `G` do not depend on the file size (1 vs 10 GiB are the same within noise; the
  first-screen mean is pulled up by one slow run of each set, see the maxima in the raw output).
- Start-up is the figure to know: **about 0.33 s from the command to the first log line** under a
  pseudo-terminal. The 200 ms target is "from the open" and is met by a wide margin (5 ms), but counted
  from the start of the process it would be **missed** (about 330 ms). Where the time goes (a one-off
  manual run, not produced by the committed benchmark and not part of the table; a bare pty without a terminal emulator, which answers none of Terminal.Gui's
  terminal queries): 26 ms until the runtime runs the program (`loglens --version` takes 38 ms in
  total), about 190 ms until Terminal.Gui has switched to the alternate screen (application and driver
  start-up, JIT of assemblies that are not ReadyToRun), about 310 ms until the first screen is written.
  Native AOT / ReadyToRun would reduce it and stay in Phase 7. Not investigated further, not tuned.
- Exit after `q` takes about 115 ms more than the first screen; not investigated.
- The jump figure is the model's and the drawing's work only (the screen is a buffer): writing the
  changed cells to a real terminal, and its latency, are not included.
- The headless harness runs everything on one thread, as the real viewer does (UI thread = main thread),
  with the line fetches on the thread pool.

## Defects found and fixed

None found by the benchmark; no `perf:` commits in this task.

## Raw output

```
# TUI benchmarks (headless Terminal.Gui ANSI driver, 80×24), 2026-12-16 15:55
# .NET 10.0.16, 20 logical CPUs, GC server=False, data /home/martin/.cache/loglens-bench

## 1 GiB file: 1,073,741,889 bytes (generated and warmed in 2 s)
first screen (LogDocument.Open → 23 rows drawn): n=10 mean 4.90 ms, median 4.05, p95 11.76, min 3.64, max 11.76; target ≤ 200 ms
  premise: index not complete when the first screen was drawn in 10 of 10 runs (the page comes from the lines known so far)
G while indexing (key press → last screen of the file drawn): n=10 mean 3.65 ms, median 3.29, p95 6.92, min 3.21, max 6.92; target ≤ 200 ms
  premise: index not complete at the key press in 10 of 10 runs (only those are in the figures), still not complete when the screen was drawn in 10; end mode (rows read from bytes) at that point in 10
lines 9,345,653
jump to a random line (100 jumps, to the row drawn): n=100 mean 2.47 ms, median 2.20, p95 3.00, min 2.11, max 17.16; target (reported)
loglens view process under script -qec: start → first log line in the output (/home/martin/ClaudeAI/LogLens/publish/loglens): n=10 mean 327.86 ms, median 330.96, p95 341.17, min 317.64, max 341.17; target (reported)
  … → exit after q: n=10 mean 445.17 ms, median 447.11, p95 457.85, min 433.20, max 457.85; target (reported)

## 10 GiB file: 10,737,419,137 bytes (generated and warmed in 16 s)
first screen (LogDocument.Open → 23 rows drawn): n=5 mean 5.35 ms, median 3.48, p95 13.12, min 3.17, max 13.12; target ≤ 200 ms
  premise: index not complete when the first screen was drawn in 5 of 5 runs (the page comes from the lines known so far)
G while indexing (key press → last screen of the file drawn): n=5 mean 2.85 ms, median 2.82, p95 2.96, min 2.78, max 2.96; target ≤ 200 ms
  premise: index not complete at the key press in 5 of 5 runs (only those are in the figures), still not complete when the screen was drawn in 5; end mode (rows read from bytes) at that point in 5
lines 93,454,414
jump to a random line (100 jumps, to the row drawn): n=100 mean 2.47 ms, median 2.15, p95 2.94, min 2.07, max 13.32; target (reported)
loglens view process under script -qec: start → first log line in the output (/home/martin/ClaudeAI/LogLens/publish/loglens): n=10 mean 325.18 ms, median 324.48, p95 336.88, min 315.28, max 336.88; target (reported)
  … → exit after q: n=10 mean 441.81 ms, median 442.88, p95 452.66, min 431.97, max 452.66; target (reported)
```
