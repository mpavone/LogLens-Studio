# MLogPad Phase 3 — GUI read-only Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Ship `mlogpad-gui`, an Avalonia desktop viewer over `MLogPad.Core`: tabs, a custom-drawn
text control with full Unicode rendering, caret/selection/copy, search / find all / filtered view,
go to line, bookmarks, lock-mode UI, follow mode, status bar, export — read-only, fast on multi-GB files.

**Architecture:** `src/MLogPad.Gui` (assembly/executable `mlogpad-gui`). The text control is split
into UI-free logic (row sources, visible-line cache, viewport math, caret/selection model) that is unit
tested, and a thin Avalonia `Control` (`LogTextView`) that shapes and draws **visible lines only** with
Avalonia `TextLayout` (HarfBuzz shaping, bidi, font fallback). The control reads rows through
`IRowSource` (whole document = identity; filtered view = list of matching lines), so search filtering,
follow, and reloads all go through one abstraction. View models (CommunityToolkit.Mvvm) own documents,
marshal `LogDocument.Changed` to the UI thread, and never do I/O on the UI thread.

**Tech Stack:** .NET 10, Avalonia 12.2.x (Avalonia, Avalonia.Desktop, Avalonia.Themes.Fluent,
Avalonia.Fonts.Inter not required), CommunityToolkit.Mvvm, Avalonia.Headless (+ Avalonia.Headless.XUnit
if it supports xUnit v3; otherwise a small `HeadlessUnitTestSession` fixture), xUnit v3, MLogPad.Core.

**Spec:** `docs/superpowers/specs/2026-12-09-mlogpad-design.md` (§7.1 lock/change reactions, §7.10
Unicode, §8 GUI, §10 config, §11 performance, §12 edge cases, §13 testing, §15 phase 3). Phase 2 status:
`docs/status/2026-12-10-phase2-status.md` ("Prima della fase 3" items are in Task 8 and Task 2).

## Global Constraints

- Phase 1/2 constraints still hold: net10.0, nullable, warnings as errors, `export PATH="$HOME/.dotnet:$PATH"`,
  tests via `dotnet test` (Microsoft.Testing.Platform), never load a whole file, no memory-mapping.
- Read-only: the GUI never writes to an opened file (editing is Phase 6). Export writes only to a new
  user-chosen file.
- **No I/O and no long work on the UI thread** (spec §11): line fetching, search, lock changes, export,
  opening run off the UI thread; results are posted back with `Dispatcher.UIThread.Post`. Long operations
  are cancellable and show progress.
- Performance (spec §11, warm cache, local NVMe): first screen visible after open ≤ 200 ms for any size
  (do not wait for indexing: render from the lines known so far); jump anywhere (indexed) and render
  ≤ 16 ms; memory for a read-only document ≤ 64 MB cache + ≤ 4 B/line index + UI.
- Line numbers shown are 1-based; line counts can exceed 2^31 (use `long` everywhere; scrollbars map
  `long` rows to `double` without losing the ability to reach the last line).
- Display cap: a line is displayed up to **65,536 bytes** (`LineText.DefaultMaxBytes`); a truncated line
  ends with ` … [line truncated: <N> bytes]` drawn in a dim style. Copy/export of a truncated line uses
  the full line (read with `int.MaxValue`).
- Clipboard limit: copying more than **64 MB** (UTF-16 chars × 2) is refused with an offer to
  "Export selection to file" (spec §7.6).
- Unicode (spec §7.10): shaping via Avalonia `TextLayout` for visible lines only, with a cache of shaped
  lines; caret/selection unit = grapheme cluster (`System.Globalization.StringInfo` /
  `TextElementEnumerator`); bidi per line (visual caret movement and hit-testing via `TextLayout`);
  wide chars/emoji at real width with font fallback; control characters drawn visibly (C0 → U+2400 +
  code, e.g. NUL → `␀`, except TAB); invalid sequences shown as U+FFFD (Core already decodes so).
  Tabs: configurable width (default 4) on a column grid measured in the font's average advance.
- Horizontal extent = widest line measured so far among lines rendered in this tab (not a file scan).
- Lock modes: selector + always-visible indicator; on Linux/macOS the label says "(advisory)".
- Config: per-user directory `%APPDATA%\MLogPad` (Windows), `$XDG_CONFIG_HOME/mlogpad` or
  `~/.config/mlogpad` (Linux), `~/Library/Application Support/MLogPad` (macOS); `settings.json`;
  missing/invalid config never prevents opening a file (defaults + a status message).
