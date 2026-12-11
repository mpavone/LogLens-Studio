# Terminal Viewer (TUI) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** `loglens <file>` on a terminal opens a full-screen, read-only, less-style viewer for files of any size, without locking them.

**Architecture:** The GUI's UI-free viewing code moves to `LogLens.Core/Viewing` and gains a byte-offset reader (end of file before the index) and a live find-all (filter that grows in follow). A UI-free `ViewerModel` in `LogLens.Cli/Tui` holds all viewer logic; thin Terminal.Gui v2 views draw it and map keys. The `view` command starts it only when stdin and stdout are terminals.

**Tech Stack:** .NET 10, Terminal.Gui 2.6.0 (ANSI driver), System.CommandLine 2.0.16, xUnit (Microsoft.Testing.Platform).

**Spec:** `docs/superpowers/specs/2026-12-11-tui-viewer-design.md` (parent: `docs/superpowers/specs/2026-12-09-loglens-design.md` §9.2, §11).

## Global Constraints

- SDK: `export DOTNET_ROOT=$HOME/.dotnet PATH=$HOME/.dotnet:$PATH` before every `dotnet` command (the snap dotnet is SDK 8 and fails).
- `TreatWarningsAsErrors` is on; xUnit analyzers require `TestContext.Current.CancellationToken` for methods taking a token.
- Read-only; files are never locked (`LockMode.None` / `Detached`, as the other commands).
- First screen ≤ 200 ms measured from the open; no blocking work on the UI thread (spec §11).
- Find all / filter cap: 1,000,000 matching lines (`MatchingLineSearch.MaxMatchingLines`).
- No change of Studio behaviour (only the code move); all existing GUI tests keep passing.
- Without a TTY on stdin and stdout, or with `LOGLENS_NO_TUI=1`, `view` prints the file as today.
- Terminal restored on `q`, SIGTERM, SIGHUP and unhandled exceptions; exit 0, 2 on errors.
- Commits end with `Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>`.
- Test executables / publishes go to the repo `publish/` folder, never `$HOME`.

## Review Focus

1. A file still being indexed (multi-GB): `G` / `F` must show the real last lines at once, and `k`/PgUp from there must walk back through unindexed lines without a stall or a jump when the index arrives.
2. Follow with a filter while the file rotates or is truncated: no stale line numbers, filter re-run, no exception.
3. Very long lines (MBs, no newline) and binary content: drawing reads at most `VisibleLineCache.MaxDisplayBytes` per line, no hang, control chars visible.
4. Ctrl+C while a search runs vs. idle: cancels the search, never exits the program or leaves the terminal raw.
5. Terminal resize to tiny sizes (1 row, 10 columns): no exception, status line still drawn.

Each line has a pinning test in the owning task (marked *RF n*).

## Headless Terminal.Gui harness (verified 2026-12-11 with 2.6.0, no TTY)

```csharp
var app = Application.Create();
app.Init(DriverRegistry.Names.ANSI);
app.Driver!.SetScreenSize(80, 24);
var top = new Runnable(); top.Add(view);
app.Begin(top); app.LayoutAndDraw(true);
app.InjectKey(Key.J);                    // Terminal.Gui.Testing
app.LayoutAndDraw(true);
var cell = app.Driver!.GetOutputBuffer().Contents![row, col];   // cell.Grapheme, cell.Attribute
app.Dispose();
```

---

### Task 1: Move the viewing code to `LogLens.Core.Viewing`

**Files:**
- Move (git mv) to `src/LogLens.Core/Viewing/`: `IRowSource.cs`, `DocumentRowSource.cs`, `FilteredRowSource.cs`, `DisplayText.cs`, `VisibleLineCache.cs` from `src/LogLens.Gui/TextView/`; namespace `LogLens.Core.Viewing`.
- Move to `tests/LogLens.Core.Tests/Viewing/`: `DisplayTextTests.cs`, `FilteredRowSourceTests.cs`, `RowSourceTests.cs`, `VisibleLineCacheTests.cs` (they have no Avalonia dependency).
- Modify: every GUI file using them (`using LogLens.Core.Viewing;`).

