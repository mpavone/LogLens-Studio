# Terminal viewer formatted view and `loglens format` (Milestone 3) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Bring the formatted view to the terminal viewer (`loglens view`): formatted JSON / JSON Lines / XML with colours, YAML colouring and validation, CSV as aligned columns, and the "format line" pane. Add the `loglens format` command, which prints formatted text to stdout.

**Architecture:** Everything reuses Core, which already has these pieces from milestones 1, 2 and 4:
- `FormattingSession` with `PositionMap` and `RecordMap`;
- `RecordRowSource`;
- the colorizers and `YamlValidation`;
- `CsvRecordIndex` and `CsvRecordRowSource`;
- `PayloadFormatter`.

In the terminal viewer, the formatted view is a second `ViewerModel` over the session's formatted copy. `ViewerWindow` swaps between the source model and the formatted model, as the Studio swaps tabs. YAML stays in place: the same model gets a colorizer and validation marks. The CSV column view is its own small view over `CsvRecordRowSource`. `loglens format` drives the same `IStreamFormatter`s through a new streaming stdout sink.

**Tech Stack:** .NET 10, Terminal.Gui v2 (TUI), System.CommandLine, xUnit v3 on Microsoft.Testing.Platform.

**Spec:** docs/superpowers/specs/2026-12-17-formatted-view-design.md. The relevant sections are Goals 7–9, "Settings and switching" (terminal viewer bullet), "JSON Lines records", "Following a growing file", "Position mapping", "Syntax colouring" (16 / 256 colours), "Format line", "CLI" and "Scope and order" step 3.

## Global Constraints

- **Settings:** `settings.json` → `"formattedView": { "enabled": true, "indent": 2, "maxTempGiB": 0 }` is shared by the GUI and the CLI. When `enabled` is false the feature is off in the terminal viewer: no detection, no `P` / `J` / `-P` effect, and the help screen does not list the keys. `loglens format` ignores `enabled`, because it is an explicit command.
- **Terminal viewer keys:**
  - `P` toggles the formatted view (on CSV: the column view);
  - `J` shows the top line's payload formatted, or the current match line's;
  - `-P/--pretty` opens directly formatted;
  - the help screen and `docs/cli.md` list all three.
- **Keeping the place:** toggling keeps the reader's place. The top line is mapped through `PositionMap` (JSON, XML), `RecordMap` (JSON Lines) or the record index (CSV). Search text and filter text are kept per view.
- **JSON Lines in the formatted view:**
  - the gutter shows the source line number on the first line of each record and a thin marker `│` on continuation lines;
  - the status shows `record N / M`;
  - go to line N goes to source line N;
  - the filter keeps whole records;
  - Find all gives one entry per matching record;
  - follow works.
- **JSON / XML:** no follow in the formatted view. When the source changes, the status shows `Source changed — reformat`, and `r` rebuilds the view.
- **Colours:** applied to visible lines only, mapped to 16 or 256 colours. They degrade to none on monochrome terminals or when `NO_COLOR` is set. The plain view stays uncoloured.
- **Format line:**
  - It finds the payload with `PayloadFormatter.TryFormat` (16 MiB scan, longest parse).
  - It opens a full-screen pane; `q` / `Esc` close it and the viewer's scroll keys work.
  - When nothing is found it shows `No JSON or XML found on this line`.
  - It works in the plain view of any document.
- **`loglens format`:**
  - Usage: `loglens format <file> [--as json|jsonl|yaml|xml|csv|tsv] [--indent 2|4] [--line N]`.
  - Output streams to stdout with bounded memory on any size.
  - CSV / TSV print as aligned columns.
  - `--as jsonl` separates records with a blank line.
  - `--line N` formats the payload of line N.
  - Exit codes: 0 on success; 2 on open errors; 3 when the input had format errors. With exit 3, the output is still produced and the errors go to stderr with their positions.
- **`loglens stats`** shows the detected format.
- **UI never blocked:** formatting, the record index and validation run in the background, with progress in the status line.
- **Performance targets** (spec): first formatted screen after the toggle ≤ 200 ms; formatting throughput for JSON / XML ≥ 150 MB/s of source; format line on a 1 MB payload ≤ 100 ms.

## Review Focus