- Theme follows the OS (Fluent, `RequestedThemeVariant = Default`); default font: first installed of
  `Cascadia Mono`, `JetBrains Mono`, `DejaVu Sans Mono`, `Menlo`, `Consolas`, then `monospace`.
- Allowed new packages: Avalonia*, CommunityToolkit.Mvvm. Core stays UI-free and System.IO.Hashing-only.
- Executable name `mlogpad-gui`; `mlogpad-gui file1 file2` opens each file in a tab.

## Deviations from the spec (designer's calls, flagged for the product owner)

- "Go to time", "next/previous error" and the level filter need format profiles → Phase 5. Phase 3
  ships go to line, bookmarks, search, find all, filtered view.
- Recent files: last 20, stored in `settings.json`.
- Bookmarks are per tab, in memory (spec), shortcut Ctrl+F2 toggle, F2 / Shift+F2 next/previous.

## Review Focus

1. **Huge file opened while still indexing** → the first screen appears within 200 ms, the scrollbar
   grows as indexing proceeds, the user can scroll/jump into the indexed part, and nothing freezes
   (Task 7 test: open a 2 GB LogGen file in the headless app; first frame and a jump within budget).
2. **File rotated / truncated / deleted while displayed, with follow on and off** → view stays usable,
   status/notification shows what happened, follow continues on the new file (Task 7 tests).
3. **Lines with mixed scripts (Arabic + Latin, CJK, emoji ZWJ, combining marks, control chars,
   invalid UTF-8)** → drawn without crashes, caret moves by grapheme, copy returns exact text
   (Task 5/6 tests with the LogGen Unicode corpus).
4. **Search on a file with millions of hits / filtered view with millions of rows** → UI stays
   responsive, memory bounded (results capped with a visible note), cancel works (Task 10 test).
5. **Lock change refused or file locked by another process at open** → clear message, previous mode kept,
   tab still usable or a clear error tab (Task 8 tests).

---

## File Structure

```
src/MLogPad.Core/Documents/LogDocument.cs     ChangeLockMode exception types (Task 8)
src/MLogPad.Gui/MLogPad.Gui.csproj            AssemblyName mlogpad-gui, WinExe
src/MLogPad.Gui/{Program.cs, App.axaml(.cs)}  startup, theme, args
src/MLogPad.Gui/Settings/{AppSettings.cs, SettingsStore.cs, ConfigDirectory.cs}
src/MLogPad.Gui/TextView/IRowSource.cs        rows → document lines
src/MLogPad.Gui/TextView/DocumentRowSource.cs identity rows
src/MLogPad.Gui/TextView/FilteredRowSource.cs matching lines (Task 10)
src/MLogPad.Gui/TextView/VisibleLineCache.cs  async fetch of display lines
src/MLogPad.Gui/TextView/DisplayText.cs       control-char mapping, truncation marker
src/MLogPad.Gui/TextView/Viewport.cs          scroll math
src/MLogPad.Gui/TextView/TextPosition.cs, SelectionModel.cs, GraphemeNavigator.cs   (Task 6)
src/MLogPad.Gui/TextView/LogTextView.cs       Avalonia control: render, input
src/MLogPad.Gui/TextView/ShapedLineCache.cs   TextLayout cache
src/MLogPad.Gui/TextView/HighlightSpans.cs    search highlights (Task 9)
src/MLogPad.Gui/ViewModels/{MainWindowViewModel.cs, DocumentViewModel.cs, StatusBarViewModel.cs,
    SearchViewModel.cs, FindAllViewModel.cs, LockModeViewModel.cs, ExportService.cs}
src/MLogPad.Gui/Views/{MainWindow.axaml, DocumentView.axaml, SearchBar.axaml, FindAllPanel.axaml,
    StatusBar.axaml, GoToLineDialog.axaml, MessageDialog.axaml}
tests/MLogPad.Gui.Tests/...                    logic tests + headless UI tests
tools/LogGen/UnicodeCorpus.cs                  multi-script samples (Task 5)
benchmarks/MLogPad.Benchmarks/GuiBenchmarks.cs (Task 13)
docs/gui.md, docs/perf/phase3.md               (Task 13)
```

---

### Task 1: GUI project, app shell, settings

**Files:** Create `src/MLogPad.Gui/{MLogPad.Gui.csproj, Program.cs, App.axaml, App.axaml.cs,
Views/MainWindow.axaml(.cs), ViewModels/MainWindowViewModel.cs, Settings/{AppSettings.cs,
SettingsStore.cs, ConfigDirectory.cs}}`, `tests/MLogPad.Gui.Tests/{MLogPad.Gui.Tests.csproj,
TestSupport/HeadlessApp.cs, SettingsStoreTests.cs, AppShellTests.cs}`; modify `MLogPad.slnx`.

