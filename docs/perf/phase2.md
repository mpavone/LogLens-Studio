# Phase 2 performance results (CLI)

Date: 2026-12-10. Branch `phase2-cli`.

## Machine

Same machine as [Phase 1](phase1.md):

| | |
|---|---|
| CPU | 12th Gen Intel(R) Core(TM) i7-12700H (14 cores: 6 P + 8 E, 20 threads, max 4.7 GHz) |
| RAM | 30 GiB |
| Disk | Samsung PM9A1 NVMe, 1 TB (ext4 root; files in `$HOME/.cache/loglens-bench`) |
| OS | Ubuntu 26.04.1 LTS, Linux 7.0.0-44-generic |
| .NET | SDK 10.0.405, runtime 10.0.16, x64 RyuJIT x86-64-v3 (AVX2), Concurrent Workstation GC |
| BenchmarkDotNet | 0.15.8, `SimpleJob(launchCount: 1, warmupCount: 1, iterationCount: 5)`, `[MemoryDiagnoser]` |

The laptop was otherwise idle during the recorded runs.

## Method

- Benchmarks: `benchmarks/LogLens.Benchmarks/CliBenchmarks.cs` (1 GiB file) and `CliHeadBenchmarks.cs`
  (5 GiB file). Each invocation runs the real command in-process through
  `CliApp.RunAsync(args, CliConsole, ct)`, so it opens the file, indexes it (where the command needs the
  index) and closes it, like a real run minus process start-up.
- Output: `CliSink` gives the command the same stdout as `Program.cs`: a UTF-8 `StreamWriter` with a
  64 KiB buffer, AutoFlush off, flushed at the end. It writes into a stream that discards the bytes
  (the equivalent of `> /dev/null`, so decoding, formatting and UTF-8 encoding are measured, I/O is not),
  counts them and records when the first bytes arrive.
- Test data: `LogGen` (log4net format, UTF-8, LF, seed 1), created in each class's `[GlobalSetup]` in
  `LOGLENS_DATA_DIR` (default `$HOME/.cache/loglens-bench`), read once to warm the OS cache, deleted in
  `[GlobalCleanup]`:
  - 1 GiB target: 1,073,741,889 bytes, 9,345,653 lines (same file as Phase 1).
  - 5 GiB target: 5,368,709,164 bytes.
- Search patterns, chosen from the generated file to hit about 0.01 % of the lines:
  - literal `for order 42` (in "Timeout after … ms calling payment-service for order 42…"):
    914 matching lines of 9,345,653 = 0.0098 %;
  - regex `ERROR .* for order 42[0-9]{4}`: 810 matching lines (0.0087 %).
  Counts checked with `grep -c` and `loglens search -c`.
- `head`: `head -n 10` on the 5 GiB file. The 10 lines fit in the 64 KiB stdout buffer, so the first
  output is the flush when the command ends, which happens before the document is closed. Two figures:
  the BenchmarkDotNet mean is the whole command including closing the file (closing stops the indexing
  that opening started), an upper bound; "first output" is a Stopwatch from the start of `RunAsync` to
  the first bytes reaching the sink, recorded in every invocation (pilot and warm-up included) and
  printed at cleanup.
- Throughput = file size / mean time. GiB/s uses 2^30 bytes; GB/s and MB/s use 10^9 / 10^6.

Command: `dotnet run -c Release --project benchmarks/LogLens.Benchmarks -- --filter '*Cli*'`

## Results vs targets

| Metric | Target | Before | After | Status |
|---|---|---|---|---|
| `lines` whole 1 GiB file (`Lines_WholeFile`) | ≥ 300 MB/s | 7,012.7 ms = 153 MB/s | 666.6 ms = 1.61 GB/s (1.50 GiB/s) | PASS (was a miss) |
| `search` literal, few hits (`Search_Literal_FewHits`) | ≥ 1 GB/s | 254.8 ms = 4.21 GB/s | 263.3 ms = 4.08 GB/s (3.80 GiB/s) | PASS |
| `search -E`, few hits (`Search_Regex_FewHits`) | ≥ 200 MB/s (Phase 1 regex target) | 825.1 ms = 1.30 GB/s | 824.7 ms = 1.30 GB/s (1.21 GiB/s) | PASS |
| `head` first output, 5 GiB (`Head_On5GB_FirstOutput`) | ≤ 300 ms | whole command 1.341 ms; first output mean 0.423 ms, max 23.1 ms | whole command 1.285 ms; first output mean 0.400 ms (min 0.039, max 23.1 ms over 4,609 invocations) | PASS |

The `search` and `head` changes between "before" and "after" are noise: the fix touched only `lines`.
The 23 ms maximum of `head` is most likely the first, not yet JIT-compiled invocation.

`search` figures include indexing the file (about 175 ms of the 263 ms, see Phase 1
`IndexWholeFile`): the CLI needs the index for line numbers and context. The literal search itself
runs at Core speed (Phase 1: 58 ms per GiB).

### Whole process (for reference)

The built executable (`src/LogLens.Cli/bin/Release/net10.0/loglens`, JIT, output to `/dev/null`,
same files, wall time with `/usr/bin/time`, three to five runs each): `head` on the 5 GiB file 0.07 s
(including .NET start-up); `lines` 1 GiB 0.99–1.04 s (≈ 1.05 GB/s); literal search 0.42–0.43 s; regex
search 1.28–1.32 s. Process start-up and JIT add about 0.1–0.35 s to the in-process figures; every
target still holds.

## Defect found and fixed

`lines` missed its target by half (153 MB/s < 300 MB/s). Cause (Stopwatch experiments on the same
1 GiB file, document indexed, 9.35 M lines):