**Interfaces:**
- Produces: `LogLens.Core.Viewing.{IRowSource, DocumentRowSource, FilteredRowSource, DisplayLine, DisplayText, VisibleLineCache}`; `FilteredRowSource.Append(long)` and `NotifyChanged()` become `public`.

- [ ] **Step 1:** `git mv` the files, change namespaces, add usings; fix test helpers the moved tests need (copy into `tests/LogLens.Core.Tests/TestSupport` only what they use).
- [ ] **Step 2:** Run `dotnet test` (whole solution). Expected: same pass count as before the move (843 total, 4 skipped), split differently between projects.
- [ ] **Step 3:** Commit `refactor(core): move UI-free viewing code to LogLens.Core.Viewing`.

### Task 2: Search from a line, and the shared live find-all

**Files:**
- Modify: `src/LogLens.Core/Search/SearchEngine.cs`
- Create: `src/LogLens.Core/Viewing/MatchingLineSearch.cs`
- Modify: `src/LogLens.Gui/ViewModels/FindAllViewModel.cs` (uses `MatchingLineSearch`; keeps its timer/UI; `MaxMatchingLines` refers to the Core constant)
- Test: `tests/LogLens.Core.Tests/SearchEngineTests.cs` (add), `tests/LogLens.Core.Tests/Viewing/MatchingLineSearchTests.cs`

**Interfaces:**
- Produces:
  - `SearchEngine.FindAllAsync(ITextDocument doc, SearchQuery query, long fromLine, IProgress<double>? progress = null, CancellationToken ct = default)` — hits on lines ≥ `fromLine` (existing overload = `fromLine: 0`).
  - `sealed class MatchingLineSearch : IDisposable` — `MatchingLineSearch(ITextDocument doc, SearchQuery query, bool live, SearchEngine? engine = null, long maxMatchingLines = MaxMatchingLines)`; `const long MaxMatchingLines = 1_000_000`; `FilteredRowSource Results`; `Task<bool> RunAsync(IProgress<double>? progress, CancellationToken ct)` (true = capped; appends one row per matching line, `Results.NotifyChanged()` at most every 100 ms and at the end); `event EventHandler? Reset` (raised when `live` and the document is `Reloaded`/`Rotated`: the owner discards `Results` and starts a new search); with `live`, after `RunAsync` completes uncapped, each `Appended` event searches from the line after the last searched complete line and appends (serialised, never two at once); `Dispose()` stops listening and cancels.

- [ ] **Step 1: Tests (fail first)**
  - `FindAllAsync_FromLine_SkipsEarlierLines`: lines `a\nerr\nerr\nb\nerr\n`, `fromLine: 2` → hit lines `[2, 4]`.
  - `RunAsync_AppendsEachMatchingLineOnce`: `err err\nx\nerr\n` → `Results` rows map to `[0, 2]`, returns `false`.
  - `RunAsync_StopsAtTheCap`: 10 matching lines, cap 3 → 3 rows, returns `true`.
  - `Live_AppendedLinesThatMatch_AreAdded`: open with follow (`MonitorChanges = true`, short poll), run, append `err new\nok\n` to the file → within 5 s rows map to `[…, newLine]`; non-matching line not added.
  - `Live_LastLineWithoutNewline_IsAddedOnceComplete`: append `err` without `\n`, then `\n` → the line appears exactly once.
  - `Live_Truncation_RaisesReset` (*RF 2*): truncate the file → `Reset` raised, no exception from the search.
  - `NotLive_IgnoresAppends`.
- [ ] **Step 2:** Run `dotnet test tests/LogLens.Core.Tests --filter-class "*MatchingLineSearchTests"` and the new SearchEngine test. Expected: FAIL (types/overload missing).
- [ ] **Step 3:** Implement the overload (plan chunks from `GetLine(fromLine).StartOffset` to the document end; `fromLine ≥ LineCount` → no hits) and `MatchingLineSearch` (logic moved from `FindAllViewModel.SearchAsync`). Refactor `FindAllViewModel` to create `new MatchingLineSearch(doc, query, live: false)`.
- [ ] **Step 4:** Run `dotnet test`. Expected: all pass, including every `FindAllViewModelTests`.
- [ ] **Step 5:** Commit `feat(core): search from a line; shared live matching-line search`.