**Interfaces — Produces:**

```csharp
public sealed record AppSettings {            // System.Text.Json, camelCase, unknown props ignored
    public string? FontFamily { get; init; }  // null = default list (Global Constraints)
    public double FontSize { get; init; } = 13;
    public int TabWidth { get; init; } = 4;
    public string DefaultLockMode { get; init; } = "none";
    public IReadOnlyList<string> RecentFiles { get; init; } = [];
}
public static class ConfigDirectory { public static string Resolve(); }          // per-OS rule
public sealed class SettingsStore {
    public SettingsStore(string directory);
    public (AppSettings Settings, string? Warning) Load();   // missing → defaults, no warning; invalid JSON → defaults + warning text
    public void Save(AppSettings s);                         // write temp file + File.Move overwrite
}
public partial class MainWindowViewModel : ObservableObject {
    public ObservableCollection<DocumentViewModel> Tabs { get; }   // DocumentViewModel: Task 7 (Task 1 uses a placeholder with Title/Path)
    public DocumentViewModel? SelectedTab { get; set; }
    public string? StatusMessage { get; set; }
}
```
- Program: `mlogpad-gui [files...]`; App opens each argument in a tab (Task 1: placeholder tab with the
  file name as title; real document in Task 7). Window title `MLogPad`, Fluent theme, OS theme variant.
- Headless test support: verify whether `Avalonia.Headless.XUnit` 12.2.x works with xUnit v3
  (`[AvaloniaFact]`); if not, write `HeadlessApp` (a fixture starting `HeadlessUnitTestSession` once and
  running test bodies via `session.Dispatch`). Use Skia (`UseSkia()`, `UseHeadlessDrawing = false`) so
  tests can capture rendered frames.

- [ ] **Step 1: Failing tests:** `Load_Missing_ReturnsDefaults`; `Load_InvalidJson_DefaultsWithWarning`;
  `Save_Then_Load_RoundTrips`; `ConfigDirectory_Linux_HonorsXdg` (set `XDG_CONFIG_HOME` → `<it>/mlogpad`);
  `App_WithTwoArgs_OpensTwoTabs` (headless: titles = file names); `MainWindow_RendersFrame` (captured
  frame not null, size > 0).
- [ ] **Step 2:** run → FAIL (RED captured). **Step 3:** implement. **Step 4:** run → PASS; also
  `dotnet build src/MLogPad.Gui` produces `mlogpad-gui`.
- [ ] **Step 5: Commit** `feat(gui): app shell, settings, headless test harness`

---

### Task 2: Row sources, display text, visible-line cache

**Files:** Create `TextView/{IRowSource.cs, DocumentRowSource.cs, DisplayText.cs, VisibleLineCache.cs}`;
Test `RowSourceTests.cs`, `DisplayTextTests.cs`, `VisibleLineCacheTests.cs`.

**Interfaces — Produces:**

```csharp
public interface IRowSource {
    long RowCount { get; }                 // may grow (indexing, follow) or reset (reload)
    long Version { get; }                  // changes when rows are renumbered (reload/rotate/filter change)
    long DocumentLine(long row);           // 0-based document line of a row
    long RowOfLine(long documentLine);     // nearest row at or after the line; -1 if none
    event EventHandler? Changed;           // raised on any thread
}
public sealed class DocumentRowSource : IRowSource { public DocumentRowSource(LogDocument doc); }
public readonly record struct DisplayLine(long Row, long DocumentLine, string Text, bool Truncated, long FullByteLength);
public static class DisplayText {
    public static string ForDisplay(string text);   // C0 except TAB and DEL → U+2400+code / U+2421; others unchanged
    public const string TruncationFormat = " … [line truncated: {0} bytes]";
}
public sealed class VisibleLineCache : IDisposable {
    public VisibleLineCache(ITextDocument doc, IRowSource rows, int capacity = 4096);
    public bool TryGet(long row, out DisplayLine line);           // never blocks; miss schedules a fetch
    public void Prefetch(long firstRow, int count);               // background fetch of a window
    public event EventHandler? LinesArrived;                      // raised (any thread) after a batch
    public void Invalidate();                                     // on Version change / reload
}
```
- `VisibleLineCache` fetches on the thread pool with `TryGetLine(line, maxBytes: 65536)` against one
  generation (`LogDocument.Generation` captured per batch; a batch whose generation changed is dropped
  and re-requested), coalesces requests (only the latest window is fetched), LRU capacity 4096 rows.
  `FullByteLength` = `NextLineStart − StartOffset` (or `ByteLength − StartOffset` for the last line).

