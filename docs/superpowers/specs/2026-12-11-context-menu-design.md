# LogLens Studio — text context menu (short design)

- **Date:** 2026-12-11
- **Status:** Approved by product owner (2026-12-11): "si procedi in questo modo".

## Intent

Right-clicking selected text in LogLens Studio does nothing today; users expect the usual context menu.
LogLens Studio is read-only until Phase 6, so the menu offers what makes sense on a read-only log.

## Goals

- Right-click in the text opens a context menu:
  - **Copy** (Ctrl+C): enabled when the selection is not empty.
  - **Select All** (Ctrl+A).
  - **Find "‹selection›"**: puts the selected text in the search bar as a literal pattern (regular
    expression off; match case and whole word unchanged), opens the bar and finds the next occurrence
    after the selection.
  - **Find All "‹selection›"**: the same query, then find all (panel and filtered view as today).
  - **Export Selection…**: the existing File › Export with the selection.
  - **Toggle Bookmark** (Ctrl+F2): on the line of the caret.
- A new **Edit** menu in the menu bar with Copy, Select All, Find Selection, Find All of Selection.
- Right-click outside the selection (or with no selection) first moves the caret to the clicked position
  (clearing the selection), as text editors do; right-click inside the selection keeps it.
- The menu key and Shift+F10 open the same menu (Avalonia's context-request gesture).

## Non-goals

- Cut, Paste, Delete: they change the file; they come with editing in Phase 6 and are not shown before.

## Constraints and calls (designer)

- The find items are enabled only when the selection lies within one line and is at most 256 characters
  (a search pattern, not a block of text); the menu label shows at most 30 characters, then "…".
- The selected text for the find items is taken from the line text the view already holds (no file read on
  the UI thread); if it is not loaded yet, the find items are disabled.
- Labels are in English, like the rest of the UI.

## Approaches

1. **Commands on `DocumentViewModel`, menu in XAML (chosen).** The view reports the selection's search
   text with the selection; copy and select-all are requested from the view by events, as search matches
   already are (`SelectionRequested`). Both the context menu and the Edit menu bind the same commands.
2. Menu built in `LogTextView` code with its own handlers: simpler, but the Edit menu would duplicate the
   logic and the view model tests could not cover it.