### Task 3: Byte-offset line reader (end of file before the index)

**Files:**
- Create: `src/LogLens.Core/Viewing/ByteLineReader.cs`
- Test: `tests/LogLens.Core.Tests/Viewing/ByteLineReaderTests.cs`

**Interfaces:**
- Produces: `static class ByteLineReader` — `long LastLineStart(ITextDocument doc)` (start of the last non-empty line; a trailing newline does not make an empty last line); `long PreviousLineStart(ITextDocument doc, long lineStart)` (-1 at the first line); `long NextLineStart(ITextDocument doc, long lineStart)` (-1 at the end); `const int MaxBackScanBytes = 1 << 20`.
- Algorithm for `PreviousLineStart`: from `max(preamble, lineStart − window)` walk forward with `doc.FindNextLineStart` collecting starts `< lineStart`; return the last one; window doubles from 64 KiB up to `MaxBackScanBytes`; if none found within it, return `lineStart − MaxBackScanBytes` aligned to the code unit (a line longer than 1 MiB is shown from that point). Encoding-safe because `FindNextLineStart` aligns to code units.

- [ ] **Step 1: Tests**
  - `LastLineStart_WithAndWithoutTrailingNewline` (`a\nbb\n` → 2; `a\nbb` → 2).
  - `PreviousLineStart_WalksBackToTheFirstLine` over `a\r\nbb\r\nccc\r\n` (CRLF) → 7, 3, 0, -1.
  - `PreviousLineStart_Utf16` (UTF-16 LE with BOM, 3 lines) → the starts the index reports for lines 1 and 0.
  - `PreviousLineStart_BeforeTheIndexReachesIt` (*RF 1*): a 50 MB generated file, `ITextDocument` opened and **not** waited for; `LastLineStart` and 1,000 `PreviousLineStart` steps return the same offsets the completed index gives afterwards, and run in < 200 ms.
  - `PreviousLineStart_LongLine_StopsAtTheScanCap` (*RF 3*): a 3 MiB line before the last line → returns `lineStart − MaxBackScanBytes`, no exception.
- [ ] **Step 2:** Run the class. Expected: FAIL (type missing).
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run the class. Expected: PASS.
- [ ] **Step 5:** Commit `feat(core): byte-offset line reader for unindexed regions`.

### Task 4: `ViewerModel` — position, scrolling, go to line, end mode, follow

**Files:**
- Create: `src/LogLens.Cli/Tui/ViewerModel.cs`, `src/LogLens.Cli/Tui/ViewerRow.cs`
- Test: `tests/LogLens.Cli.Tests/Tui/ViewerModelTests.cs`

**Interfaces:**
- Consumes: Task 1 row sources and `VisibleLineCache`; Task 3 `ByteLineReader`.
- Produces:
  - `readonly record struct ViewerRow(long Line, string Text, bool Truncated)` (`Line` = -1 when unknown).
  - `sealed class ViewerModel : IDisposable` — ctor `(LogDocument doc, int height, int width)`; `void Resize(int height, int width)`; `IReadOnlyList<ViewerRow> VisibleRows()` (never blocks: rows not loaded yet come back with empty text and arrive via `Changed`); `long TopLine` (-1 in end mode); `bool IsEndMode`; `int LeftColumn`; `bool ShowLineNumbers`; `void ScrollLines(int delta)`; `void ScrollPages(double pages)` (1, -1, 0.5, -0.5); `void ScrollColumns(int delta)` (half-width steps from the view); `Task GoToLineAsync(long oneBased, CancellationToken ct)` (waits for the index only when the line is beyond it; status shows "Waiting for indexing… NN%"); `void GoToStart()`; `void GoToEnd()` (index complete → row mode at the last page; else end mode at `ByteLineReader.LastLineStart`); `bool Follow { get; set; }` (on: `doc.Follow = true`, view sticks to the end while it is at the end); `string StatusText` (file name, `line N / M (P%)` or `line ? / ?  (P%)` in end mode, `indexing P%` while indexing, `FOLLOW`, `[Detached]` read mode, `file deleted`, notices); `string? Notice` (one-shot message shown once in the status); `event EventHandler? Changed` (raised on any thread).
  - End mode switches to row mode, keeping the same top line on screen, when `doc.LineAtOffset(topOffset) >= 0`.