- [ ] **Step 1: Failing tests:** identity mapping incl. `RowCount` growth while indexing (event raised);
  `DisplayText` maps `"\0a\u001Bb\tc\u007F"` → `"␀a␛b\tc␡"`; cache miss returns false then
  `LinesArrived` fires and `TryGet` returns the text; truncated 100 KB line → `Truncated=true`,
  `FullByteLength=100000`; generation change during fetch (truncate file + `CheckForChangesAsync`)
  → stale batch not served; 10,000 rapid `Prefetch` calls → bounded work (fetch count < 50).
- [ ] **Step 2–4:** RED → implement → GREEN.
- [ ] **Step 5: Commit** `feat(gui): row sources and visible-line cache`

---

### Task 3: Viewport and scroll math

**Files:** Create `TextView/Viewport.cs`; Test `ViewportTests.cs`.

**Interfaces — Produces:**

```csharp
public sealed class Viewport {
    public long TopRow { get; }   public int VisibleRows { get; }   public double HorizontalOffset { get; }
    public double WidestLine { get; }                 // monotonic per tab (Global Constraints)
    public void SetSize(double width, double height, double lineHeight);
    public void SetRowCount(long rowCount);           // clamps TopRow
    public void ScrollRows(long delta); public void ScrollPages(int delta);
    public void ScrollTo(long row, ScrollAlign align); // Top | Center | MinimalReveal
    public void ScrollToEnd();
    public void SetHorizontal(double offset); public void ReportLineWidth(double width);
    public bool IsAtEnd { get; }                      // last row visible (follow keeps this)
    public double ScrollBarValue { get; }  public double ScrollBarMaximum { get; }   // ≤ 1e9 steps
    public void SetFromScrollBar(double value);      // exact first/last row reachable
}
public enum ScrollAlign { Top, Center, MinimalReveal }
```

- [ ] **Step 1: Failing tests:** clamp at both ends; `ScrollTo(row, Center)`; `RowCount = 5_000_000_000`
  → scrollbar max ≤ 1e9, `SetFromScrollBar(max)` shows the last row, `SetFromScrollBar(0)` row 0;
  `IsAtEnd` stays true when rows grow if it was true and `ScrollToEnd` called (follow behavior lives
  in Task 7 — here only the primitive); `ReportLineWidth` keeps max; row count shrink (reload) clamps.
- [ ] **Step 2–4:** RED → implement → GREEN. **Step 5: Commit** `feat(gui): viewport scroll math`

---

### Task 4: LogTextView rendering, scrolling, gutter

**Files:** Create `TextView/{LogTextView.cs, ShapedLineCache.cs}`, `Views/DocumentView.axaml(.cs)`;
Test `LogTextViewTests.cs` (headless).

**Interfaces:**
- Consumes: `IRowSource`, `VisibleLineCache`, `Viewport`, `DisplayText`, `AppSettings` (font, size, tab width).
- Produces: `public sealed class LogTextView : Control` with styled properties `Document (ITextDocument?)`,
  `Rows (IRowSource?)`, `FontFamily`, `FontSize`, `TabWidth`, `ShowLineNumbers (default true)`;
  methods `ScrollToRow(long row, ScrollAlign align)`, `ScrollToEnd()`; property `Viewport Viewport`;
  event `ViewportChanged`. Internals: draws gutter (document line numbers, 1-based, right-aligned, width
  from digits of max line number seen) + text area; vertical and horizontal `ScrollBar`s; mouse wheel
  (3 rows, Shift = horizontal), PageUp/PageDown/Ctrl+Home/Ctrl+End keyboard scrolling; missing rows
  drawn empty and redrawn on `LinesArrived`; `ShapedLineCache` keeps `TextLayout`s for ≈ 2× visible rows
  keyed by (row source version, row, text hash, font settings); tabs via
  `TextParagraphProperties` incremental tab = TabWidth × average char width; truncation marker dim.

- [ ] **Step 1: Failing tests (headless, Skia frame capture):** 1,000-line doc: first frame shows line 1
  text (assert via `ShapedLineCache` contents or hit-test of row 0 text — not pixels); `ScrollToRow(500,
  Top)` → `Viewport.TopRow == 500` and the frame's first rendered row is 500; Ctrl+End → last row
  visible; wheel delta −1 scrolls 3 rows; 10 MB single line → horizontal scrollbar max ≈ measured width,
  truncation marker present; gutter shows `1000` width for 1,000 lines; render never calls
  `TryGetLine` on the UI thread (inject a test `ITextDocument` that asserts
  `!Dispatcher.UIThread.CheckAccess()` inside `TryGetLine`).