1. **`loglens format big.json | head`:** the pipe closes early. Expected: a quiet exit with no stack trace and no "Broken pipe" noise, as `lines` and `search` already do. Test in Task 2: `Format_PipeClosed_ExitsQuietly`.
2. **Toggling `P` twice while the first formatting is still running.** Expected: no exception, the source view is back, and the abandoned session is disposed so its copy is kept for reuse. Test in Task 4: `Toggle_TwiceWhileFormatting_ReturnsToSource`.
3. **A monochrome terminal, or `NO_COLOR=1`.** Expected: the formatted view is readable, with no colour attributes. Test in Task 3: `NoColor_DrawsWithoutColours`.
4. **`loglens format` on a 100 MB single-line JSON.** Expected: memory stays bounded and the output starts before the input has been read to the end. Test in Task 2: `Format_HugeSingleLine_BoundedMemory`.
5. **A CSV with quoted line breaks and very wide cells in the column view.** Expected: a record that spans several source lines is one row, line breaks show as `⏎`, and wide cells are cut with `…`, not wrapped. Test in Task 6: `ColumnView_QuotedLineBreaksAndWideCells`.

---

### Task 1: Shared settings in Core

**Files:**
- Create: `src/LogLens.Core/Settings/ConfigDirectory.cs` (moved from `src/LogLens.Gui/Settings/ConfigDirectory.cs`, namespace `LogLens.Core.Settings`, migration included) and `src/LogLens.Core/Settings/FormattedViewSettings.cs` (the record moved from `src/LogLens.Gui/Settings/AppSettings.cs:20-28`, plus a reader).
- Modify: `src/LogLens.Gui/Settings/AppSettings.cs` and `SettingsStore.cs`, plus every `using` of the moved types. The GUI behaves exactly as before.
- Test: `tests/LogLens.Core.Tests/Settings/FormattedViewSettingsTests.cs`. The existing GUI `ConfigDirectory` tests move to Core tests unchanged.

**Interfaces:**
- Produces:
```csharp
namespace LogLens.Core.Settings;
public static class ConfigDirectory { public static string Resolve(); public static string ResolveAndMigrate(); }
public sealed record FormattedViewSettings { bool Enabled = true; int Indent = 2; double MaxTempGiB = 0;
    public static FormattedViewSettings Read(string settingsJsonPath); }   // never throws
```
- `Read` reads only the `formattedView` object, case-insensitively, as the GUI's JSON options do. A missing file, unreadable or invalid JSON, or a missing object all give the defaults. An `indent` other than 2 or 4 gives 2.

- [ ] **Step 1: Failing tests.** `Read_MissingFile_Defaults`, `Read_Disabled`, `Read_Indent4`, `Read_IndentOther_Is2`, `Read_InvalidJson_Defaults`, `Read_GuiWrittenFile_RoundTrips`. The last one saves `AppSettings` with the GUI's `SettingsStore`, then calls `Read`; it belongs in the GUI tests, because only they see `SettingsStore`.
- [ ] **Step 2: Run them and see them fail.** Run `dotnet test --project tests/LogLens.Core.Tests -c Release -- --filter-class "*FormattedViewSettingsTests"`.
- [ ] **Step 3: Move and implement.**
- [ ] **Step 4: Run** the Core and GUI suites. Expected: all pass.
- [ ] **Step 5: Commit.** Message: `refactor(core): shared config directory and formattedView settings`.

### Task 2: `loglens format` and the detected format in `stats`

**Files:**
- Create: `src/LogLens.Cli/Commands/FormatCommand.cs`, `src/LogLens.Cli/Output/StdoutFormatSink.cs`, `src/LogLens.Cli/Output/CsvColumnsWriter.cs`.
- Modify: `src/LogLens.Cli/CliApp.cs` (register the command) and `src/LogLens.Cli/Commands/StatsCommand.cs` (add a `Format:` line).
- Test: `tests/LogLens.Cli.Tests/FormatCommandTests.cs` and `StatsCommandTests.cs`, in the style of the existing command tests (they run the command through `CliApp` and capture stdout and stderr).

**Interfaces:**
- Consumes:
  - `IStreamFormatter` (`JsonFormatter`, `JsonLinesFormatter`, `XmlFormatter`) with its `FormatAsync(ITextDocument, IFormatSink, FormatOptions, IProgress<double>?, CancellationToken)`;
  - `IFormatSink`;
  - `FormatDetector.Detect`;
  - `YamlValidation`;
  - `CsvRecordReader` and `CsvColumns`;
  - `PayloadFormatter.TryFormat`.
