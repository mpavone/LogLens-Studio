# LogLens Studio — Open Folder and Find in Files (design)

- **Date:** 2026-12-11
- **Status:** Requested by the product owner (2026-12-11), who asked to proceed with the designer's calls
  ("procedi con gli altri sviluppi"). Every item marked **[call]** is a designer decision to review.

## Intent

Support staff and developers often receive or keep **folders** of logs (several files, rotated files,
subfolders per server or per day). Today LogLens Studio opens files one by one and searches one file at a
time. The product owner asked for:

1. **Open Folder:** choose a folder; a panel lists its files; clicking a file opens it in a tab.
2. **Find in Files:** search many files at once, with (1) a folder, (2) a file-name pattern, (3) an option to
   include subfolders, (4) the search text, (5) regular expressions.

## Goals

- Both features keep LogLens's promises: files are never locked, never loaded whole, the window never
  freezes, every long operation shows progress and can be cancelled.
- Results appear while the search runs; a click on a result opens the file at that line, with the match selected.

## Non-goals (v1)

- Replace in files; searching inside compressed files (`.gz`, `.zip`); watching the folder for new files
  (a **Refresh** button instead) **[call]**; remembering the folder or the search across restarts **[call]**.
- Find in Files in the CLI (it already has `loglens search` with globs).

## Design

### Shared: the sidebar **[call]**

A panel on the left of the main window, with two tabs, **Folder** and **Find in Files**, resizable with a
splitter and closable (✕). It is hidden until one of the two features is used.

### Open Folder

- **File › Open Folder…** (Ctrl+Shift+O) asks for a folder with the platform's folder picker.
- The **Folder** tab shows the folder path, a **Refresh** button and the list of entries:
  - `..` (the parent folder) first, unless the folder is a file-system root;
  - subfolders (name ending with `/`), then files, each sorted by name (ordinal, ignoring case) **[call]**;
  - for files, the size (1024-based units, as `stats`) and the last-modified time.
- **Click on a file** opens it in a tab (an already open file selects its tab), as File › Open.
  **Double-click or Enter on a folder** (or `..`) shows that folder **[call]**: a single click on a folder
  only selects it, so moving through the list never changes folder by accident.
- Hidden and system files are not listed; folders that cannot be read show the error in the panel instead of
  the list.

### Find in Files

- **Search › Find in Files…** (Ctrl+Shift+H **[call]**) shows the **Find in Files** tab. Its form:

  | Field | Default |
  |---|---|
  | Folder (text + **Browse…**) | the folder of the Folder tab, else empty **[call]** |
  | File pattern | `*` — several patterns separated by `;` (e.g. `*.log;*.txt`); matched on the file name only, ignoring case on Windows and macOS **[call]** |
  | Include subfolders | on **[call]** |
  | Search text | empty |
  | Regular expression, Match case, Whole word | off (the same options as the search bar) |

  **Search** (or Enter in a text field) starts; **Stop** cancels.
- Files are enumerated (sorted by relative path), then searched one after the other; each file's search uses
  the existing parallel engine (`SearchEngine.FindAllAsync`). Files are opened without monitoring and closed
  right after, never locked (read mode `None`).
- **Skipped files [call]:** binary files (a NUL byte in the first 64 KiB, the rule the GUI already uses) and
  files that cannot be opened (listed with the reason in a "skipped" count; the details are in the results).
- **Results** are a list grouped by file: a file row (`relative/path (N)`) followed by its matching lines
  (`line number: preview`, the preview built as in Find All: at most 200 characters around the first match).
  At most **100,000 matching lines** in total **[call]**; then the search stops with the note "Showing the
  first 100,000 matching lines".
- Status line under the form: while running "Searching 3 of 120: app.log"; at the end
  "N matching lines in M files (F files searched, S skipped)".
- **Click on a result line** opens the file (or selects its tab) and selects the match on that line, centred
  (waiting for indexing if needed, as Go to Line). A click on a file row opens the file.
- An invalid regular expression is shown in red in the form and nothing is searched.

## Approaches

1. **Sidebar in the main window (chosen).** Both features in one place, next to the tabs they open; the
   folder chosen in one is the default of the other.
2. Separate windows (a folder window, a Find in Files dialog): closer to the literal request ("una
   finestra"), but they hide or get lost behind the main window, and need their own window management on
   three platforms.
3. A file tree inside each tab: does not fit (a folder is not a document).

## Layers

- **Core** (`LogLens.Core`, testable without UI): `Files.FileFinder` (enumeration with patterns and
  recursion), `Search.FolderSearch` (sequential search of a file list, streaming per-file results, cap,
  skipped files), the binary check moved from the GUI to `Documents.BinaryCheck`.
- **GUI:** `FolderViewModel`, `FindInFilesViewModel`, `IAppDialogs.PickFolderAsync`,
  `DocumentViewModel.GoToMatch(line, start, length)`; views `FolderPanel`, `FindInFilesPanel` in a sidebar
  of `MainWindow`.

## Known limit

The engine indexes a file before searching it, so a file larger than the free memory is read twice from disk
(see [docs/perf/50gib.md](../../perf/50gib.md), finding 4). For a folder of logs that fit in memory this costs
little; a single-pass search is a separate improvement.