- [ ] **Step 2–4:** RED → implement → GREEN. **Step 5: Commit** `feat(gui): log text view rendering and scrolling`

---

### Task 5: Unicode rendering and test corpus

**Files:** Create `tools/LogGen/UnicodeCorpus.cs`; modify `LogTextView.cs`/`ShapedLineCache.cs` as needed;
Test `UnicodeRenderingTests.cs` (headless).

**Interfaces — Produces:** `public static class UnicodeCorpus { public static IReadOnlyList<(string Name,
string Text)> Samples { get; } public static void WriteFile(string path, Encoding encoding); }` with named
samples: `latin-accents`, `combining` ("é ñ"), `cjk` ("日本語のログ 中文日志 한국어 로그"),
`emoji-zwj` ("👩‍💻 deploy ✅ 🇮🇹"), `arabic-mixed` ("ERROR خطأ في الاتصال id=42"),
`hebrew-mixed` ("WARN שגיאה 17"), `devanagari` ("त्रुटि"), `thai` ("ข้อผิดพลาด"), `control`
("a\0b\u001Bc"), `invalid-utf8` (bytes `61 FF 62` in the UTF-8 file), `long-combining` (200 combining
marks on one base).

- [ ] **Step 1: Failing tests:** corpus file (UTF-8 and UTF-16 LE) renders every sample without
  exceptions; for each sample the shaped `TextLayout` width > 0 and its text equals `DisplayText.ForDisplay`
  of the decoded line; `cjk` width ≥ 1.8 × width of the same count of ASCII chars (wide glyphs);
  `arabic-mixed`: `TextLayout` reports more than one bidi run / RTL run present; `invalid-utf8` line
  contains U+FFFD; `control` line contains `␀` and `␛`; a font lacking CJK still renders (fallback):
  set FontFamily = "DejaVu Sans Mono" and assert no `TextLayout` glyph run uses glyph index 0 for CJK
  (or document the check used if the API differs).
- [ ] **Step 2–4:** RED → implement fixes → GREEN.
- [ ] **Step 5: Commit** `feat(gui): full Unicode rendering with test corpus`

---

### Task 6: Caret, selection, copy

**Files:** Create `TextView/{TextPosition.cs, GraphemeNavigator.cs, SelectionModel.cs}`; modify
`LogTextView.cs`; Test `GraphemeNavigatorTests.cs`, `SelectionModelTests.cs`, `CaretInputTests.cs` (headless).

**Interfaces — Produces:**

```csharp
public readonly record struct TextPosition(long Row, int CharIndex) : IComparable<TextPosition>;
public static class GraphemeNavigator {
    public static int Next(string text, int index); public static int Previous(string text, int index);
    public static int WordRight(string text, int index); public static int WordLeft(string text, int index);
}
public sealed class SelectionModel {
    public TextPosition Caret { get; } public TextPosition Anchor { get; } public bool IsEmpty { get; }
    public void MoveTo(TextPosition p, bool extend); public void SelectAll(long rowCount);
    public (TextPosition Start, TextPosition End) Ordered { get; }
}
```
- `LogTextView`: click places caret via `TextLayout.HitTestPoint` (bidi-correct), drag/Shift+click
  extends, double-click selects word, arrows move by grapheme in **visual** order (`TextLayout`
  caret navigation), Home/End, Ctrl+arrows by word, Shift extends, Ctrl+A select all, caret drawn
  blinking; selection drawn as `TextLayout.HitTestTextRange` rectangles (possibly discontinuous in bidi).
- `Task<string?> LogTextView.GetSelectedTextAsync(CancellationToken)` builds the text off the UI thread
  from full lines (`TryGetLine(..., int.MaxValue)`), joined with `\n`; returns null and raises
  `CopyTooLarge` when > 64 MB (spec clipboard limit). Ctrl+C / Ctrl+Insert copies via
  `TopLevel.Clipboard`.

- [ ] **Step 1: Failing tests:** `GraphemeNavigator` over corpus samples: Next/Previous never split
  `"👩‍💻"`, `"🇮🇹"`, `"é"`, Hangul, Devanagari conjuncts; word boundaries on
  `"foo.bar baz"`; selection ordering when caret before anchor; headless: Shift+Right×3 on
  `"éxy"` selects `"éxy"`; Ctrl+A + copy on 3 lines → `"a\nb\nc"`; copy of a truncated
  line returns the full line; copy > 64 MB (generated file) → null + `CopyTooLarge` raised.
- [ ] **Step 2–4:** RED → implement → GREEN. **Step 5: Commit** `feat(gui): grapheme-aware caret, selection and copy`