- Produces:
  - `internal sealed class StdoutFormatSink : IFormatSink`. It writes UTF-8 lines through the existing `LineWriter`, so a closed pipe means "stop producing". `BeginRecord` writes a blank line before every record except the first. `WriteError` collects the error for stderr and also writes `FormatError.ToLineText` into the output, as the formatted copy does.
  - `CsvColumnsWriter`. Its column widths come from `CsvColumns.EstimateWidths` over the first 1,000 records, capped at 40 characters. Cells are padded to the width and separated by two spaces. A longer cell is printed whole, which shifts the rest of that row; the command must never lose data. Cell text goes through `CsvColumns.Display`, so line breaks show as `⏎`.

Behaviour:
- **Format selection:** `--as` overrides detection. If detection finds `Text` and there is no `--as`, the command writes `No format detected; use --as json|jsonl|yaml|xml|csv|tsv` to stderr and exits with 1 (usage).
- **YAML:** the source is printed unchanged (YAML is not reformatted, spec Goal 4). The output is validated by `YamlValidation`, and its errors go to stderr as `YAML error at line L, column C: message` (1-based) with exit 3.
- **Other formats:** errors go to stderr as `<FORMAT> error at line L: message`, with exit 3.
- **`--line N`:** prints the payload's formatted lines, or `No JSON or XML found on line N` on stderr with exit 3.
- **Open errors** exit with 2, as the other commands do.
- **`--indent`** accepts 2 or 4; any other value is a usage error.

- [ ] **Step 1: Failing tests.**
  - `Format_Json_Indented`: `{"a":[1,2]}` prints `{`, `  "a": [`, `    1,`, `    2`, `  ]`, `}`.
  - `Format_Indent4`.
  - `Format_JsonLines_BlankLineBetweenRecords`.
  - `Format_Xml`.
  - `Format_Csv_AlignedColumns`: header and two rows; the columns are aligned and cells are separated by two spaces.
  - `Format_Tsv`.
  - `Format_Yaml_ValidUnchanged_Exit0`.
  - `Format_Yaml_Errors_Exit3_StderrPositions`.
  - `Format_InvalidJson_Exit3_OutputStillProduced_StderrLine`.
  - `Format_Line_Payload`: a log line with `{"x":1}` at its end.
  - `Format_Line_NoPayload_Exit3`.
  - `Format_TextNoAs_Exit1`.
  - `Format_MissingFile_Exit2`.
  - `Format_IgnoresDisabledSetting`: a settings file with `enabled` false still formats.
  - `Format_PipeClosed_ExitsQuietly`: a process test in the style of `PipeClosedTests`.
  - `Format_HugeSingleLine_BoundedMemory`: a 100 MB one-line JSON generated in a temp dir; the managed heap peak stays under 128 MB; the first output bytes arrive before the formatter's progress reaches 50%.
  - `Stats_ShowsFormat`: `Format: JSON Lines`, and `Format: CSV (;)` for CSV.
- [ ] **Step 2: Run them and see them fail.**
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the CLI suite. Expected: all pass.
- [ ] **Step 5: Commit.** Message: `feat(cli): loglens format; stats shows the detected format`.

### Task 3: Syntax colouring in the terminal viewer

**Files:**
- Create: `src/LogLens.Cli/Tui/TuiPalette.cs`.
- Modify: `src/LogLens.Cli/Tui/LogView.cs` (draw coloured spans).
- Test: `tests/LogLens.Cli.Tests/Tui/TuiColourTests.cs`, using the Terminal.Gui headless driver as the existing TUI tests do.

**Interfaces:**
- Consumes: `ISyntaxColorizer.ColorizeRange(ITextDocument, long firstLine, IReadOnlyList<string> texts, IReadOnlyList<bool>? truncated, SyntaxState? startState)`, `TokenClass`, `ColorSpan`.
- Produces:
  - `internal enum ColourDepth { None, Sixteen, TwoFiftySix }`.
  - `internal static class TuiPalette` with `static ColourDepth Detect()` and `static Attribute? For(TokenClass c, ColourDepth depth, Attribute normal)`.
    - `Detect` returns `None` when `NO_COLOR` is set, or when the driver supports no colours. It returns `TwoFiftySix` when `TERM` contains `256color` or the driver reports true colour. Otherwise it returns `Sixteen`.
    - `For` returns null for `None`.
  - `LogView.Colorizer { get; set; }` of type `ISyntaxColorizer?`; setting it redraws.

