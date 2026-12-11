# Text Context Menu Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Right-click in LogLens Studio's text opens a context menu (Copy, Select All, Find / Find All of the
selection, Export Selection…, Toggle Bookmark), and an Edit menu offers the same text commands.

**Architecture:** `LogTextView` handles the right button (caret placement) and exposes the selection's search
text. `DocumentViewModel` gets the commands; copy and select-all are requested from the view by events, like
`SelectionRequested`. `DocumentView.axaml` attaches the `ContextMenu`; `MainWindow.axaml` adds the Edit menu.

**Tech Stack:** .NET 10, Avalonia 12, CommunityToolkit.Mvvm, xUnit with Avalonia.Headless.

**Spec:** `docs/superpowers/specs/2026-12-11-context-menu-design.md`

## Global Constraints

- Find items: enabled only for a selection within one row, non-empty, at most **256** characters; label shows at
  most **30** characters, then `…`.
- Find from the menu: literal pattern (`Regex = false`), match case and whole word unchanged.
- No Cut, Paste, Delete items. Labels in English.
- `TreatWarningsAsErrors` is on; every test via `dotnet test tests/LogLens.Gui.Tests`.

## Review Focus

- Right-click inside a multi-row selection keeps it (Task 1 test `RightClick_InsideSelection_KeepsIt`).
- Selection spanning two rows or longer than 256 chars → find items disabled (Task 2 tests).
- Selection whose row text is not loaded yet → search text null, find items disabled (Task 1 test).
- Find Selection with regex characters (`a.b(`) searches them literally (Task 2 test).
- Context menu on a filtered view: bookmark and find still use document lines (covered by existing
  `ToggleBookmark`/search code; Task 3 manual check).

---

### Task 1: Right button and selection search text in `LogTextView`

**Files:**
- Modify: `src/LogLens.Gui/TextView/LogTextView.Selection.cs` (`HandlePointerPressed`, new method)
- Test: `tests/LogLens.Gui.Tests/CaretInputTests.cs`

**Interfaces:**
- Produces: `public string? SelectionSearchText(int maxChars)` on `LogTextView`: the selected text when the
  selection is non-empty, on one row, the row's text is loaded (`TryGetText`) and the length is ≤ `maxChars`;
  else null. Never reads the file.

- [ ] **Step 1: Failing tests** in `CaretInputTests`:
  - `RightClick_OutsideSelection_MovesCaret`: text `"alpha beta\ngamma\n"`, select row 0 chars 0–5, right
    `MouseDown`/`MouseUp` at row 1 x = 2·charWidth → `Selection.IsEmpty` and `Caret == (1, 2)`.
  - `RightClick_InsideSelection_KeepsIt`: select (0,0)–(1,3), right-click at row 0 x = 2·charWidth →
    `Ordered == ((0,0),(1,3))`.
  - `SelectionSearchText_OneRow_ReturnsText`: select (0,6)–(0,10) → `SelectionSearchText(256) == "beta"`;
    `SelectionSearchText(3) == null`.
  - `SelectionSearchText_TwoRowsOrEmpty_ReturnsNull`: (0,0)–(1,1) → null; empty selection → null.
- [ ] **Step 2:** `dotnet test tests/LogLens.Gui.Tests --filter "FullyQualifiedName~CaretInputTests"` → the four fail.
- [ ] **Step 3:** Implement: in `HandlePointerPressed`, right button in the text area moves the caret (no
  extend, no drag, no capture) unless the clicked position is within `Selection.Ordered`; do not mark the event
  handled, so the `ContextMenu` still opens. Add `SelectionSearchText`.
- [ ] **Step 4:** Same command → all `CaretInputTests` pass.
- [ ] **Step 5:** Commit `feat(gui): right-click places the caret; selection search text`.

### Task 2: Text commands on `DocumentViewModel`

**Files:**
- Create: `src/LogLens.Gui/ViewModels/DocumentViewModel.TextCommands.cs`
- Modify: `src/LogLens.Gui/ViewModels/DocumentViewModel.cs` (`ReportSelection` gains the search text)
- Test: create `tests/LogLens.Gui.Tests/TextCommandsTests.cs`

**Interfaces:**
- Consumes: `SearchViewModel.Pattern`, `.Regex`, `.OpenCommand`, `.FindNextAsync()`; `RunFindAllCommand`.
- Produces on `DocumentViewModel`:
  - `public const int MaxSelectionSearchChars = 256; public const int MaxSelectionLabelChars = 30;`
  - `public void ReportSelection(TextPosition anchor, TextPosition caret, string? searchText = null)`
  - `public string? SelectionSearchText { get; }` (observable), `public string FindSelectionLabel` (`Find "x"`),
    `public string FindAllSelectionLabel` (`Find All "x"`); with no text: `Find Selection` / `Find All of Selection`.
  - `public bool HasSelection` (observable; anchor ≠ caret).
  - `CopyCommand` (CanExecute `HasSelection`) raises `event EventHandler? CopyRequested`;
    `SelectAllCommand` raises `event EventHandler? SelectAllRequested`.
  - `FindSelectionCommand`, `FindAllSelectionCommand` (CanExecute `SelectionSearchText is not null`).

