# Phase 5 performance results (formatted view, folding)

Date: 2026-12-23. Branch `phase5-folding`, Release build.

Phase 5 is the formatted view (JSON, JSON Lines, XML, YAML, CSV grid) and expand / collapse (folding). Its numbers
are in three places:

| Part | Where |
|---|---|
| Terminal formatted view and `loglens format` (first formatted screen, throughput, memory) | [phase5-terminal-format.md](phase5-terminal-format.md) |
| Studio formatted view, YAML view, CSV grid | covered by tests with time bounds, not by a benchmark table: the formatting engine the Studio view runs on is a Core test (`FormattingSessionTests.Start_FirstScreenFast`: the first 50 formatted lines of a 200 MB JSON file in at most 200 ms), the Studio tests bound the YAML view's page down and the CSV grid's first screen, page down and search. No separate Studio benchmark table was recorded in phase 5. The Studio text view itself is measured in [phase3.md](phase3.md) |
| Folding (collapse, levels, summaries) | this file, below |

## Machine

Same machine as [phase5-terminal-format.md](phase5-terminal-format.md): 12th Gen Intel(R) Core(TM) i7-12700H
(14 cores, 20 threads), 30 GiB RAM, NVMe SSD (ext4), Ubuntu 26.04.1 LTS, Linux 7.0.0-56-generic, .NET SDK 10,
runtime 10.0.16, x64, workstation GC. The laptop was otherwise idle; files were in the OS cache.

## Method (folding)

- Data: `tools/LogGen`, seed 1, `--size 1GB`: `--format json-doc` (1,073,741,902 bytes) and `--format jsonl`
  (1,073,742,045 bytes). Both were formatted by the real `FormattingSession` (indent 2) into the private copy and its
  `.depth` file. The JSON copy has 37,093,703 lines (1,333,660,084 bytes); the JSON Lines copy 42,562,638 lines
  (1,191,118,840 bytes, 5,287,376 records).
- Program: a throwaway console program (not in the repository) over `LogLens.Core`: the copy as a `LogDocument`
  (index complete), `CopyDepthSource` on its `.depth` file, `FoldingRowSource`, `FoldSummaries`. It is the model
  Studio and the terminal viewer use for the rows, without a window. The JSON Lines run formats in the same process
  and uses the copy's `RecordMap` for the record separator test, as the terminal viewer does.
- An unfolded `FoldingRowSource` is made first and its scan is waited for; the clock starts at
  `SetState(...)` ("first row": `SetState` and `DocumentLine(0)` back, which is what the first screen needs; the
  rows it shows are then already counted). "Total scan" is until `ScanProgress` is 1.
- Memory: the process RSS (`/proc/self/status`, `VmRSS`) after a full GC with the copy open and no folding is the
  "unfolded baseline"; a thread samples RSS every 2 ms during the fold and the summary, and the table shows the
  highest sample over the baseline (it includes the unfolded source made first). `Maximum resident set size` of
  `/usr/bin/time -v` for the whole process is given too (it includes opening and indexing the copy).
- Random access: `DocumentLine` of 1,000 random rows (seed 42) after the scan; median and 95th percentile.
- Summary: `FoldSummaries.SuffixOf(line)` until the final text; the time from the first call.
- 3 runs each; the figures are the three runs, in order.

## Results

| Measurement | Result (3 runs) | Target |
|---|---|---|
| Collapse the root of the 1 GiB JSON copy (37.1 M lines): time to the one row | 7.1 / 7.4 / 6.8 ms (`SetState` and the first row) | first screen after a fold at most 200 ms |
| ... whole scan to the end of the copy | 119 / 122 / 119 ms | |
| ... memory over the unfolded baseline | 17.0 / 17.9 / 17.6 MB (baseline 85.6 MB; whole process max RSS 109.7 / 113.7 / 109.9 MB) | at most 32 MB more |
| JSON, level 1 (`z 1`), level 2 (`z 2`), level 4 (`z 4`), first row | 0.7 / 0.4 / 0.4 ms; 0.4 / 0.4 / 0.4 ms; 0.6 / 0.4 / 0.3 ms | at most 200 ms |
| JSON, level 4 (37.1 M rows, nothing hidden), whole scan; memory over baseline | 139 / 134 / 112 ms; 22.1 / 21.8 / 22.0 MB | at most 32 MB more |
| JSON, `DocumentLine` of 1,000 random rows (level 4, 37.1 M rows), median / p95 | 30.6 / 22.9 / 28.9 us; 37.9 / 40.9 / 36.6 us | |
| JSON Lines (1 GiB, 42.6 M lines), level 1, first row (the first screen) | 25.9 / 26.3 / 26.1 ms | at most 200 ms |
| ... whole scan (5,287,376 rows left) | 2.10 / 2.10 / 2.14 s | |
| ... memory over the unfolded baseline | 17.8 / 14.5 / 14.4 MB (baseline 137.7 / 141.5 / 141.0 MB; whole process max RSS 157.9 / 157.4 / 156.8 MB) | at most 32 MB more |
| ... `DocumentLine` of 1,000 random rows after the scan, median / p95 | 1.31 / 1.32 / 1.33 ms; 1.40 / 1.45 / 1.41 ms | |
| Summary of the root node of the JSON copy (37.1 M lines): `{ … 1 key }`, time to the final text | 35 / 35 / 35 ms | |
| Summary of the array inside it: ` … 5,261,631 items ]`, time to the final text; memory over baseline | 27 / 27 / 27 ms; 23.3 / 26.9 / 23.2 MB | at most 32 MB more |

All targets are met. Notes:

- The summary and the scan walk the `.depth` file (one byte per line), not the text, so the whole of a node of
  37 million lines is found in about 30 ms with the file in the OS cache; on a cold disk the 37 MB read bounds it.
  A node of exactly 10,000,000 lines was not measured: the nodes measured are larger (37.1 M lines), and the
  first answer of `SuffixOf` is the placeholder ` …` which shows `… NN%` progress while the final text is not known.
- The first row of the JSON Lines fold (26 ms) is higher than the JSON one (7 ms) because the first 65,536-line
  block is scanned on the calling thread and every collapsed record asks the record map whether the line after it is
  a separator; the same cost makes the whole JSON Lines scan 2.1 s against 0.12 s. It is still far under 200 ms, and
  the view is usable while the rest is scanned.
- Random access in the JSON Lines view is 1.3 ms per row against 0.03 ms in the JSON view, for the same reason
  (rows are found by rescanning at most one checkpoint interval, and each record asks the record map).
- Level digits: `z 1` is `WithLevel(0)` (Ruling M5-1: 1 shows only the top level, in JSON Lines one line per
  record). In the 1 GiB JSON copy level 1 is the one row of the root, level 2 three rows, and level 4 shows every
  line.
- The three runs are separate processes, so each first fold includes the JIT of the folding code. The copy was
  complete in all runs: folding while the copy is still being written (first screen during formatting) is covered
  by the tests, not measured here.