---

### Task 7: Document tabs, status bar, change handling, follow

**Files:** Create `ViewModels/{DocumentViewModel.cs, StatusBarViewModel.cs}`, `Views/StatusBar.axaml`;
modify `MainWindowViewModel.cs`, `MainWindow.axaml`, `DocumentView.axaml`; Test `DocumentViewModelTests.cs`,
`OpenFileTests.cs`.

**Interfaces — Produces:**

```csharp
public partial class DocumentViewModel : ObservableObject, IAsyncDisposable {
    public static Task<DocumentViewModel> OpenAsync(string path, LockMode mode, AppSettings s, CancellationToken ct); // LogDocument.Open on thread pool
    public LogDocument Document { get; } public IRowSource Rows { get; set; }   // Rows swapped by Task 10
    public string Title { get; } public string Path { get; }
    public bool Follow { get; set; }                 // sets LogDocument.Follow; scroll to end on Appended when true
    public string? Notification { get; }             // e.g. "File rotated — now showing the new file"
    public StatusBarViewModel Status { get; }
    public event EventHandler? ScrollToEndRequested;
}
public partial class StatusBarViewModel : ObservableObject {
    public string Encoding { get; } public string LineEnding { get; } public string Size { get; }
    public string Lines { get; }        // "1,234,567 lines" or "1,234,567 lines (indexing 42%)"
    public string LockMode { get; }     // "Lock: none (advisory)" on Unix
    public string FollowState { get; }  public string Mode { get; } = "View";   public string FileState { get; } // "", "File deleted", "File not available"
}
```
- Change reactions (spec §7.1 table): `IndexProgress` → status (throttled to ≤ 10 updates/s);
  `Appended` → rows grow, scroll to end if Follow; `Reloaded` → keep top row if possible, notification
  "File was truncated or replaced — reloaded"; `Rotated` → notification "File rotated — now showing the
  new file", scroll to end if Follow; `Deleted` → FileState "File deleted or moved". All handlers marshal
  to the UI thread.
- Open errors (missing, permission, directory, locked, invalid encoding) → `MessageDialog` with the
  CLI-equivalent message; no tab added. Binary file (NUL in the first 64 KiB) → tab opens with a warning
  notification "This looks like a binary file".
- Close tab disposes the document (Ctrl+W, middle click, × button).

- [ ] **Step 1: Failing tests:** open 2 GB LogGen file (opt-in `MLOGPAD_LARGE_TESTS=1`, else 200 MB):
  `OpenAsync` returns and first frame rendered ≤ 200 ms warm (Stopwatch), status shows "indexing";
  append 3 lines with Follow → `ScrollToEndRequested` and `Rows.RowCount` +3; rotation (rename + new
  file) → notification text exact; truncate → reloaded notification; delete → FileState; missing file →
  error message, `Tabs.Count` unchanged; binary file → warning; closing a tab disposes (file can be
  deleted on Windows semantics test skipped on Unix; on Unix assert `Document` disposed flag).
- [ ] **Step 2–4:** RED → implement → GREEN. **Step 5: Commit** `feat(gui): document tabs, status bar, change handling, follow`

---

### Task 8: Lock mode UI (+ Core ChangeLockMode error types)

**Files:** Modify `src/MLogPad.Core/Documents/LogDocument.cs` (ChangeLockMode); Create
`ViewModels/LockModeViewModel.cs`; modify `StatusBar.axaml`/`DocumentView.axaml`; Test
`tests/MLogPad.Core.Tests/ChangeLockModeErrorTests.cs`, `LockModeViewModelTests.cs`.

**Interfaces — Produces:**
- Core: `ChangeLockMode` throws `FileNotFoundException` when the path vanished, `UnauthorizedAccessException`
  on access denied, `PathIsDirectoryException` for a directory, `FileLockException` only for sharing/lock
  refusals; state unchanged on any failure (existing rollback guarantee).
- GUI: `LockModeViewModel { IReadOnlyList<LockMode> Modes; LockMode Current; Task<bool> ChangeAsync(LockMode m);
  string Label; }` — `ChangeAsync` runs `ChangeLockMode` on the thread pool; on failure shows the message,
  keeps the previous mode, returns false. Before raising to Write/Exclusive: if the file grew in the last
  5 s → confirm "This file appears to be actively written. Locking it may make the writing application
  fail. Lock anyway?"; on Windows with Follow on → also "Locking will make the logger's rotation fail."
  Label: `"Lock: <mode>"` + `" (advisory)"` on Linux/macOS. Default mode for new tabs from
  `AppSettings.DefaultLockMode`.