- [ ] **Step 1: Failing tests** in `TextCommandsTests` (document `"x a.b( y\nz a.b( w\n"` opened with
  `DocumentViewModel.OpenAsync`):
  - `FindSelection_SetsLiteralPatternOpensBarAndSelectsNext`: `Search.Regex = true`; report selection (0,2)–(0,6)
    with text `"a.b("`; execute → `Search.Pattern == "a.b("`, `Search.Regex == false`, `Search.IsOpen`, selection
    becomes (1,2)–(1,6).
  - `FindAllSelection_RunsFindAll`: same selection → after `FindAll` completes, `FindAll.Results!.RowCount == 2`.
  - `FindCommands_DisabledWithoutSearchText`: report with `searchText: null` → both `CanExecute(null) == false`.
  - `Labels_TruncateAt30Chars`: 40-char text → `FindSelectionLabel == "Find \"" + first 30 + "…\""`.
  - `Copy_RaisesCopyRequested_OnlyWithSelection`: empty selection → `CanExecute` false; non-empty → event raised once.
  - `SelectAll_RaisesSelectAllRequested`.
- [ ] **Step 2:** `dotnet test tests/LogLens.Gui.Tests --filter "FullyQualifiedName~TextCommandsTests"` → fail (no such members).
- [ ] **Step 3:** Implement. `ReportSelection` keeps its old checks, stores the text only when length ≤
  `MaxSelectionSearchChars`, raises property changes and `NotifyCanExecuteChanged`. A selection set by `Select`
  (search match) clears the search text until the view reports again.
- [ ] **Step 4:** All GUI tests pass: `dotnet test tests/LogLens.Gui.Tests`.
- [ ] **Step 5:** Commit `feat(gui): copy, select all and find-selection commands`.

### Task 3: Context menu, Edit menu, docs

**Files:**
- Modify: `src/LogLens.Gui/Views/DocumentView.axaml` (`LogTextView.ContextMenu`), `DocumentView.axaml.cs`
  (handle `CopyRequested` → `TextView.CopyAsync()`, `SelectAllRequested` → `TextView.Selection.SelectAll(rows)`;
  `OnSelectionChanged` passes `TextView.SelectionSearchText(DocumentViewModel.MaxSelectionSearchChars)`)
- Modify: `src/LogLens.Gui/Views/MainWindow.axaml` (Edit menu between File and View)
- Modify: `docs/gui.md` (Copy section: context menu and Edit menu; shortcuts table unchanged)
- Test: `tests/LogLens.Gui.Tests/TextCommandsTests.cs`

**Interfaces:**
- Consumes: Task 1 `SelectionSearchText`; Task 2 commands, labels and events; `MainWindowViewModel.ExportCommand`
  (bound via `$parent[Window]` as the tab close button does).
- Context menu order: Copy (`Ctrl+C`), Select All (`Ctrl+A`), separator, Find "…", Find All "…", separator,
  Export Selection…, separator, Toggle Bookmark (`Ctrl+F2`). Edit menu: Copy, Select All, separator, Find
  Selection, Find All of Selection (headers bound to the labels).

- [ ] **Step 1: Failing tests** (headless main window with a tab):
  - `ContextMenu_HasItemsInOrder`: `TextView.ContextMenu` headers (separators skipped) equal
    `["_Copy", "Select _All", <find label>, <find all label>, "_Export Selection…", "Toggle _Bookmark"]`.
  - `ContextMenuCopy_PutsSelectionOnClipboard`: select "beta", execute the Copy item's command → clipboard text `"beta"`.
  - `EditMenu_Exists_WithCopyAndSelectAll`.
  - `SelectionChange_ReportsSearchTextToViewModel`: select (0,6)–(0,10) in the view → `vm.SelectionSearchText == "beta"`.
- [ ] **Step 2:** Run `TextCommandsTests` → the new ones fail.
- [ ] **Step 3:** Implement the XAML and wiring above.
- [ ] **Step 4:** `dotnet build -c Release` with 0 warnings; `dotnet test` (whole solution) passes.
- [ ] **Step 5:** Manual check: launch `loglens-studio`, right-click selected text; on a filtered view toggle a
  bookmark and find the selection.
- [ ] **Step 6:** Commit `feat(gui): text context menu and Edit menu; docs`.