The palette for 16 colours: Key cyan, String green, Number magenta, Literal yellow, Punctuation default, ElementName blue, AttributeName cyan, AttributeValue green, Comment bright black, Error red. For 256 colours, use the closest 256-colour indices to the Studio dark theme's token colours (`src/LogLens.Gui` theme resources). Only background-neutral foregrounds are changed; reverse and underline for matches still apply on top. Lines are coloured in viewport batches through `ColorizeRange`, with the end state carried to the next draw when the next draw starts where this one ended.

- [ ] **Step 1: Failing tests.**
  - `Json_KeysAndStringsColoured_16`: a captured cell attribute on a key is cyan, and on a string it is green.
  - `Depth256_UsesIndexedColours`.
  - `NoColor_DrawsWithoutColours`: with `NO_COLOR=1`, every cell keeps the normal attribute.
  - `Matches_StayVisibleOverColours`: the current match still draws reversed.
  - `PlainView_Uncoloured`.
- [ ] **Step 2: Run them and see them fail.**
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the TUI test classes. Expected: all pass.
- [ ] **Step 5: Commit.** Message: `feat(tui): syntax colours (16 / 256, none on monochrome)`.

### Task 4: Formatted view in the terminal viewer (JSON, XML, YAML)

**Files:**
- Create: `src/LogLens.Cli/Tui/ViewerWindow.Formatted.cs` (a partial of `ViewerWindow`) and `src/LogLens.Cli/Tui/FormattedViewState.cs`.
- Modify:
  - `ViewerWindow.cs` (keys `P` and `r`);
  - `ViewerModel.cs` (`Colorizer`, `ErrorLines`, `Notice` texts);
  - `StatusLayout.cs` (progress and formatting status);
  - `HelpView.cs` (key lines, shown only when the feature is on);
  - `Commands/LinesCommand.cs` `BuildView` (`-P/--pretty`);
  - `TuiViewer.cs` (pass the settings and the `--pretty` flag).
- Test: `tests/LogLens.Cli.Tests/Tui/FormattedViewTests.cs`, headless, in the style of the existing `ViewerWindow` tests.

**Interfaces:**
- Consumes: Task 1 `FormattedViewSettings.Read(Path.Combine(ConfigDirectory.Resolve(), "settings.json"))`; Task 3 `LogView.Colorizer` and `TuiPalette`; `FormattingSession.Start(LogDocument, FormatDetection, FormatOptions, …)`, with `Copy`, `Positions`, `Records`, `Progress`, `Errors`, `ErrorCount`, `IsStale`, `IsComplete`, `Completion`, `Changed` and `DisposeAsync(bool keepForReuse)`; `PositionMap.ExactFormattedLineOf(long sourceOffset)` and `ExactSourceOffsetOf(long formattedLine)`; `YamlColorizer`, `YamlValidation`.
- Produces, for Tasks 5–7:
  - `internal sealed class FormattedViewState`, which owns the `FormattingSession` or the `YamlValidation` of one source and disposes it.
  - `internal bool ViewerWindow.IsFormatted { get; }`.
  - `internal ViewerModel ViewerWindow.Current { get; }`: the model shown now.
  - `internal Task ViewerWindow.ToggleFormattedAsync()`.
  - On `ViewerModel`: `internal IReadOnlySet<long>? ErrorLines { get; set; }` (drawn as a red `!` in the line-number column, or reversed when line numbers are off).

Behaviour:
- **`P` on JSON / XML:** starts a session, then shows a new `ViewerModel(session.Copy, …)` with `Colorizer` set. The top line is mapped through the source byte offset of the top line and `ExactFormattedLineOf`, and back the same way. While formatting, the status shows `Formatting 42%`. `ErrorCount > 0` shows `Format errors (N)` and the error lines.
- **`P` on YAML:** the same model, with `Colorizer = YamlColorizer` and a `YamlValidation`. The status texts are the Studio's (`Checking YAML 42%`, `YAML errors (N)`, `YAML check incomplete: …`). Appends restart the check under the Studio's rule R5: a running check is never cancelled; a new one runs when it finishes, at most once a second.
- **`P` again:** back to the source model, whose search and filter text are unchanged. The JSON / XML session is disposed with `keepForReuse: true`.
- **`E`** jumps to the next format error line, wrapping. With no errors it shows the notice `No format errors`.
- **Source changes on JSON / XML:** the notice is `Source changed — reformat`; `r` rebuilds and keeps the place.
- **Feature off or format `Text`:** `P` shows the notice `Formatted view is off (settings: formattedView.enabled)` or `No format detected`.
- **`-P`** opens formatted when a format is detected, and otherwise opens the plain view with the same notice.