| Experiment (per line, × 9.35 M) | Time |
|---|---|
| `TryGetLine(i, int.MaxValue)` loop alone | 6.6 s |
| `ReadBytes` of 114 bytes through the block cache | 3.7 s |
| `RandomAccess.GetLength` on the file handle | 1.5 s |
| `Encoding.UTF8.GetString` of 114 bytes | 0.23 s |

So the per-line cost (about 700 ns) was the read path, not output: every `TryGetLine` asks the block
cache for 4 KiB (two lock round-trips, a reader/writer lock and an `fstat` for the file length, LRU
bookkeeping), copies them, then allocates a string (3.3 GB allocated per run, 24,000 Gen2 collections).

Fix (commit 34027f8 `perf(cli): lines streams whole ranges through Core LineStreamer`):
`LineStreamer.ReadLines(doc, firstLine, count, onLine)` in Core reads the document in 1 MiB buffers,
splits them at LFs and decodes each line into a reused char buffer passed to the callback as a span: no
per-line cache lookup, index lookup or string. The text is exactly `GetLine(line, int.MaxValue).Text`
(CR+LF and LF stripped, all encodings; a line longer than the buffer is read whole through `GetLine`),
the same technique `SearchEngine` uses for decoded-line search. `lines` (and `view` / bare file) use it
for every range. Tests: `LineStreamerTests` (14, compared with `GetLine` across encodings, line endings,
buffer sizes down to 4 bytes, ranges, long lines, early stop, cancellation); all Core and CLI tests green.
Result: 10.5× faster, allocation down from 3,293 MB to 80 MB per GiB, output byte-identical to the
input file (`loglens lines f | cmp - f`).

`head`, `tail` (few lines) and `search` (few hits; context lines) still read single lines through
`TryGetLine`, which is fine at their volumes.

## Raw BenchmarkDotNet summaries

### Before (commit 6ad28bf CLI, with the new benchmark classes)

```
BenchmarkDotNet v0.15.8, Linux Ubuntu 26.04.1 LTS (Resolute Raccoon)
12th Gen Intel Core i7-12700H 0.40GHz, 1 CPU, 20 logical and 14 physical cores
.NET SDK 10.0.405
  [Host]     : .NET 10.0.16 (10.0.16, 10.0.1626.57010), X64 RyuJIT x86-64-v3
  Job-KZAPPQ : .NET 10.0.16 (10.0.16, 10.0.1626.57010), X64 RyuJIT x86-64-v3

IterationCount=5  LaunchCount=1  WarmupCount=1

| Method                 | Mean       | Error     | StdDev   | Gen0        | Gen1        | Gen2       | Allocated  |
|----------------------- |-----------:|----------:|---------:|------------:|------------:|-----------:|-----------:|
| Lines_WholeFile        | 7,012.7 ms | 271.27 ms | 70.45 ms | 297000.0000 | 161000.0000 | 24000.0000 | 3293.49 MB |
| Search_Literal_FewHits |   254.8 ms |  23.47 ms |  6.10 ms |  12000.0000 |  11000.0000 |  2000.0000 |  136.06 MB |
| Search_Regex_FewHits   |   825.1 ms |  23.32 ms |  6.06 ms |  12000.0000 |  11000.0000 |  2000.0000 |  130.36 MB |

| Method                 | Mean     | Error     | StdDev    | Gen0     | Gen1     | Gen2     | Allocated |
|----------------------- |---------:|----------:|----------:|---------:|---------:|---------:|----------:|
| Head_On5GB_FirstOutput | 1.341 ms | 0.5094 ms | 0.1323 ms | 921.8750 | 921.8750 | 921.8750 |    3.5 MB |

// first output of head on 5 GiB: min 0.069 ms, mean 0.423 ms, max 23.133 ms over 4609 invocations
```

### After

```
BenchmarkDotNet v0.15.8, Linux Ubuntu 26.04.1 LTS (Resolute Raccoon)
12th Gen Intel Core i7-12700H 0.40GHz, 1 CPU, 20 logical and 14 physical cores
.NET SDK 10.0.405
  [Host]     : .NET 10.0.16 (10.0.16, 10.0.1626.57010), X64 RyuJIT x86-64-v3
  Job-KZAPPQ : .NET 10.0.16 (10.0.16, 10.0.1626.57010), X64 RyuJIT x86-64-v3

IterationCount=5  LaunchCount=1  WarmupCount=1

| Method                 | Mean     | Error    | StdDev   | Gen0       | Gen1       | Gen2      | Allocated |
|----------------------- |---------:|---------:|---------:|-----------:|-----------:|----------:|----------:|
| Lines_WholeFile        | 666.6 ms | 42.23 ms | 10.97 ms |  7000.0000 |  6000.0000 | 2000.0000 |  79.71 MB |
| Search_Literal_FewHits | 263.3 ms | 15.77 ms |  4.10 ms | 12000.0000 | 11000.0000 | 2000.0000 | 135.95 MB |
| Search_Regex_FewHits   | 824.7 ms | 71.04 ms | 18.45 ms | 12000.0000 | 11000.0000 | 2000.0000 | 130.35 MB |

| Method                 | Mean     | Error     | StdDev    | Gen0     | Gen1     | Gen2     | Allocated |
|----------------------- |---------:|----------:|----------:|---------:|---------:|---------:|----------:|
| Head_On5GB_FirstOutput | 1.285 ms | 0.7033 ms | 0.1826 ms | 916.0156 | 910.1563 | 910.1563 |   3.55 MB |

// first output of head on 5 GiB: min 0.039 ms, mean 0.400 ms, max 23.068 ms over 4609 invocations
```

(The "0.40GHz" in the BenchmarkDotNet header is the idle frequency it sampled.)