- [ ] **Step 1: Failing tests:** Core: vanished path → FileNotFoundException, mode unchanged; held
  exclusively by another FileStream (`FileShare.None`) → FileLockException; GUI: refused change keeps mode
  and sets an error message; growing file → confirmation requested (inject `IUserPrompt` returning false →
  mode unchanged); label contains "(advisory)" on Linux.
- [ ] **Step 2–4:** RED → implement → GREEN. **Step 5: Commit** `feat(gui): lock mode UI; fix(core): ChangeLockMode error types`

---

### Task 9: Search bar (find next/previous, highlights)

**Files:** Create `ViewModels/SearchViewModel.cs`, `Views/SearchBar.axaml`, `TextView/HighlightSpans.cs`;
modify `LogTextView.cs`; Test `SearchViewModelTests.cs`, `HighlightTests.cs`.

**Interfaces — Produces:**
- `SearchViewModel { string Pattern; bool Regex; bool MatchCase; bool WholeWord; string? Error;
  Task FindNextAsync(); Task FindPreviousAsync(); void Cancel(); bool IsSearching; }` using
  `SearchEngine.FindNextAsync(doc, query, fromLine, fromChar, backward)` from the caret; wraps around
  once with a status "Search wrapped"; not found → "Not found"; invalid regex → `Error` text, no search.
- `HighlightSpans.For(string text, TextMatcher matcher) → IReadOnlyList<(int Start, int Length)>`;
  `LogTextView.Highlighter` (TextMatcher?) highlights all matches in visible lines (background brush),
  current match stronger; computed when lines are shaped (cached with the shaped line).
- Shortcuts: Ctrl+F focus bar, Enter/F3 next, Shift+Enter/Shift+F3 previous, Esc closes bar.

- [ ] **Step 1: Failing tests:** next/previous order across lines and within a line; wrap message;
  regex error message; whole word; selection set to the match and viewport reveals it (`MinimalReveal`);
  highlight spans for `"error x error"` = (0,5),(8,5); search on the UI thread never blocks (the await
  returns to the dispatcher; assert `FindNextAsync` completes while the dispatcher keeps pumping).
- [ ] **Step 2–4:** RED → implement → GREEN. **Step 5: Commit** `feat(gui): search bar with highlights`

---

### Task 10: Find all panel and filtered view

**Files:** Create `ViewModels/FindAllViewModel.cs`, `Views/FindAllPanel.axaml`,
`TextView/FilteredRowSource.cs`; modify `DocumentViewModel.cs`; Test `FindAllViewModelTests.cs`,
`FilteredRowSourceTests.cs`.

**Interfaces — Produces:**
- `FindAllViewModel { Task RunAsync(SearchQuery q); void Cancel(); long MatchingLines; bool Capped;
  IReadOnlyList<FindAllItem> Items (virtualized, appended in batches ≤ 10/s); }` —
  `FindAllItem(long DocumentLine, string Preview)` (preview ≤ 200 chars around first hit, fetched lazily).
  Cap: **1,000,000 matching lines** → stop, `Capped = true`, panel note "Showing the first 1,000,000
  matching lines". Double-click/Enter on an item → main view scrolls to the line (Center) and selects the hit.
- `FilteredRowSource(IReadOnlyList<long> matchingLines)` (chunked `long` storage, grows while the search
  runs, raises `Changed`); `DocumentViewModel.FilterEnabled` toggles `Rows` between `DocumentRowSource`
  and the filtered source; the gutter shows real line numbers; caret/selection in filtered view map
  through `DocumentLine(row)`; toggling back keeps the current document line in view.
- Search re-runs are cancelled when the query changes; new results replace old ones.

- [ ] **Step 1: Failing tests:** 100,000-line file with every 10th line matching → 10,000 items in order,
  filtered `RowCount == 10,000`, `DocumentLine(5) == 59` (lines 9,19,...) etc. (choose the pattern so
  the expectation is exact); a dense file where every line matches with 1,200,000 lines → `Capped`,
  `MatchingLines == 1,000,000`, process memory growth < 64 MB for the list; cancel mid-run stops
  within 200 ms; toggling filter keeps the current line visible; double-click item → viewport centered.
- [ ] **Step 2–4:** RED → implement → GREEN. **Step 5: Commit** `feat(gui): find all and filtered view`

---

### Task 11: Navigation and file handling (go to line, bookmarks, open, recent, drag & drop)

**Files:** Create `Views/GoToLineDialog.axaml(.cs)`; modify `MainWindowViewModel.cs`, `DocumentViewModel.cs`,
`MainWindow.axaml`; Test `NavigationTests.cs`, `RecentFilesTests.cs`.

