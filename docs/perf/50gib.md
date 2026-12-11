# Performance on a 50 GiB log (GUI and CLI)

Date: 2026-12-11. Branch `phase3-gui`.

The phase reports measure files of up to 10 GiB, which fit in the operating system's file cache. This
report measures a file larger than the machine's memory, so every full pass reads the disk.

## Machine and data

Same machine as [Phase 1](phase1.md): Intel i7-12700H (20 threads), **30 GiB RAM**, Samsung PM9A1
NVMe (ext4), Ubuntu 26.04.1, Linux 7.0.0-48, .NET 10.0.16. The desktop session was in use.

Test file: `LogGen` (log4net, UTF-8, LF, seed 1), target 50 GiB:

| | |
|---|---|
| Size | 53,687,091,294 bytes (50.0 GiB) |
| **Lines** | **467,282,698** |
| Longest line | 141 bytes |
| Generation | 58–81 s (630 MiB/s) |

The file is larger than the RAM (30 GiB), so the "warm-up" read of the benchmark cannot keep it in the
cache: indexing and full searches read it from disk.

## GUI (LogLens Studio)

Command (the headless benchmark of [phase3.md](phase3.md), same method):

```
dotnet run -c Release --project benchmarks/LogLens.Benchmarks -- gui --sizes 50
```

| Metric | Target | 50 GiB | 10 GiB, in cache ([phase3.md](phase3.md)) | Status |
|---|---|---|---|---|
| Lines | — | 467,282,698 | 93,454,414 | |
| `OpenAsync` alone (mean) | — | 0.92 ms | 0.77 ms | |
| First frame, view (mean / p95) | ≤ 200 ms | 9.09 / 10.95 ms | 7.6 / 8.7 ms | PASS |
| First frame, headless end-to-end (mean / p95) | (≤ 200 ms) | 38.4 / 42.3 ms | 29.4 / 37.5 ms | PASS |
| Full indexing (open → index complete) | — | 37,889 ms = 1.42 GB/s | 1,854 ms = 5.79 GB/s | |
| Jump to a random line, view (mean / p95) | ≤ 16 ms | 4.08 / 5.53 ms | 3.85 / 4.89 ms | PASS (view figure) |
| Jump, headless end-to-end (mean / p95) | ≤ 16 ms | 25.3 / 27.7 ms | 27.1 / 31.4 ms | MISS headless (see phase3.md) |
| Scroll one page, view (mean / p95) | ≤ 16 ms | 1.48 / 3.73 ms | 1.30 / 2.00 ms | PASS (view figure) |
| Scroll one page, headless end-to-end (mean / p95) | ≤ 16 ms | 23.9 / 26.8 ms | 25.3 / 27.6 ms | MISS headless (see phase3.md) |
| Managed memory after indexing | ≤ 64 MiB + 4 B/line + UI = 1,936 MB | 680 MB (1.45 B/line) | 136 MB | PASS |
| … after jumps and page scrolls | same | 694 MB | 123 MB | PASS |
| … after 5 find-all runs | same | 778 MB | 207 MB | PASS |
| Find all `for order 42`: hits, mean time | — | 48,961 lines, 13,845 ms (3.9 GB/s) | 9,766 lines, 1,004 ms | |
| UI dispatcher latency during find all, p95 (max) | p95 ≤ 50 ms | 21.6 ms (44.4) | 41.0 ms (57.1) | PASS |

The first frame, jumps and scrolling do not depend on the file size: they read only the visible lines.
Memory is the line index (1.45 bytes per line) plus the 64 MiB block cache, as designed.

## CLI (`loglens`)

Whole processes (start-up included), output to `/dev/null`, wall time and peak resident memory
measured with `/usr/bin/time`. Script: generate the file, then run each command 2–3 times.

| Command | Wall time (each run) | Peak RSS | Notes |
|---|---|---|---|
| `head -n 10` | 0.08 / 0.07 / 0.07 s | 45 MB | Does not wait for the index. |
| `stats` | 37.99 / 38.22 s | 710 MB | Indexing time reported: 37,650 ms. |
| `tail -n 10` | 38.30 / 37.31 / 37.69 s | 713 MB | Waits for the full index. |
| `lines 250000000-250000010` | 38.89 / 39.08 s | 714 MB | Waits for the index up to the line. |
| `search -c 'for order 42'` | 51.54 / 51.70 s | 899 MB | 48,961 matches (same as the GUI). |
| `search -c -E 'ERROR .* for order 42[0-9]{4}'` | 82.01 / 81.50 s | 902 MB | 44,046 matches. |

## Findings

1. **Navigation and memory scale as designed.** A 50 GiB file opens in under 10 ms, jumps and scrolls
   take the same time as on 1 GiB, and memory grows only with the number of lines (680 MB for
   467 million lines). The UI stays responsive during a 14 s find all.
2. **Indexing from disk is slower than the disk.** 1.42 GB/s, while a find all over the same file
   reads it at 3.9 GB/s. Not yet investigated; a likely cause is that the indexer reads with a single
   sequential stream while the search reads in parallel. To investigate.
3. **CLI `tail` and `lines` wait for the whole index.** `tail -n 10` takes 38 s on this file, though
   it needs only the end of the file; a deep `lines` range also waits for the index to reach it.
   Candidate improvement: read the end of the file backwards for `tail` (as `head` reads the start).
4. **CLI `search` is about 4× slower than the GUI's find all** (51.6 s against 13.8 s for the same
   pattern and matches). The CLI timing is consistent with a full indexing pass (~38 s) followed by
   the search pass (~14 s), so the file is read twice from disk. Not yet verified in the code.
   Candidate improvement: search without waiting for the index, counting lines while scanning.

On files that fit in the cache (phase reports, up to 10 GiB) findings 2–4 cost little; they matter when
the file is larger than the memory.
