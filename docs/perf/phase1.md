# Phase 1 performance results

Date: 2026-12-10. Branch `phase1-core`.

## Machine

| | |
|---|---|
| CPU | 12th Gen Intel(R) Core(TM) i7-12700H (14 cores: 6 P + 8 E, 20 threads, max 4.7 GHz) |
| RAM | 30 GiB |
| Disk | Samsung PM9A1 NVMe, 1 TB (ext4 root; files in `$HOME/.cache/loglens-bench`) |
| OS | Ubuntu 26.04.1 LTS, Linux 7.0.0-44-generic |
| .NET | SDK 10.0.405, runtime 10.0.16, x64 RyuJIT x86-64-v3 (AVX2), Concurrent Workstation GC |
| BenchmarkDotNet | 0.15.8, `SimpleJob(launchCount: 1, warmupCount: 1, iterationCount: 5)`, `[MemoryDiagnoser]` |

The benchmark process ran without high priority ("Permission denied"); the laptop was otherwise idle.

## Method

- Test data: `LogGen` (log4net format, UTF-8, LF, seed 1), 1 GiB target, 1,073,741,889 bytes,
  9,345,653 lines (about 7.06 M records, 5 % ERROR each followed by a 3–10 line stack trace),
  created in each benchmark class's `[GlobalSetup]` in `LOGLENS_DATA_DIR`
  (default `$HOME/.cache/loglens-bench`), read once to warm the OS cache, deleted in `[GlobalCleanup]`.
  Warm cache means these are in-memory throughput figures (the targets are stated for warm cache).
- Search patterns: literal `Timeout` (176,418 hits), ignore-case `timeout` (176,418 hits),
  regex `ERROR.*Timeout` (88,209 hits). Searches use `SearchEngine.CountAsync` (default:
  20 workers, 8 MiB chunks) on a document indexed in `[GlobalSetup]`.
- Open benchmark: `LogDocument.Open` + `ReadLineAt(0)` + `Dispose` (dispose stops the indexing
  that open started, so the figure is an upper bound for "first line readable").
- Throughput = file size / mean time. GiB/s uses 2^30 bytes; GB/s and MB/s use 10^9 / 10^6.

Command: `dotnet run -c Release --project benchmarks/LogLens.Benchmarks -- --filter '*'`

## Results vs targets

| Metric | Target | Before | After | Status |
|---|---|---|---|---|
| Indexing (`IndexWholeFile`) | ≥ 1 GB/s | 175.0 ms = 6.14 GB/s (5.71 GiB/s) | 176.5 ms = 6.08 GB/s (5.67 GiB/s) | PASS |
| Literal case-sensitive | ≥ 1 GB/s | 848.5 ms = 1.27 GB/s (1.18 GiB/s) | 58.04 ms = 18.5 GB/s (17.2 GiB/s) | PASS |
| Literal ignore case | (≥ 1 GB/s, literal) | 7,341.8 ms = 146 MB/s | 78.57 ms = 13.7 GB/s (12.7 GiB/s) | PASS (was a miss) |
| Simple regex `ERROR.*Timeout` | ≥ 200 MB/s | 7,612.5 ms = 141 MB/s | 621.31 ms = 1.73 GB/s (1.61 GiB/s) | PASS (was a miss) |
| Open + first line | ≤ 200 ms | 0.279 ms | 0.303 ms | PASS |

Re-check after the final-review fixes (bounded search memory, count-only `CountAsync`,
same machine and method, `--filter '*Search*'`): literal case-sensitive 54.56 ms = 19.7 GB/s,
ignore case 76.15 ms = 14.1 GB/s, regex 624.50 ms = 1.72 GB/s: unchanged within noise, all PASS.

### Large-file test (`LargeFileTests`, opt-in)

`LOGLENS_LARGE_TESTS=1 dotnet test --project tests/LogLens.Core.Tests -- --filter-class "*LargeFileTests"`
(PASS, about 22 s including generation). 5 GiB LogGen file with `--long-lines` (seed 12):

| | |
|---|---|
| Size | 5,368,709,244 bytes (> 4 GiB: 64-bit offsets) |
| Lines | 46,262,632 = counted LF total |
| Index time (open → index complete) | 1.02 s = 4.91 GiB/s (Release) |
| Managed heap after indexing, document open (`GC.GetTotalMemory(true)`) | 70,939,160 B |
| Limit 64 MiB + 4 B × lines | 252,159,392 B — PASS |

Also checked: last line is the LogGen end marker, a line beyond 4 GiB starts after an LF and
contains the probed offset, a literal search finds exactly the end-marker line.

## Defects found and fixed

The first run missed the regex target (141 MB/s < 200 MB/s) and was far below the literal
target for ignore case (146 MB/s); case-sensitive literal passed only narrowly (1.27 GB/s on
20 threads). Cause, from the code paths and the allocation profile (3.3 GB allocated per 1 GiB
search, Gen2 collections in every search):

1. `SearchEngine` decoded every line for ignore-case and regex searches through
   `ITextDocument.GetLine`: two index lookups, a 4 KiB read and a new string per line.
2. Every read went through `BlockCache`, whose single lock was held during inner I/O and copies,
   so all 20 workers serialized on it; each cache miss allocated a new 64 KiB block, and a bulk
   scan churned (evicted) the whole 64 MiB cache.