- [ ] **Step 1: Failing tests.**
  - `Toggle_Json_FormattedAndColoured_KeepsPlace`: on a 10,000-line JSON with the top line at a deep object, after `P` the top row is that object's formatted line; after `P` again the top line is unchanged.
  - `Toggle_Xml`.
  - `Yaml_InPlace_ColoursAndErrors`: the status shows `YAML errors (2)` and `E` visits both error lines.
  - `Pretty_OpensFormatted`.
  - `FeatureOff_PShowsNotice_HelpHidesKeys`.
  - `Text_PShowsNoFormatDetected`.
  - `SourceChanged_JsonShowsReformat_rRebuilds`.
  - `SearchAndFilterTextKeptPerView`.
  - `Toggle_TwiceWhileFormatting_ReturnsToSource`.
  - `FirstFormattedScreen_WithinBudget`: on a 200 MB generated JSON (deleted afterwards), the time from `P` to the first drawn formatted rows is within `TimeBudget.Ms(200)`.
- [ ] **Step 2: Run them and see them fail.**
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the CLI suite. Expected: all pass.
- [ ] **Step 5: Commit.** Message: `feat(tui): formatted view for JSON, XML and YAML (P, -P, E, r)`.

### Task 5: JSON Lines records in the terminal viewer

**Files:**
- Modify:
  - `src/LogLens.Cli/Tui/ViewerModel.cs` (labels in the line-number column; record status; go to source line);
  - `ViewerModel.Search.cs` (record filter and Find all per record);
  - `FindAllList.cs` (record labels);
  - `ViewerWindow.Formatted.cs` (follow for JSON Lines).
- Test: `tests/LogLens.Cli.Tests/Tui/JsonLinesRecordsTests.cs`.

**Interfaces:**
- Consumes: Task 4 `ViewerWindow.Current` and `FormattedViewState`; `RecordMap` (`ILineLabels.Label(long)`, `LastLabel`, `Count`, `SourceLineOf`, `RecordIndexOf`, `RangeOf`, `FirstLineOfSourceLine`); `RecordRowSource(IRowSource matchingLines, RecordMap records)`.
- Produces: on `ViewerModel`, `internal RecordMap? Records { get; init; }`. When it is set:
  - the line-number column shows `Label(line)`, or `│` on a continuation line;
  - `StatusText` shows `record N / M`;
  - `GoToLineAsync(n)` goes to `FirstLineOfSourceLine(n - 1)`;
  - the filter `&` shows a `RecordRowSource` over the matching lines;
  - Find all `L` lists one entry per record, labelled `line N`, with the first matching formatted line as the preview.

- [ ] **Step 1: Failing tests.**
  - `Gutter_SourceLineOnFirstRow_MarkerOnContinuation`.
  - `Status_RecordNOfM`.
  - `GoToLine_GoesToSourceLine`.
  - `Filter_KeepsWholeRecords`.
  - `FindAll_OneEntryPerRecord`.
  - `Follow_AppendedRecordsAppear`: append two lines to the source while in follow; within `TimeBudget.Ms(3000)` the last rows are their formatted records.
- [ ] **Step 2: Run them and see them fail.**
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the CLI suite. Expected: all pass.
- [ ] **Step 5: Commit.** Message: `feat(tui): JSON Lines records (gutter, go to line, filter, find all, follow)`.

### Task 6: CSV column view in the terminal viewer

**Files:**
- Create: `src/LogLens.Cli/Tui/CsvColumnView.cs` (a View) and `src/LogLens.Cli/Tui/CsvColumnModel.cs`.
- Modify: `ViewerWindow.Formatted.cs` (`P` on CSV / TSV) and `HelpView.cs`.
- Test: `tests/LogLens.Cli.Tests/Tui/CsvColumnViewTests.cs`.

**Interfaces:**
- Consumes: `FormatDetector.DetectCsvDialect`, `CsvRecordIndex.Start(ITextDocument, CsvDialect)`, `CsvRecordRowSource(index, hasHeader)`, `CsvColumns.EstimateWidths`, `CsvColumns.Display`, `CsvColumns.Name`, and `CsvCellSearch` for `/` `?` `n` `N`.
- Produces: `internal sealed class CsvColumnModel`, with `TopRow`, `LeftColumn` (whole columns), `VisibleRows()`, `GoToRow(long oneBased)`, `NextMatchAsync(bool reverse, CancellationToken)` and `StatusText` (`row N / M`, plus `Indexing 42%` while the index is built).