- [ ] **Step 1: Tests** (real temp files from `TestSupport`; height 10, width 40)
  - `Open_ShowsTheFirstRows`.
  - `ScrollLines_ClampsAtStartAndEnd`.
  - `ScrollPages_HalfAndFull`.
  - `GoToLine_OneBased_PutsTheLineOnTop` and `GoToLine_BeyondTheEnd_ShowsTheLastPage`.
  - `GoToEnd_IndexComplete_LastPageInRowMode`.
  - `GoToEnd_WhileIndexing_ShowsTheLastLinesAtOnce` (*RF 1*): 200 MB file, `GoToEnd()` right after open → `IsEndMode`, last visible row text equals the file's last line within 200 ms; `StatusText` contains `line ? / ?`; after `WaitForIndexAsync` and a `Changed`, `IsEndMode` false and the same text still on the last visible row.
  - `EndMode_ScrollUp_ReadsPreviousLines`.
  - `Follow_AtTheEnd_StaysAtTheEnd` (append lines → last row is the new last line) and `Follow_ScrolledUp_DoesNotMove`.
  - `Status_DeletedFile_SaysSo`.
  - `Open_BinaryFile_NoticeInStatus` (`BinaryCheck.LooksBinary` → `Notice` "Binary file").
  - `Resize_Tiny_DoesNotThrow` (*RF 5*): `Resize(1, 10)`, `Resize(0, 0)`.
- [ ] **Step 2:** Run the class. Expected: FAIL (types missing).
- [ ] **Step 3:** Implement on `DocumentRowSource` + `VisibleLineCache` (row mode) and `ByteLineReader` + `doc.ReadLineAt(offset, VisibleLineCache.MaxDisplayBytes)` (end mode).
- [ ] **Step 4:** Run the class. Expected: PASS.
- [ ] **Step 5:** Commit `feat(tui): viewer model with scrolling, go to line, end mode and follow`.

### Task 5: `ViewerModel` — search, filter, find all

**Files:**
- Create: `src/LogLens.Cli/Tui/ViewerModel.Search.cs`
- Test: `tests/LogLens.Cli.Tests/Tui/ViewerSearchTests.cs`