3. Case-sensitive literal hits re-read their line through `GetLine` (cache traffic as in 2).
4. One `Regex` shared by 20 threads: .NET caches one runner per instance, so concurrent callers
   allocated a new runner per call (2 GB per search after fixes 1–2).

Fixes (commit 994f062 `perf(core): parallel-friendly block cache and buffered line search`; all existing tests green, new tests added):

- `BlockCache`: the lock guards bookkeeping only; inner reads and copies run outside it (block
  arrays are immutable once inserted; a version counter keeps a miss that raced an invalidation
  out of the cache). Whole uncached blocks of a large read are read straight into the caller's
  buffer and not cached.
- `SearchEngine`: the decoded-line path reads 1 MiB buffers, splits lines at LFs and decodes
  each into a reused pooled char buffer (grown only for long lines); the literal path decodes a hit's line from the buffer when the
  buffer holds it. Both fall back to `GetLine` for lines longer than the buffer.
- `LineMatcher`: matches on spans; regex instances are pooled per concurrent caller.

Intermediate run (fixes 1 and 2 only): literal 636.5 ms / 1,075 MB allocated, ignore case
78.2 ms, regex 603.9 ms / 2,048 MB allocated — which led to fixes 3 and 4.

## Raw BenchmarkDotNet summaries

### Before (commit 3e2383f Core)

```
BenchmarkDotNet v0.15.8, Linux Ubuntu 26.04.1 LTS (Resolute Raccoon)
12th Gen Intel Core i7-12700H 0.40GHz, 1 CPU, 20 logical and 14 physical cores
.NET SDK 10.0.405
  [Host]     : .NET 10.0.16 (10.0.16, 10.0.1626.57010), X64 RyuJIT x86-64-v3
  Job-KZAPPQ : .NET 10.0.16 (10.0.16, 10.0.1626.57010), X64 RyuJIT x86-64-v3

IterationCount=5  LaunchCount=1  WarmupCount=1

| Method         | Mean     | Error    | StdDev  | Gen0     | Gen1     | Gen2     | Allocated |
|--------------- |---------:|---------:|--------:|---------:|---------:|---------:|----------:|
| IndexWholeFile | 175.0 ms | 21.47 ms | 3.32 ms | 666.6667 | 666.6667 | 666.6667 |  15.07 MB |

| Method               | Mean     | Error    | StdDev   | Gen0     | Gen1     | Gen2     | Allocated |
|--------------------- |---------:|---------:|---------:|---------:|---------:|---------:|----------:|
| OpenAndReadFirstLine | 279.2 us | 171.9 us | 44.65 us | 465.8203 | 453.6133 | 451.1719 |   2.18 MB |

| Method               | Mean       | Error    | StdDev   | Gen0        | Gen1        | Gen2       | Allocated |
|--------------------- |-----------:|---------:|---------:|------------:|------------:|-----------:|----------:|
| LiteralCaseSensitive |   848.5 ms | 124.3 ms | 32.27 ms | 115000.0000 | 114000.0000 | 25000.0000 |   1.05 GB |
| LiteralIgnoreCase    | 7,341.8 ms | 296.3 ms | 76.95 ms | 304000.0000 | 163000.0000 | 23000.0000 |   3.22 GB |
| SimpleRegex          | 7,612.5 ms | 126.2 ms | 32.76 ms | 314000.0000 | 169000.0000 | 25000.0000 |    3.3 GB |
```

### After

```
BenchmarkDotNet v0.15.8, Linux Ubuntu 26.04.1 LTS (Resolute Raccoon)
12th Gen Intel Core i7-12700H 0.40GHz, 1 CPU, 20 logical and 14 physical cores
.NET SDK 10.0.405
  [Host]     : .NET 10.0.16 (10.0.16, 10.0.1626.57010), X64 RyuJIT x86-64-v3
  Job-KZAPPQ : .NET 10.0.16 (10.0.16, 10.0.1626.57010), X64 RyuJIT x86-64-v3

IterationCount=5  LaunchCount=1  WarmupCount=1

| Method         | Mean     | Error    | StdDev  | Gen0     | Gen1     | Gen2     | Allocated |
|--------------- |---------:|---------:|--------:|---------:|---------:|---------:|----------:|
| IndexWholeFile | 176.5 ms | 18.32 ms | 4.76 ms | 666.6667 | 666.6667 | 666.6667 |  15.07 MB |

| Method               | Mean     | Error    | StdDev   | Gen0     | Gen1     | Gen2     | Allocated |
|--------------------- |---------:|---------:|---------:|---------:|---------:|---------:|----------:|
| OpenAndReadFirstLine | 303.0 us | 132.4 us | 34.39 us | 535.1563 | 521.9727 | 520.0195 |   2.47 MB |

| Method               | Mean      | Error     | StdDev   | Gen0      | Gen1      | Gen2     | Allocated |
|--------------------- |----------:|----------:|---------:|----------:|----------:|---------:|----------:|
| LiteralCaseSensitive |  58.04 ms |  4.167 ms | 0.645 ms | 1250.0000 |  625.0000 |        - |  13.68 MB |
| LiteralIgnoreCase    |  78.57 ms |  8.868 ms | 1.372 ms | 4714.2857 | 4571.4286 | 857.1429 |  42.12 MB |
| SimpleRegex          | 621.31 ms | 31.759 ms | 8.248 ms | 3000.0000 | 2000.0000 |        - |  33.79 MB |
```

(The "0.40GHz" in the BenchmarkDotNet header is the idle frequency it sampled.)