Layout:
- The header row is pinned at the top and drawn bold. Without a header, the columns are named `A`, `B`, `C`… through `CsvColumns.Name`.
- Columns are separated by `│`. Widths come from the first screen's records plus the header, capped at 40 characters. Longer cells are cut with `…`. Line breaks inside a cell show as `⏎`.
- `Left` and `Right` scroll by one column.
- `:N` goes to row N.
- Search moves to the matching row and column.
- The filter `&` shows the notice `Filter is not available in the column view`; the CSV filter is a Studio grid feature.
- Follow appends new complete records.
- `P` goes back to the text, mapping the top row to its record's first source line.

- [ ] **Step 1: Failing tests.**
  - `Toggle_Csv_HeaderPinnedAndAligned`.
  - `NoHeader_LetterNames`.
  - `ColumnView_QuotedLineBreaksAndWideCells`.
  - `ScrollByColumn`.
  - `GoToRow`.
  - `Search_MovesToCell`.
  - `Follow_AppendsRecords`.
  - `Back_MapsTopRowToSourceLine`.
  - `Tsv`.
- [ ] **Step 2: Run them and see them fail.**
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the CLI suite. Expected: all pass.
- [ ] **Step 5: Commit.** Message: `feat(tui): CSV column view`.

### Task 7: Format line pane (`J`)

**Files:**
- Create: `src/LogLens.Cli/Tui/FormatLinePane.cs`.
- Modify: `ViewerWindow.cs` (key `J`; the pane takes keys while open) and `HelpView.cs`.
- Test: `tests/LogLens.Cli.Tests/Tui/FormatLinePaneTests.cs`.

**Interfaces:**
- Consumes: `PayloadFormatter.TryFormat(string line, FormatOptions)` returning `FormattedPayload(Format, Start, Length, Lines)`; Task 3 `TuiPalette` with `JsonColorizer` / `XmlColorizer` through `ColorizeRange(IReadOnlyList<string> lines, int first, int count)`.
- Produces: `internal sealed class FormatLinePane : View`, with `Open(long documentLine, string text)`, `IsOpen` and `Close()`.

Behaviour:
- The pane works on the current match line when a search is active and that line is visible, and on the top line otherwise.
- The first row is a title: `Line N — JSON` or `Line N — XML`.
- `j` `k` `f` `b` `g` `G` and the arrow keys scroll; `q` / `Esc` close.
- The line text is read whole, up to the 16 MiB scan limit. A truncated `ViewerRow` is re-read from the document.
- Nothing found: the notice `No JSON or XML found on this line`, and the pane does not open.
- Works in the plain view and in the formatted view.

- [ ] **Step 1: Failing tests.**
  - `J_JsonPayload_FormattedAndColoured`.
  - `J_XmlPayload`.
  - `J_NoPayload_Notice`.
  - `J_UsesCurrentMatchLine`.
  - `J_LongLine_ReadsWholeLine`: a 2 MB line with the payload at its end.
  - `Pane_ScrollAndClose`.
  - `J_1MBPayload_WithinBudget` (`TimeBudget.Ms(100)`).
- [ ] **Step 2: Run them and see them fail.**
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the CLI suite. Expected: all pass.
- [ ] **Step 5: Commit.** Message: `feat(tui): format line pane (J)`.

### Task 8: Docs and milestone check

**Files:**
- Modify:
  - `docs/cli.md`: the `format` command with every option and exit code; the viewer keys `P`, `J`, `E`, `r`; `-P/--pretty`; the column view; JSON Lines records; colours and `NO_COLOR`; the `formattedView` settings.
  - `README.md`: the feature lines.
  - The help screen text, checked against `docs/cli.md`.

- [ ] **Step 1: Docs from the code,** with the exact keys, notices and status texts.
- [ ] **Step 2: Milestone check.**
  - Run the full suite 3 times with `LOGLENS_TEST_TIME_SCALE=20` and `taskset -c 0,1`; all must be green.
  - Measure in Release on LogGen files, recording the machine and the numbers in the report for the PR:
    - `loglens format` throughput on a 1 GiB JSON and a 1 GiB XML (MB/s, output to `/dev/null`);
    - the peak working set;
    - the first formatted screen after `P` on a 1 GiB JSON Lines file (ms);
    - format line on a 1 MB payload (ms).
- [ ] **Step 3: Commit.** Message: `docs: terminal formatted view and loglens format`.