**Interfaces:**
- Consumes: Task 2 `MatchingLineSearch`, `SearchEngine.FindNextAsync`.
- Produces: `record SearchOptions(bool Regex, bool? MatchCase, bool WholeWord)` (`MatchCase` null = smart case: case-sensitive only when the text has an upper-case letter); `Task SearchAsync(string text, bool backward, SearchOptions options, CancellationToken ct)`; `Task NextAsync(bool reverse, CancellationToken ct)` (`n` / `N`: same / opposite direction of the last search); `(long Line, int Start, int Length)? CurrentMatch`; `Task SetFilterAsync(string? text, SearchOptions options)` (null/empty leaves the filter; the text also becomes the current search); `bool IsFiltered`; `FilteredRowSource? FindAllResults`; `Task<IRowSource> FindAllAsync(CancellationToken ct)` (`L`: the filter's results when filtered, else a run of the current search); `void CancelSearch()`; `bool IsSearching`; constants `NotFoundNotice = "Pattern not found"`, `WrappedBottomNotice = "search hit BOTTOM, continuing at TOP"`, `WrappedTopNotice = "search hit TOP, continuing at BOTTOM"`.
- Search starts after the current match, or from the top line when none; wraps once with the notice; in filtered view it moves only among filtered rows; the filter uses `MatchingLineSearch(live: true)` and handles `Reset` by re-running.

- [ ] **Step 1: Tests**
  - `Search_Forward_SelectsTheNextMatchAndScrollsToIt`; `Search_Backward`; `Next_And_Reverse`.
  - `Search_Wraps_WithNotice` (bottom and top).
  - `Search_NotFound_Notice`.
  - `SmartCase`: `error` matches `ERROR`; `Error` does not match `ERROR`.
  - `Search_InvalidRegex_NoticeWithTheMessage`.
  - `Filter_ShowsOnlyMatchingLines_StatusCount` (status contains `filter: err (2 lines)`).
  - `Filter_Follow_AddsNewMatchingLines_AndStaysAtTheEnd`.
  - `Filter_Rotation_ReRuns` (*RF 2*): replace the file (rename + new file) → rows map to the new file's matching lines.
  - `FindAll_ListsTheCurrentSearch`; `FindAll_WhileFiltered_ListsTheFilter`.
  - `CancelSearch_StopsWithoutClosing` (*RF 4*): search on a 200 MB file, `CancelSearch()` → `IsSearching` false, `Notice` null or "Search cancelled", model still usable.
- [ ] **Step 2:** Run the class. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run the class. Expected: PASS.
- [ ] **Step 5:** Commit `feat(tui): search, filter and find all in the viewer model`.

### Task 6: Terminal.Gui views and keys

**Files:**
- Modify: `src/LogLens.Cli/LogLens.Cli.csproj` (`<PackageReference Include="Terminal.Gui" Version="2.6.0" />`)
- Create: `src/LogLens.Cli/Tui/LogView.cs`, `StatusLine.cs`, `PromptLine.cs`, `ViewerWindow.cs` (the `Runnable` holding them and the key map), `CellText.cs` (tabs to 8 columns, `DisplayText.ForDisplay`, wide/combining width via Terminal.Gui)
- Test: `tests/LogLens.Cli.Tests/Tui/TuiHarness.cs` (the headless harness above, `string Row(int)`, `Attribute At(int row, int col)`), `tests/LogLens.Cli.Tests/Tui/ViewerWindowTests.cs`

**Interfaces:**
- Consumes: Tasks 4–5 `ViewerModel`.
- Produces: `sealed class ViewerWindow : Runnable` — ctor `(ViewerModel model, IApplication app)`; key map exactly as the spec's key table (`j k ↓ ↑ Enter`, `Space f PgDn`, `b PgUp`, `d u`, `g Home`, `G End`, `←/→` half width, `:`N, N`g`, `/ ?`, `n N`, `&`, `L` (Task 7), `F`, `#`, `h F1` (Task 7), `q Esc`); prompt keys `Ctrl+R` regex, `Ctrl+E` exact case, `Ctrl+W` whole word, Enter runs, Esc cancels; prompt shows `[regex] [case] [word]` flags; in follow any key stops following; model `Changed` → `app.Invoke(SetNeedsDraw)`.
- Drawing: rows above one status line; line-number gutter when `ShowLineNumbers`; current match reverse video; other visible matches underlined; long lines cut at the right edge.

- [ ] **Step 1: Tests**
  - `Draw_ShowsRowsAndStatus` (80×5: rows 0–3 are lines, row 4 contains the file name).
  - `Keys_ScrollAndJump` (`j`, `G`, `g`, `:` `3` Enter).
  - `Key_Hash_TogglesLineNumbers`.
  - `Tabs_ExpandToEightColumns`; `ControlChars_ShownAsSymbols`; `WideChars_TakeTwoCells` (`日本` occupies 4 columns).
  - `Search_Slash_HighlightsTheMatchInReverse`.
  - `Prompt_CtrlR_TogglesRegexFlag`.
  - `F_ThenAnyKey_StopsFollowing`.
  - `LongLine_IsCutNotWrapped` (*RF 3*): a 5 MB single-line file draws in < 200 ms.
  - `Resize_Tiny_DrawsStatusOnly` (*RF 5*): screen 10×1.
- [ ] **Step 2:** Run the class. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run the class. Expected: PASS.
- [ ] **Step 5:** Commit `feat(tui): Terminal.Gui log view, status line, prompt and keys`.

### Task 7: Find-all list, help, mouse

**Files:**
- Create: `src/LogLens.Cli/Tui/FindAllList.cs`, `src/LogLens.Cli/Tui/HelpView.cs`
- Modify: `ViewerWindow.cs`
- Test: `tests/LogLens.Cli.Tests/Tui/FindAllListTests.cs`, add to `ViewerWindowTests.cs`

**Interfaces:**
- Produces: `FindAllList` — full-screen list over an `IRowSource` (rows `N: preview`, previews via `LinePreview.Window` and `DisplayText`, read lazily for visible rows only), grows on `Changed`, Enter → `model.GoToLineAsync` + close, `q`/`Esc` close; `HelpView` — the key table text, any key closes. Mouse wheel scrolls 3 lines in `LogView` and the list.

- [ ] **Step 1: Tests:** `L_OpensTheList_EnterJumps`; `List_GrowsWhileSearching`; `H_ShowsHelp_AnyKeyCloses`; `Wheel_ScrollsThreeLines` (inject `MouseFlags.WheeledDown`).
- [ ] **Step 2:** Run. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run. Expected: PASS.
- [ ] **Step 5:** Commit `feat(tui): find-all list, help screen, mouse wheel`.

### Task 8: `view` command wiring

**Files:**
- Create: `src/LogLens.Cli/Tui/TuiViewer.cs`
- Modify: `src/LogLens.Cli/Commands/LinesCommand.cs` (`BuildView`: `-N/--line-numbers`, TTY choice, description "View a file in the interactive viewer (prints it when output is not a terminal)."), `src/LogLens.Cli/Program.cs`, `src/LogLens.Cli/InterruptHandler.cs`, `src/LogLens.Cli/CliConsole.cs`
- Test: `tests/LogLens.Cli.Tests/ViewCommandTests.cs`

**Interfaces:**
- Produces: `static class TuiViewer` — `int Run(CliConsole console, LogDocumentOptions options, string path, bool lineNumbers, IApplication? app = null)` (opens the document first: open errors go through `CliApp.Report` before any screen; then runs `ViewerWindow`; restores the terminal in `finally`; exit 0, 2 on exceptions, which are printed after the restore); `CliConsole.IsInteractive` (`!IsOutputRedirected && !IsInputRedirected && Environment.GetEnvironmentVariable("LOGLENS_NO_TUI") != "1"`); `InterruptHandler.Suspended` (while true, Ctrl+C is not turned into cancel / exit 130: Terminal.Gui receives it as a key); SIGTERM/SIGHUP via `PosixSignalRegistration` request the app to stop.

- [ ] **Step 1: Tests**
  - `View_Redirected_PrintsTheFile` (existing behaviour kept).
  - `View_NoTuiVariable_PrintsTheFile`.
  - `View_MissingFile_ErrorBeforeScreen` (exit 2, message as `lines`).
  - `TuiViewer_Run_QuitReturnsZero` (headless app injected, `q`).
  - `TuiViewer_ExceptionInView_RestoresAndReturnsTwo`.
  - `CtrlC_WhileSuspended_DoesNotCancel` (*RF 4*) in `InterruptTests`.
- [ ] **Step 2:** Run. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run `dotnet test`. Expected: all pass.
- [ ] **Step 5:** Commit `feat(cli): view opens the terminal viewer on a TTY`.

### Task 9: Performance, docs, publish

**Files:**
- Modify: `benchmarks/LogLens.Benchmarks` (a `tui` mode: headless first screen after open, `G` while indexing, 100 random jumps, on 1 and 10 GiB; process start-up of `loglens view` with `LOGLENS_NO_TUI` unset under a pseudo-terminal via `script -qc` if available)
- Create: `docs/perf/phase4.md`
- Modify: `docs/cli.md` (viewer section, key table, manual checks: real SSH, xterm-256color, PuTTY, 16 colours, resize, Shift+drag selection), `README.md` (feature + phase status)
- Create: `docs/status/2026-12-11-phase4-status.md`

- [ ] **Step 1:** Run the benchmark. Expected: first screen ≤ 200 ms and `G` while indexing ≤ 200 ms on 10 GiB; record results (and start-up time) in `docs/perf/phase4.md`.
- [ ] **Step 2:** Write the docs.
- [ ] **Step 3:** Publish the CLI single-file to `publish/loglens` (`dotnet publish src/LogLens.Cli -c Release -r linux-x64 --self-contained -p:PublishSingleFile=true -o <scratch>`, copy only `loglens`).
- [ ] **Step 4:** Run `dotnet test`. Expected: all pass.
- [ ] **Step 5:** Commit `docs: terminal viewer guide, phase 4 performance and status`.