**Interfaces — Produces:** `DocumentViewModel.GoToLine(long oneBasedLine)` (clamped; beyond indexed
lines → waits for the index asynchronously with a status "Waiting for indexing…", cancellable);
`ToggleBookmark()`, `NextBookmark()`, `PreviousBookmark()`, `IReadOnlyCollection<long> Bookmarks`
(document lines; shown as a marker in the gutter; cleared on reload/rotation with a notification);
`MainWindowViewModel.OpenFilesAsync(IEnumerable<string>)` (used by args, dialog, drag & drop, recent);
`RecentFiles` (most recent first, max 20, de-duplicated by full path, persisted via `SettingsStore`);
menu: File (Open… Ctrl+O, Open Recent, Close Tab Ctrl+W, Export…, Exit), View (Follow Ctrl+Shift+F,
Filtered view, Line numbers, Font…), Go (Go to Line Ctrl+G, bookmarks), Search (Find Ctrl+F, Find All
Ctrl+Shift+A).

- [ ] **Step 1: Failing tests:** go to line 500 of 1,000 → centered; go to 0 or > count clamps; go to a
  line not yet indexed (slow index simulated by a large file) completes after indexing; bookmarks
  toggle/next/prev wrap; recent list ordering, max 20, dedupe, persisted and reloaded; opening an already
  open path activates its tab instead of a duplicate; drag & drop of two files (headless `DragDrop` event
  raise) opens two tabs.
- [ ] **Step 2–4:** RED → implement → GREEN. **Step 5: Commit** `feat(gui): go to line, bookmarks, open/recent/drag-drop`

---

### Task 12: Export selection / filtered lines

**Files:** Create `ViewModels/ExportService.cs`; modify menus; Test `ExportServiceTests.cs`.

**Interfaces — Produces:** `ExportService.ExportAsync(ITextDocument doc, IRowSource rows, long firstRow,
long lastRow, string targetPath, IProgress<double> progress, CancellationToken ct) → Task<long linesWritten>`;
selection export uses the selection's row range (partial first/last line trimmed to the selection);
filtered export uses all filtered rows. Output: UTF-8 without BOM, `\n` line endings **[call]**; written
to `<target>.tmp` then moved over the target; cancelled → temp deleted, target untouched. Target path equal
to the open document's path is refused.

- [ ] **Step 1: Failing tests:** export rows 2–4 → exact text; filtered export of every 10th line;
  partial selection trims; cancel mid-export (large file) leaves no target and no temp; same-path refused;
  UTF-16 source → UTF-8 output.
- [ ] **Step 2–4:** RED → implement → GREEN. **Step 5: Commit** `feat(gui): export selection and filtered lines`

---

### Task 13: Performance verification and docs

**Files:** Create `benchmarks/MLogPad.Benchmarks/GuiBenchmarks.cs` (headless), `docs/gui.md`,
`docs/perf/phase3.md`.

- Measure (warm, headless Skia, same machine section as `docs/perf/phase1.md`): time from `OpenAsync`
  start to first rendered frame on 1 GiB and 5 GiB LogGen files (target ≤ 200 ms); jump to a random
  indexed line + render (target ≤ 16 ms, mean and p95 over 100 jumps); scroll one page + render;
  managed memory of an open 1 GiB document after indexing (target ≤ 64 MB cache + ≤ 4 B/line + UI);
  find all on 1 GiB (few hits) responsiveness (UI dispatcher latency p95 while searching ≤ 50 ms).
  A miss is a defect: fix (separate `perf:` commit), re-run, before/after in `docs/perf/phase3.md`.
- Manual smoke on the real desktop (DISPLAY available): launch `mlogpad-gui <1 GiB file>`, take a
  screenshot of the window (any available tool) and attach the path in the report; open the Unicode
  corpus and screenshot it.
- `docs/gui.md`: user guide (audiences: developers, support staff): opening files, navigation,
  search/find all/filter, bookmarks, follow, lock modes (link `docs/locking.md`), copy limits, export,
  settings file location and keys, keyboard shortcuts table, known limitations (Phase 5/6 features).

- [ ] **Step 1:** benchmarks written and run. **Step 2:** fix misses. **Step 3:** screenshots + docs.
- [ ] **Step 4: Commit** `perf(gui): benchmarks; docs: GUI guide`

---

## Out of scope (later phases)

TUI (Phase 4); profiles, go to time, next/previous error, level filter, highlighting rules (Phase 5);
edit mode, piece tree, IME composition, save (Phase 6); packaging, `.app` bundle (Phase 7).
