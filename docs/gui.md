# LogLens Studio (`loglens-studio`): desktop viewer guide

LogLens Studio (`loglens-studio`) is LogLens's desktop window for reading log files of any size (tens of GB included). It
shows the first lines of a file at once, indexes the rest in the background, and lets you jump, search,
filter, bookmark, copy and export without loading the file into memory. It is **read-only**: it never
writes to the files it shows, and it never locks them.

Who it is for: developers reading logs on their own machine, and support staff who receive log files
from customers and need to find the interesting part quickly. For servers and scripts, use the
command-line tool instead ([docs/cli.md](cli.md)).

![A 10 GiB log open in LogLens Studio](perf/screenshots/phase3-10gib.png)

## Install and run

The [release archives](https://github.com/mpavone/LogLens-Studio/releases) contain a self-contained
`loglens-studio` for Linux x64, Windows x64 and macOS; no .NET install is needed (see "Getting started" in the
[README](../README.md#getting-started) for the Linux installer). From a clone of the repository, with the .NET 10
SDK:

```
dotnet run -c Release --project src/LogLens.Gui -- [file ...]
```

or build once and start the executable:

```
dotnet build -c Release src/LogLens.Gui
src/LogLens.Gui/bin/Release/net10.0/loglens-studio app.log other.log
```

Each file named on the command line opens in its own tab. If .NET is installed in a private folder
(for example `~/.dotnet`), set `export DOTNET_ROOT="$HOME/.dotnet"` first, as for the CLI.

## Opening files

- **File › Open…** (Ctrl+O): pick one or more files; each opens in a tab.
- **File › Open Folder…** (Ctrl+Shift+O): pick a folder; it is listed in the sidebar (see
  [Folders and Find in Files](#folders-and-find-in-files)).
- **File › Open Recent**: the last 20 files opened. A file that no longer exists is removed from the
  list when you try to open it.
- **Drag and drop** files from the file manager onto the window. Dropped folders are ignored.
- Opening a file that is already open selects its tab instead of opening a second one. Paths are
  compared in full; symbolic links are not resolved (see [Known limitations](#known-limitations)).
- A file that cannot be opened (missing, a directory, access denied, unsupported encoding) is reported
  in a dialog with the same message as the CLI; the other files still open.

The first screen appears at once, from the lines read so far; the status bar shows
`… lines (indexing …%)` until the whole file is indexed (about 1 s per 5 GB on a fast disk with the
file in the OS cache). You can scroll, search and copy while it indexes.

**Encodings.** UTF-8 (with or without BOM), UTF-16 LE/BE and single-byte code pages are detected
automatically; the status bar shows the encoding and the line ending (LF, CRLF, mixed). Invalid byte
sequences are shown as `�`. A file whose first 64 KiB contain a NUL byte shows the notice
**"This looks like a binary file"** above the text (it still opens; UTF-16 files are not checked).

**Tabs.** Close a tab with Ctrl+W, its ✕ button or a middle click on its header. **File › Exit** closes
the window and every open file. Each tab keeps its own
scroll position, selection, search, bookmarks and follow state.

## Reading and navigating

- Scroll with the mouse wheel (Shift+wheel scrolls sideways), the scroll bars, Page Up / Page Down and
  the arrow keys. Ctrl+Home / Ctrl+End go to the first / last line.
- The gutter shows 1-based line numbers; **View › Line Numbers** hides or shows it (the choice is kept for the next start).
- **Go › Go to Line…** (Ctrl+G) asks for a 1-based line number; the line is shown centred with the caret
  at its start. A number past the end goes to the last line. If indexing has not reached the line yet,
  the status bar says *"Waiting for indexing… (Esc to cancel)"* and the jump happens as soon as it does.
- Very long lines are displayed up to **65,536 bytes**; the rest is replaced by a dim
  `… [line truncated: <N> bytes]` marker. A selection that reaches the end of a truncated line copies
  and exports the **whole** line (beyond the cap); a selection that ends inside the displayed part takes
  just the selected part.
- Tabs are drawn on a grid of 4 columns (setting `tabWidth`). Control characters are drawn visibly
  (C0 codes as their symbol, e.g. NUL as `␀`); emoji, CJK, right-to-left and combining text are shaped
  with the system fonts.

![The Unicode test corpus in LogLens Studio](perf/screenshots/phase3-unicode-corpus.png)

**Font.** **View › Font…** sets the font family and size for every tab (saved in the settings). The
default is the first installed of Cascadia Mono, JetBrains Mono, DejaVu Sans Mono, Menlo, Consolas,
else the system monospace font.

**Theme.** The window follows the operating system's light or dark theme.

## Search

**Search › Find…** (Ctrl+F) opens the search bar above the text.

- Enter or F3 finds the next match; Shift+Enter or Shift+F3 the previous one. The search starts from the
  current selection and wraps around the file once (the bar then says *"Search wrapped"*); *"Not found"*
  when there is no match.
- Options: **Aa** match case, **W** whole word, **.\*** regular expression (.NET syntax). An invalid
  expression, or one too slow to run, is reported in red in the bar.
- Every match on the visible lines is highlighted; the selected match more strongly.
- A search through a large file runs in the background; the status bar shows how much of the file it has searched
  (*"Searching… 42%"*, counting the wrap-around to the other end of the file). Esc in the text cancels it.
  Esc in the bar closes the bar.
- A match beyond the 65,536-byte display cap of a long line cannot be shown: the bar says *"Match is
  beyond the displayed part of a long line"* and the end of the displayed part is selected.

### Find all and the filtered view

**Search › Find All** (Ctrl+Shift+A or Alt+Enter anywhere in the window, or the bar's **Find all** button) lists every
line that matches the bar's query in a panel below the text, with a preview around the first match. The
panel shows the progress and the count while the search runs; the list fills in as results arrive.
Double-click a result (or select it and press Enter) to show that line, centred, with the match selected. At most
**1,000,000** matching lines are kept (*"Showing the first 1,000,000 matching lines"*).

**View › Filtered View** (or the panel's **Filter** button) shows only the matching lines in the main
view, with their original line numbers in the gutter. Toggling keeps the current line in view where it
can. Go to Line in the filtered view goes to the nearest shown line and says so. The filter is a
snapshot: lines appended later (follow) are not added; a reload or rotation turns it off.

## Folders and Find in Files

The **sidebar** on the left has two tabs, **Folder** and **Find in Files**. It appears when one of them is used;
drag its edge to resize it, ✕ hides it.

### Folder

**File › Open Folder…** (Ctrl+Shift+O) lists a folder: `..` (the parent folder), its subfolders (ending with
`/`), then its files with their size and last change, each sorted by name. Hidden and system files are not
listed.

- **Click a file** to open it in a tab (an open file selects its tab).
- **Double-click a folder** (or select it and press Enter) to list it; `..` goes up.
- **⟳** lists the folder again (new files are not added on their own).

### Find in Files

**Search › Find in Files…** (Ctrl+Shift+H) searches many files at once:

| Field | Meaning |
|---|---|
| Folder | Where to search; **Browse…** picks it. Starts with the folder of the Folder tab. |
| Files | File-name patterns with `*` and `?`, separated by `;`, for example `*.log;*.txt` (default `*`: every file). Case is ignored on Windows and macOS. |
| Include subfolders | Also search the subfolders, at any depth (on by default). |
| Find | The text to find. |
| Match case, Whole word, Regular expression | As in the search bar. |

**Search** (or Enter in a field) starts; **Stop** ends it, keeping the results found so far. Files are searched
one after the other, in path order; the status line shows which one ("Searching 3 of 120: app.log") and, at the
end, a summary ("8 matching lines in 2 files (122 files searched, 0 skipped)").

Results are grouped by file: the file's path and its number of matching lines, then each line with its
number and a preview around the first match. **Click a line** to open the file at that line with the match
selected (if the file is still being indexed, LogLens waits for that line, as Go to Line does). Click a file
row to open the file.

- Files are opened read-only and closed right after: as everywhere in LogLens, they are never locked.
- **Binary files** (a NUL byte in the first 64 KiB) and files that cannot be opened are skipped and listed
  with the reason (`x.bin — skipped: binary file`).
- At most **100,000 matching lines** are listed; then the search stops with the note "Showing the first
  100,000 matching lines".
- Each file is indexed, then searched: a file larger than the free memory is read twice from disk, so a
  search through very large files takes a while (see [perf/50gib.md](perf/50gib.md)).

## Bookmarks

- **Go › Toggle Bookmark** (Ctrl+F2) marks or unmarks the caret's line (a mark in the gutter).
- **Go › Next Bookmark** (F2) / **Previous Bookmark** (Shift+F2) jump between them, wrapping around.
- Bookmarks belong to the tab, and are cleared when the file is replaced or rotated (the notice says
  *"… — bookmarks cleared"*).
- The bookmarks of the plain view are kept for the next start, for the recent files (`bookmarks` in the
  [settings](#settings)). When the file is opened again they come back if it is the same file, or the same file
  grown at the end (a log still being written); a file that was replaced or got shorter loses them. The bookmarks
  of a formatted view are lines of its formatted copy: they last while the tab is open.

## Follow (tail) and file changes

**View › Follow** (Ctrl+Shift+F, or the **Follow** button in the status bar) keeps the view at the end of
the file while it grows, like `tail -f`. When the log is rotated (the file is renamed and a new one
created with the same name), LogLens Studio finishes the old file and moves to the new one (*"File rotated —
now showing the new file"*). While follow is on, new lines bring the view back to the end: turn it off
to read older lines while the file keeps growing.

LogLens Studio watches the open file even without follow:

- **"Modified by another program"** appears in the status bar for about 5 seconds whenever another
  program writes to the file (each change restarts the 5 seconds). New lines are added to the view.
- A file that was truncated or replaced is reloaded (*"File was truncated or replaced — reloaded"*); the
  view keeps its position where it can.
- A deleted or moved file is reported in the status bar (in red).

### Read modes (no locking)

LogLens never locks a file: while it is open in LogLens Studio, other programs can always write to it, rename
it and delete it. There is no lock selector. Two read modes exist:

- **None** (default): LogLens Studio keeps one read handle open while the tab is open.
- **Detached** (advanced): no handle is kept between reads. Use it when a program needs the file
  exclusively (for example a logger that rotates by reopening without sharing). Set it with
  `"defaultLockMode": "detached"` in the settings file; the status bar then shows `Detached`.

What other programs can and cannot do on each operating system is described in
[docs/locking.md](locking.md).

## Copy

Select text with the mouse (drag, Shift+click to extend, double-click a word, triple-click a line) or the
keyboard (Shift with the arrow keys, Home/End, Ctrl+arrows by word, Alt+arrows on macOS); Ctrl+A selects everything. Copy with
Ctrl+C or Ctrl+Insert.

**Right-click** in the text opens a context menu (also the menu key or Shift+F10). A right-click outside the
selection first moves the caret there; inside the selection, the selection is kept.

| Item | What it does |
|---|---|
| Copy | Copies the selection (as Ctrl+C). |
| Select All | Selects the whole file (as Ctrl+A). |
| Find "…" | Puts the selected text in the search bar (literal text, not a regular expression) and finds the next occurrence. |
| Find All "…" | The same, then **Find All**. |
| Export Selection… | **File › Export…** with the selection. |
| Toggle Bookmark | Bookmarks the caret's line (as Ctrl+F2). |

The two find items work on a selection within one line, of at most 256 characters; the label shows its first
30. The **Edit** menu has Copy, Select All and the two find items too. There is no Cut, Paste or Delete:
LogLens Studio does not change files.

- Selection and caret move by whole characters as you see them (an emoji or an accented letter made of
  several code points counts as one).
- Copying a large selection runs in the background with progress in the status bar; Esc cancels it.
- **Limit: 64 MB.** Copying more than 64 MB of text (32 million characters) is refused. LogLens Studio offers
  to export the selection to a file instead (*"Selection too large to copy — export it to a file
  instead?"*); if you decline, the notice *"Selection too large to copy (> 64 MB) — use Export"* stays
  above the text.

## Export

**File › Export…** writes to a new file, chosen in the save dialog (which asks before overwriting):

- the **selection**, if there is one: the selected text as copy takes it (a selection reaching the end of
  a line truncated for display writes that line in full);
- otherwise, when the **Filtered View** is on, its lines (all matching lines of the last find all).
  Find-all results with the filtered view turned off are not exported: select text or turn the filter on.

The command is disabled when there is neither. The export is UTF-8 without BOM, one line per line,
each ended with `\n`. It runs in the background with progress in the status bar; Esc cancels it. It is
written to a temporary file that replaces the target only when complete, so a cancelled or failed
export leaves the target untouched. Exporting onto the open file itself is refused. If the file is
reloaded or rotated during the export, nothing is written and you are told why.

## Formatted view

JSON, JSON Lines and XML files are often written compact, on one huge line. LogLens Studio can show them
**formatted**: indented, one value or element per line, coloured. It is a view only: the file on disk is never
changed. CSV and TSV files are shown as a table (see [CSV grid](#csv-grid)); YAML files get colours and syntax
checking in the same tab (see [YAML view](#yaml-view)).

### Turning the feature on and off

**View › Enable Formatted View** switches the whole feature on or off (setting `formattedView.enabled`, on by
default). When it is off, LogLens Studio behaves as without the feature: it does not look at the format of the files
you open, and the other formatted-view items, labels and panels are hidden. Turning it off also shows the source
again in every tab that was formatted. The choice is saved in the settings.

### Formatted toggle and View As

- **View › Formatted View** (Ctrl+Shift+B) switches the selected tab between the source and its formatted text.
  The tab title gets the suffix ` · formatted` and the status bar shows the format (`JSON`, `JSON Lines`, `XML`;
  `JSON (with comments)` when the file has comments, which are accepted, like trailing commas). The formatted
  text appears at once, from the lines written so far; the status bar shows *"Formatting N%"* until it is complete.
  You can scroll, search and copy meanwhile. Switching keeps the place you were reading.
- The format is detected from the first 64 KiB of the file and its extension. **View › View As ▸** (Text, JSON,
  JSON Lines, XML, …) overrides the detection; the choice is remembered for the file as long as it is among the
  recent files.
- Formatted text is UTF-8 with LF line endings, indented by 2 spaces (setting `formattedView.indent`: 2 or 4).
  Strings and numbers are copied exactly; the order of members and duplicate keys are kept.
- Input that is not valid is formatted up to the first error. Then a line such as
  `⚠ JSON error at line 1, byte 5,321,004: unexpected '}'` is written, followed by the rest of the source
  unchanged. The status bar shows *"Formatted with errors (N)"*; **Go › Next Format Error** (F8) jumps to the
  error. In JSON Lines each bad line is marked and formatting goes on with the next line.
- **File › Save Formatted As…** writes the complete formatted text to a new file you choose, once formatting is
  complete.

### JSON Lines records

In a JSON Lines file a record is one source line, which is several lines once formatted, separated by a blank
line. In the formatted view everything that numbers or selects lines works on whole records:

- The gutter shows the **source line number** on the first line of each record; its other lines have no number
  (the gutter is blank there). The status bar shows **"record N / M"** (N is the source line).
- **Go to Line** (Ctrl+G) takes a source line number and shows that record.
- **Find All** lists one entry per matching record and counts **"N matching lines in M records"**. In the filtered
  view every kept record is shown complete.
- Bookmarks are set on records and survive switching between the views.
- A JSON Lines file that is still being written is followed: new complete lines are formatted and appended.

A single JSON or XML document has no natural record: its formatted view numbers the formatted lines.

### Syntax colouring

The formatted view is coloured by token: keys and attribute names, strings, numbers, `true` / `false` / `null`,
punctuation, element names, comments and error marks, in the light and dark theme. The plain text is not coloured.

### Format Line

For a log line that contains a JSON or XML payload, **View › Format Line** (Ctrl+Shift+J, or **Format Line** in the
context menu of the text) opens a panel below the text with that payload formatted and coloured, without
switching the document. It works in the plain and in the formatted view, and follows the selected line. **Copy**
copies the formatted payload (not over 64 MB); ✕ closes the panel. A line without a payload shows
**"No JSON or XML found on this line"**.

Drag the top edge of the panel up or down to change its height (from 80 pixels up to the height that leaves 80 pixels
to the text). The height is the same in every tab and is kept for the next start (`formatLineHeight` in the
[settings](#settings)). When the window is too small for it, the panel shrinks and gets its height back when the window
grows again.

### YAML view

A YAML file (`.yaml` or `.yml`, or detected from its content; **View › View As ▸ YAML** forces it) is not
reformatted: the YAML view is the **same tab and the same text**, with colours and a syntax check. No copy is made.

- **View › Formatted View** (Ctrl+Shift+B, or a click on the `YAML` label in the status bar) turns it on and off.
  The tab title gets the suffix ` · formatted`. Keys, strings, numbers, `true` / `false` / `null`, anchors, aliases,
  tags, comments, document markers (`---`, `...`) and block scalars (`|`, `>`) are coloured. The content of a block
  scalar is coloured as a string, whatever it looks like. Only the lines on screen are coloured, so any size of file
  opens at once; a line that depends on context more than 1,000 lines above it is shown uncoloured rather than
  wrongly coloured.
- The whole file is **checked in the background** (the text stays usable). The status bar shows *"Checking YAML N%"*,
  then *"YAML errors (N)"* when there are errors, and nothing when the file is valid. A multi-document file is
  checked document by document: an error in one document does not hide the errors of the next ones.
- Each line with an error has a **red mark in the gutter** and a red bar at the left edge of the text; hover the gutter
  mark to read the message. **Go › Next Format Error** (F8) selects the next error after the caret (wrapping around) and
  the status bar shows *"YAML error at line L, column C: message"*; with no error it shows *"No format errors"*. At
  most 1,000 errors are kept (the count of the status bar goes on).
- A document nested deeper than 1,000 levels (`[[[…`, or mappings inside mappings) is reported as an error at the
  1,001st level; the check goes on at the next document (`---`).
- The check stops early, and the status bar then shows *"YAML check incomplete: reason"*, when a single line is longer
  than 16 Mi characters (about 16.8 million).
- A file that grows (follow, appends) is checked again: a running check is not interrupted by appends (it reads the
  appended lines too) and starts again once it has ended, at most once a second; the marks of the previous check stay
  until the new one is complete. While the tab follows the file, or once it has grown, the last line is checked only
  when it is complete, so a line still being written is not marked as an error. After a reload or rotation the check
  restarts at once and the old marks are removed, so a mark never points at a line of content that is gone.
- The check only reads events from the YAML parser. It never builds objects, resolves tags or expands aliases, so a
  hostile file cannot run code. Memory stays bounded (a part of the file at a time, the line limit, at most 1,000
  errors kept) and so does the time per document (the nesting limit); turning the view off or closing the tab stops
  the check at once. The file is never written, locked or copied.
- With **View › Enable Formatted View** off, none of this is available.

### Expand and collapse (folding)

In the formatted view of JSON, JSON Lines and XML, and in the YAML view, a line that opens a block (an object, an
array, an element, a YAML key with children) has a marker in the gutter: `▾` when the block is expanded and `▸` when it
is collapsed. A collapsed block takes one line. There is no folding in the CSV grid or in the plain view, and none
while **View › Enable Formatted View** is off.

- **Click the marker** to collapse or expand that block.
- **Collapse** (Ctrl+Shift+[ or Ctrl+Shift+-, also the numpad minus) collapses the block that contains the caret line;
  **Expand** (Ctrl+Shift+] or Ctrl+Shift++, also the numpad plus) expands it. The second key of each pair is for
  keyboard layouts where `[` and `]` need other keys (for example Italian).
- **View › Fold** has Collapse, Expand, **Collapse to Level 1…9** (Ctrl+K, then 1…9) and **Expand All** (Ctrl+K, then 0).
  Level 1 shows only the top level (in JSON Lines, one line per record); level 2 shows the second level as well, and
  so on. Expand All opens everything.
- A collapsed line ends with a **summary**: `"items": [ … 1,204 items ],` for an array, `{ … 3 keys }` for an object,
  `<order id="42"> … </order>` for XML, `key: … (12 lines)` for YAML. While the end of a very large block is still
  being found the summary shows its progress (`… 42%`). The summary is not part of the text: it is not selected,
  copied or searched.
- **Search, Go to Line, Go › Next Format Error (F8) and the next bookmark** open the collapsed blocks that contain
  their target, so the line you asked for is always shown.
- **Filter and folding do not mix.** While the filtered view is on, its lines are shown and nothing is folded; when you
  turn the filter off, the folding comes back as it was.
- **Copy** of a collapsed line copies the whole block, not only the line you see (the 64 MB copy limit applies, and
  Export is offered when the block is bigger); a selection inside the line's own text copies just that text.
  **Export** of the view writes all the lines, collapsed or not.
- Lines hidden by a collapsed block leave a **gap in the line numbers**.
- The folding is reset when the formatted copy is rebuilt (JSON Lines restart, **View › Reformat**) or when a YAML
  file is reloaded or rotated.

### Temporary copies, space and limits

- The formatted text is written to a **temporary copy** in the cache directory: `%LOCALAPPDATA%\LogLens\formatted`
  on Windows, `$XDG_CACHE_HOME/loglens/formatted` (or `~/.cache/loglens/formatted`) on Linux,
  `~/Library/Caches/LogLens/formatted` on macOS. The environment variable `LOGLENS_CACHE_DIR` replaces it: its
  value is the folder of the copies itself (no `formatted` subfolder is added). The copy and its two small side files (`.depth`, `.offsets`) are
  deleted when the tab closes, the feature is switched off or the app exits; copies of a crashed session are
  removed at the next start, after 24 hours.
- **Space check.** The copy is estimated at 3 times the size of the source. LogLens Studio refuses to format when
  the free space minus that estimate would be under 1 GiB, or when the estimate is over `formattedView.maxTempGiB`
  (0, the default, means no limit besides the free space), and tells you the numbers. If the disk fills while
  writing, the status bar says *"Formatted view incomplete: disk full"* and the part written stays readable.
- **Staleness.** A JSON or XML file is formatted once. If it changes afterwards, the status bar says
  *"Source changed — reformat (F5)"*; **View › Reformat** (F5) formats it again. JSON Lines follows the file and is
  never stale.
- A finished copy of an unchanged JSON or XML file is kept only while you toggle within the open tab: switching
  the formatted view off and on again reuses it instead of formatting again.
- Format Line reads at most 16 Mi characters of a line.

## CSV grid

CSV and TSV files can be shown as a table instead of text. The grid reads the file directly (the file is never
changed, no copy is made), so a file of several GiB opens at once and the records are indexed in the background.

### Switching

- **View › Formatted View** (Ctrl+Shift+B) or a click on the format label in the status bar (`CSV ,`, `TSV`, ...)
  switches the selected CSV/TSV tab between the text and the grid. It stays the same tab; the title gets the suffix
  ` · grid`. The place you were reading is kept in both directions, also when records contain line breaks.
- While the file is indexed, the status bar shows *"Indexing records N%"*; the grid is usable from the first
  records. Then it shows `record n / m`.
- With **View › Enable Formatted View** unchecked there is no grid and nothing of it is shown.

### Reading the table

- The first column is the row number. Rows are **data rows, 1-based**: the header row, when there is one, is not
  counted. Without a header, the columns are named A, B, ... Z, AA, AB, ...
- Numbers are right-aligned, text left-aligned (a decimal comma counts as a number when the delimiter is `;`).
  Line breaks inside a cell are shown as `↵`, text wider than its column is cut with `…`. Column widths follow the
  header and the first 1,000 records (4 to 60 characters). Cells are cut at 4,096 characters in the grid; the
  details bar and the tooltip show the whole cell up to 64 KiB.
- A row with a different number of fields than the header is marked with a warning sign (tooltip *"{n} fields,
  header has {m}"*); extra fields get unnamed columns. A quoted field that does not close within 1 MiB, or a record
  longer than 16 MiB, ends at the next line break and is marked *"Malformed record"*; later records are not affected.
- The grid shows at most 16,384 columns (Excel's limit); with more fields the status bar says *"Showing the first
  16,384 of {n} columns"*. A search over **All columns** still looks at every field: a match beyond the last column
  selects the last column.
- Keys: arrows, Tab / Shift+Tab, Page Up / Page Down, Home / End (row start / end), Ctrl+Home / Ctrl+End, Shift
  extends the selection, Ctrl+A selects all. **Ctrl+C** copies the selection as TSV, quoted as Excel expects when a
  cell holds a tab, quote or line break, so it pastes straight into a spreadsheet. A selection over 64 MB is not
  copied: LogLens asks *"Selection too large to copy — export the selected rows to a file instead?"*.
  **Ctrl+Shift+C** copies the selection with a first row of the selected columns' names (their letters when the file
  has no header row).
- **Right-click** opens the context menu: **Copy**, **Copy with Header**, **Select All** and **Export Selection…**
  (the selected rows, as File › Export). A right-click on a cell outside the selection selects that cell first, as in
  a spreadsheet.

### Dialect bar

The bar above the grid sets how the file is read; the choices apply at once and last while the tab is open.

- **Delimiter**: `,`, `;`, Tab, `|` or Custom (one character). **Quote**: `"`, `'` or None.
- **Header row**: whether the first record names the columns. Detected when the file is opened.
- **Encoding**: Auto, UTF-8, UTF-16 LE, UTF-16 BE, Windows-1252, ISO-8859-1. Changing it reopens the file (the tab
  is replaced in place and keeps the place and the dialect).

### Search, filter and go to

- The search bar works in the grid: **F3 / Shift+F3** go from cell to cell (wrapping at the end), and the
  column chooser next to the text limits the search to one column (**All columns** by default).
- **Filter** shows only the matching records. **Find all** lists *"Record {n}"* items with a preview (double-click
  or Enter selects the matching cell) and the summary *"{n} matching records"* (*"1 matching record"*).
- **Go › Go to Line…** (Ctrl+G) asks for a data row number. When the filter hides that row, the grid goes to the
  nearest shown one and says so. **Go › Go to Column…** (Ctrl+Shift+G) takes a header name, a column letter or the
  start of a name; if there is none, the status bar says *"No column named {text}"*.

### Sort

- **A click on a column header** sorts the rows by that column: ascending (the header shows **▲**), a second click
  descending (**▼**), a third click goes back to the file order. The context menu of the grid has the same choices for
  the caret's column: **Sort Ascending**, **Sort Descending** and **Clear Sort**.
- A column whose non-empty cells are all numbers (as for the right alignment) is sorted by value; any other column as
  text, ignoring upper and lower case. Empty cells come last in both directions, and rows with equal cells keep their
  order. The first 64 characters of a cell are compared.
- Sorting is available once the records are indexed (until then the dialect bar says *"Sorting is available once
  the records are indexed"*). The sort runs in the background; the status bar shows *"Sorting {p}%"*, and Esc in the grid cancels it. The selected
  record stays selected, and the row numbers on the left are still the data row numbers of the file.
- With the filter shown, its rows are sorted. Changing or turning off the filter, or changing the dialect, goes back
  to the file order: sort again then.
- At most 2,000,000 rows are sorted (the dialect bar says *"Sorting is limited to 2,000,000 rows: filter the rows
  first"*): on a larger file, filter first.
- The sort is a snapshot: rows added later (a file still being indexed or followed, a find all still running) are not
  in it until you sort again. Find next / previous (F3), copy and export follow the sorted order.

### Export

**File › Export…** writes the records of the selection (a single selected cell exports its row), or all records of
the filter when one is shown. The header comes first when the header row is on. The file is UTF-8 without a byte
order mark, the suggested name is `<name>-export.csv`, and the status bar says *"Exported 1 row to {file}"* or
*"Exported {n} rows to {file}"*.

## Settings

Settings are stored in `settings.json` in the per-user configuration folder:

| OS | Folder |
|---|---|
| Windows | `%APPDATA%\LogLens` |
| Linux | `$XDG_CONFIG_HOME/loglens`, or `~/.config/loglens` |
| macOS | `~/Library/Application Support/LogLens` |

On first start, if this folder does not exist yet but the folder of the product's former name does
(`MLogPad`, or `mlogpad` on Linux, in the same place), its settings are copied over. The old folder is
left in place.

```json
{
  "fontFamily": null,
  "fontSize": 13,
  "tabWidth": 4,
  "defaultLockMode": "none",
  "recentFiles": [
    "/var/log/app/app.log"
  ]
}
```

| Key | Meaning | Default | Valid values |
|---|---|---|---|
| `fontFamily` | Font of the text; `null` = the default list above | `null` | any installed family |
| `fontSize` | Font size in points | `13` | 6–72 |
| `tabWidth` | Tab stop every N columns | `4` | 1–16 |
| `defaultLockMode` | Read mode for opened files (see [Read modes](#read-modes-no-locking)) | `"none"` | `"none"`, `"detached"` |
| `formattedView.enabled` | The [formatted view](#formatted-view) is available | `true` | `true`, `false` |
| `formattedView.indent` | Indentation of the formatted text | `2` | `2`, `4` |
| `formattedView.maxTempGiB` | Largest temporary copy allowed, in GiB; `0` = only the free space limits it | `0` | 0 or more |
| `formatOverrides` | Formats chosen with **View › View As**: full file path → format name (`Text`, `Json`, `JsonLines`, `Xml`, …); kept only for the recent files | `{}` | path → format name |
| `bookmarks` | Bookmarks of the plain view: full file path → the file's length, a hash of its first 4 KiB and the bookmarked lines (0-based); kept only for the recent files | `{}` | path → bookmarks (at most 10,000 per file) |
| `showLineNumbers` | **View › Line Numbers**: the gutter with line numbers is shown | `true` | `true`, `false` |
| `formatLineHeight` | Height of the [Format Line](#format-line) panel in pixels, set by dragging its top edge | `220` | 80–4000 |
| `recentFiles` | File › Open Recent, most recent first | `[]` | up to 20 paths |

The file is written by LogLens Studio when you change the font, the line numbers or the bookmarks, resize the
Format Line panel or open a file (recent files). A missing file means defaults. An unreadable or invalid file never
prevents LogLens Studio from starting or opening files: the invalid values are replaced by their defaults and the status bar says which (*"Invalid settings reset
to defaults: …"*). Unknown keys are ignored.

## Help menu

- **User Guide** (F1) opens this guide, for the version you are running, in the browser.
- **Keyboard Shortcuts** lists the shortcuts below, with Cmd on macOS. It works offline. The window is not modal:
  keep it open beside the text while you work; it closes with the program.
- **Report a Bug…** opens a new bug report on GitHub, with your version already filled in. Say what you did,
  what you expected and what happened; if you can, attach a small file that shows the problem.
- **Request a Feature…** opens a new feature request on GitHub.
- **View Issues** opens the list of reported bugs and requests on GitHub, to read, search and follow them
  (https://github.com/mpavone/LogLens-Studio/issues).
- **LogLens on GitHub** opens the project's page: releases, source code and documentation.
- **About LogLens Studio** shows the version and the license. Its **License** and **Third-Party Notices**
  buttons show the files that come with the program (next to it, or in `share/doc/loglens` after `install.sh`);
  a build from the source code has neither, so they open the same files on GitHub.

When the browser cannot be started, the status bar shows the address so that you can open it yourself.

## Keyboard shortcuts

On macOS, Cmd replaces Ctrl in the shortcuts below, with two exceptions: Ctrl+Insert stays Ctrl+Insert,
and moving the caret by word uses Alt+Left/Right (the macOS convention) instead of Ctrl.

| Action | Shortcut |
|---|---|
| Open files | Ctrl+O |
| Open a folder | Ctrl+Shift+O |
| Find in files | Ctrl+Shift+H |
| Close tab | Ctrl+W (or middle click on the tab) |
| Quit | File › Exit, or close the window (no shortcut of its own) |
| Follow on/off | Ctrl+Shift+F |
| Go to line | Ctrl+G |
| Toggle bookmark | Ctrl+F2 |
| Next / previous bookmark | F2 / Shift+F2 |
| Formatted view / CSV grid / YAML view on / off | Ctrl+Shift+B |
| Go to column (CSV grid) | Ctrl+Shift+G |
| Format Line | Ctrl+Shift+J |
| Reformat | F5 |
| Collapse / expand (formatted and YAML views) | Ctrl+Shift+[ / Ctrl+Shift+] (or Ctrl+Shift+- / Ctrl+Shift++) |
| Collapse to level 1…9 / expand all | Ctrl+K, then 1…9 / Ctrl+K, then 0 |
| Next format error (formatted view, YAML view) | F8 |
| Find (open the search bar) | Ctrl+F |
| Find next / previous | F3 / Shift+F3 (Enter / Shift+Enter in the bar) |
| Find all | Ctrl+Shift+A, Alt+Enter |
| Close the search bar | Esc (in the bar) |
| Cancel search, copy, export, go-to wait | Esc (in the text) |
| Open a find-all result | Enter or double-click (in the panel) |
| Select all | Ctrl+A |
| Copy | Ctrl+C, Ctrl+Insert |
| Copy with the column names (CSV grid) | Ctrl+Shift+C |
| Move caret | arrows; Ctrl+Left/Right by word (Alt on macOS); Home/End line start/end |
| First / last line | Ctrl+Home / Ctrl+End |
| Extend selection | Shift + any caret movement |
| Scroll a page | Page Up / Page Down |
| Scroll sideways | Shift+mouse wheel |
| User guide | F1 |

The same list is in the program: **Help › Keyboard Shortcuts**.

## Icon

The master icon is `assets/icon/loglens.svg`. The PNGs (`loglens-16.png` … `loglens-1024.png`), the
Windows `loglens.ico` and the macOS `loglens.icns` next to it are generated from the same geometry by a
small SkiaSharp tool; after changing the design, update `tools/IconGen/Program.cs` to match and run:

```
dotnet run --project tools/IconGen
```

The `.ico` is the Windows executable icon (`ApplicationIcon`), `loglens-256.png` is the window icon,
and `assets/linux/loglens-studio.desktop` is a Linux desktop entry.

On Linux, GNOME (Wayland in particular) takes the dock / Alt+Tab icon from the desktop entry whose
`StartupWMClass` matches the window class (`loglens-studio`), not from the window icon: without an installed
entry it shows a generic gear.

The installer in the Linux release archive (`install.sh`, from `assets/linux/install.sh`) installs the
entry and the icons together with the programs; see the [README](../README.md#from-a-release-archive).
For a build of your own, install the entry and the icons for the current user (no root) with:

```
assets/linux/install-user.sh /path/to/loglens-studio
```

Undo: `rm ~/.local/share/applications/loglens-studio.desktop ~/.local/share/icons/hicolor/*/apps/loglens.png`.

The desktop entry also offers LogLens Studio in "Open with" for text, log, CSV, TSV, JSON, JSON Lines and
XML files.

## Known limitations

Not yet available: a macOS `.app` bundle and installers for Windows and macOS (on those, run the programs from the
unpacked release archive).

Not part of the first release: log format profiles (go to a time, next/previous error, filter by level,
highlighting rules) and editing.

Current limitations:

- C1 control characters (U+0080–U+009F) are not drawn visibly (C0 characters are).
- The filtered view is a snapshot: in follow mode, newly appended matching lines are not added to it. The sorted grid
  is a snapshot as well, of at most 2,000,000 rows.
- Symbolic links are not resolved: a link and its target open in two tabs, and exporting onto the
  open file through a link is not detected as "the open document itself".

## Manual checks

These parts depend on the desktop and cannot be covered by the automated (headless) tests; check them
by hand on each platform before a release:

- The native **open** dialog (Ctrl+O, multiple selection), **folder** dialog (File › Open Folder…, Find in
  Files › Browse…) and **save** dialog (File › Export…).
- The **overwrite prompt** of the save dialog on Linux (it comes from the desktop's file chooser portal).
- **Drag and drop** from the file manager (files open, folders are ignored).
- **macOS:** Cmd shortcuts (Cmd+O, Cmd+F, Cmd+C, Cmd+Home/End…) and the menu gesture labels.
- Real-window rendering of the Unicode corpus (fonts, emoji, right-to-left) and the light/dark theme.
