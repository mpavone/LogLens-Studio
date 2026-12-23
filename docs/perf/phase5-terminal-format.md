# Phase 5 performance results (terminal formatted view, `loglens format`)

Date: 2026-12-23. Branch `phase5-tui-format`, Release build.

## Machine

| | |
|---|---|
| CPU | 12th Gen Intel(R) Core(TM) i7-12700H (14 cores, 20 threads) |
| RAM | 30 GiB |
| Disk | NVMe SSD (ext4), files under the repository's scratch folder (not tmpfs) |
| OS | Ubuntu 26.04.1 LTS, Linux 7.0.0-56-generic |
| .NET | SDK 10, runtime 10.0.16, x64 |

The laptop was otherwise idle; the files were in the OS cache (just generated).

## Method

- Data: `tools/LogGen`, seed 1, `--size 1GB` (1,073,741,824 bytes target):
  `--format json-doc` (`big.json`, 1,073,741,902 bytes), `--format xml-doc` (`big.xml`, 1,073,742,361 bytes),
  `--format jsonl` (`big.jsonl`, 1,073,742,045 bytes). Deleted after the measurements.
- `loglens format <file> > /dev/null` with `/usr/bin/time -v`, 3 runs each: wall-clock time and "Maximum resident
  set size". MB/s is the source size (1,073,741,9xx bytes) over the wall time, start-up included (decimal MB).
  The output is 1,333,660,084 bytes for the JSON file.
- First formatted screen after `P` on `big.jsonl`: a throwaway headless test (80 x 30 screen, same harness as
  `FormattedViewTests.FirstFormattedScreen_WithinBudget`, not committed): open the file, wait for the source
  rows, inject `P`, and stop the clock when the formatted view is shown and rows 0 and 27 have text. Run 3
  times with the index complete before `P` and 3 times without waiting for it. The committed test measures the
  same on a 200 MB JSON file; it was run with `LOGLENS_TEST_TIME_SCALE=1` (bound 200 ms) 3 times.
- Format line on a 1 MB payload: `FormatLinePaneTests.J_1MBPayload_WithinBudget` with `LOGLENS_TEST_TIME_SCALE=1`
  (bound 100 ms: the key press to the pane on screen, headless), 3 runs; and a throwaway direct timing of
  `PayloadFormatter.TryFormat` on the same 1,000,000-character line (6 calls in one process, two runs).

## Results

| Measurement | Result | Target (spec) |
|---|---|---|
| `loglens format` 1 GiB JSON, wall time (3 runs) | 2.31 / 2.34 / 2.34 s = **about 460 MB/s** | at least 150 MB/s |
| `loglens format` 1 GiB XML, wall time (3 runs) | 2.87 / 3.00 / 2.95 s = **about 365 MB/s** | at least 150 MB/s |
| Peak working set, JSON | 56.8 / 56.5 / 56.8 MB (max RSS) | bounded |
| Peak working set, XML | 65.5 / 65.7 / 66.2 MB (max RSS) | bounded |
| First formatted screen after `P`, 1 GiB JSON Lines, index complete | 47 / 50 / 51 ms | at most 200 ms |
| First formatted screen after `P`, 1 GiB JSON Lines, index not waited for | 44 / 49 / 50 ms | at most 200 ms |
| First formatted screen after `P`, 200 MB JSON (existing test) | 42 / 43 / 43 ms | at most 200 ms |
| Format line, 1 MB payload, `J` to pane (existing test) | passes at scale 1 (3 of 3; bound 100 ms) | at most 100 ms |
| `PayloadFormatter.TryFormat`, 1 MB payload | 50 ms first (JIT) then 31-41 ms | at most 100 ms |

All targets are met. Notes: the throughput includes process start-up and reading the file from the OS cache;
on a cold disk the read speed bounds it. The formatted view of a 1 GiB JSON Lines file shows its first
screen before the file has been indexed or formatted, since only the first records are needed.
