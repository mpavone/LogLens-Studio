# LogLens: status at the end of phase 4 (terminal viewer)

Date: 2026-12-16. Branch `phase4-tui` (from `phase3-gui`). Not merged, not released.

## Done

- **Terminal viewer** (`src/LogLens.Cli/Tui`, Terminal.Gui 2.6.0): `loglens view <file>` and `loglens <file>`
  on a terminal, modelled on `less`. Scroll by line, page and half page, sideways scroll, go to line,
  forward and backward search (literal or regex, case, whole word, smart case), next / previous match,
  filtered view (`&`), find-all list (`L`), follow (`F`), line numbers (`-N`, `#`), mouse wheel, help.
  Options `-N`, `--lock`, `--encoding`. In a pipe, or with `LOGLENS_NO_TUI=1`, `view` prints the file as
  before. User guide: `docs/cli.md`.
- **`G` / `F` on a file still being indexed** show the real last lines at once (rows read from byte
  offsets); scrolling back from there needs no index.
- **Live filter in follow**: new matching lines are added as the file grows; a truncated or rotated file
  re-runs the filter.
- **Shared with Studio**: the row sources, the visible-line cache and the find-all accumulation moved to
  `LogLens.Core.Viewing` (Studio's behaviour is unchanged; its tests still pass).
- **Terminal handling**: restored on `q`, SIGTERM, SIGHUP and unhandled exceptions; Ctrl+C stops a search and
  never quits; exit 0, 2 on errors.
- **Tests**: 949 in the solution, 945 passed, 4 skipped, 0 failed.
- **Performance**: `docs/perf/phase4.md`. Headless, on 1 and 10 GiB: first screen 4.9 / 5.4 ms mean after
  the open, `G` while indexing 3.7 / 2.9 ms, jump to a random line 2.5 ms, all with the index incomplete
  where that matters (recorded in the benchmark). Process start-up of the published single-file
  `loglens view` under a pseudo-terminal: about 0.33 s to the first log line, 0.44 s to exit after `q`.
- **Benchmark**: `-- tui [--sizes 1,10] [--startup <loglens>]` in `benchmarks/LogLens.Benchmarks`.
- **Publish**: `dotnet publish src/LogLens.Cli -c Release -r linux-x64 --self-contained -p:PublishSingleFile=true`
  gives an 83 MB `loglens` (copied to the git-ignored `publish/`).

## Decisions (rulings)

- Detail decisions of each task are in the execution ledger and in the spec
  `docs/superpowers/specs/2026-12-11-tui-viewer-design.md` (marked **[call]**).
- The first back-scan window for end mode is 4 KiB (the plan said 64 KiB; 64 KiB measured about 540 ms for
  1,000 steps).
- `System.Text.Json` is pinned to 11.0.1 in `LogLens.Cli` (Terminal.Gui 2.6.0 pulls 11.0.0, which has an
  advisory and the build treats warnings as errors).
- This status file is dated 2026-12-16, the day it was written (the plan named 2026-12-11).

## To decide / verify

- **Start-up**: the first screen is drawn within 200 ms of the open by a wide margin (5 ms), but the process
  needs about 0.33 s to show it (about 190 ms of it before Terminal.Gui reaches the alternate screen). Native
  AOT / ReadyToRun stay in Phase 7.
- **Not verified on real systems**: a real SSH session, PuTTY, Windows Terminal, macOS Terminal, 16-colour
  terminals, window resizing in a real terminal, Shift+drag selection. The list is in `docs/cli.md`
  ("Manual checks"). Windows and macOS have never been run.
- `LongLine_WithAOneCharSearch_StillDrawsFast` (a wall-clock draw budget) failed about once in 25 runs
  under load; it must be made robust before merging.

## Known limitations (user-visible)

- On a narrow terminal the status line is cut at the right edge: `FOLLOW`, the filter or a notice can be
  hidden behind a long file name.
- The help screen is not paginated: on fewer than 20 rows its end is cut. Its Ctrl+C line says "stop a
  search" only.
- A line longer than the 64 KiB the viewer reads is cut without a marker.
- Matches are underlined on the displayed text, so a regex on control characters is not underlined.
- Cancelling the first run of a filter moves the view to the first match; a filter taken from end mode
  returns to line 1 when left.
- After a rotation or reload while following in end mode, the view does not return to the end by itself.
- A Ctrl+C-style cancellation (`OperationCanceledException`) that escapes the viewer exits 130 silently
  instead of 2.
- Studio's filtered view calls the search engine once per hidden hit (the same pattern the viewer had before
  it was fixed); Studio was not changed in this phase.

## Deferred (internal, minor)

Review findings left open, mostly in tests and comments: a failed live search pass waits for the next growth
event; an unterminated last line can leave a partial-line regex match; missing edge tests (UTF-16 windows,
CRLF across a window boundary, search from end mode, source replacement while the list is open); duplicated
test helpers; a 200 ms wall-clock assert in a Core test that may flake on a loaded machine. The full list is in
the execution ledger (`.superpowers/sdd/2026-12-11-tui-viewer/progress.md`).

## Next step

Phase 5 (log format profiles and highlighting) or phase 7 (self-contained executables, start-up time),
following spec section 15. Before merging phase 4: the manual checks above and the flaky test.
