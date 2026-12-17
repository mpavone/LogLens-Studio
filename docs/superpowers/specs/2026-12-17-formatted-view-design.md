# Formatted view (beautify) — design

Date: 2026-12-17. New phase 5 of `2026-12-09-loglens-design.md`, before the first release (product owner:
"uno step prima della prima release del programma"). Branch: `phase5-beautify`, from `phase4-tui`.
Supersedes the non-goal "Syntax highlighting / validation for config formats" (design §3) for JSON, YAML,
XML and CSV.

## Intent

Make structured content readable. Files and log lines in JSON, YAML, CSV or XML are often written compact
(one huge line, no indentation) or are hard to scan as raw text. LogLens recognises these formats and, on
request, shows them **formatted**: indented, one element per line, coloured; CSV as a grid of cells like a
spreadsheet. Product owner: "la funzionalità di Beautify per i formati riconosciuti dall'applicazione come
JSON, YAML, CSV o XML … nel caso di CSV … rappresentare il file in celle come avviene in Excel"; "deve
essere una feature attivabile o meno".

The product owner did not say which situation matters most (whole exported/config files, or payloads
inside log lines). This design covers both **[call]**: a formatted view of the whole document, and a
"format this line" panel for a JSON or XML payload inside a log line.

## Goals

1. **Can be switched on and off.** A setting turns the whole feature on or off (default on); when off,
   LogLens behaves exactly as today: no detection, no commands, no indicators. When on, every document
   still opens as plain text; the formatted view is a toggle per document.
2. **Recognise the format** of a document: JSON, JSON Lines, YAML, XML, CSV/TSV. Automatic from content
   and extension, always overridable by the user.
3. **Formatted view for JSON, JSON Lines, XML**: re-indented, one value / element per line, syntax
   colouring; read-only; works on files of any size (tens of GB), first screen fast, built progressively.
4. **YAML**: syntax colouring and validation (errors shown), without rewriting its layout **[call]**.
5. **CSV grid** in LogLens Studio: cells in rows and columns with a header row, like a spreadsheet, on files
   of any size; quoted fields with embedded delimiters, quotes and line breaks handled.
6. **Format line**: for a log line that contains a JSON or XML payload, show that payload formatted in a
   panel, without switching the whole document.
7. All existing features keep working in the formatted view: search (literal/regex/case/word), find all,
   filtered view, go to line, bookmarks, copy, export. In the CSV grid: search, filter and go to row.
   For **JSON Lines** they work on **whole records** (product owner: "record interi"): the filter and find
   all show complete matching records, formatted; line numbers and go to line use the source's line
   numbers (see "JSON Lines records").
8. Shared Core, three front-ends: LogLens Studio (all of the above), terminal viewer (formatted view,
   format line, CSV as aligned columns), CLI command `loglens format` (formatted output to stdout).
9. Invalid input never blocks: what can be formatted is formatted, the error position is shown, the rest
   stays readable.
10. **Expand and collapse** (product owner: "mi piacerebbe anche la possibilità di espandere e
    comprimere"; scope left to the builder's judgement, decided in): objects, arrays, elements and YAML
    blocks can be collapsed to one line and expanded again in the formatted view, also on huge files.

## Non-goals

- Changing the source file. The feature is read-only; "Save formatted as…" writes a **new** file chosen by
  the user, never the source.
- Editing in the formatted view or in the grid; spreadsheet features: formulas, sorting the whole file,
  charts, cell formatting, merged cells. (Sorting a multi-GB CSV is out of v1.)
- A separate tree panel (outline of the document); expand/collapse happens in the text view itself
  (see "Expand and collapse").
- Re-flowing YAML (changing its layout), converting between formats, schema validation (JSON Schema, XSD,
  DTD), query languages (JSONPath, XPath, jq).
- Other formats (INI, TOML, Protobuf, Avro, Excel `.xlsx`).
- Highlighting rules and log format profiles (removed from the first release by the product owner).

## Anti-goals

- Freezing or running out of memory on a huge or single-line file (a 10 GB JSON on one line must format
  progressively, like indexing today).
- Touching or locking the source file; the formatted view never changes what is on disk.
- Filling the user's disk with temporary copies, or leaving them behind.
- Security holes from parsing untrusted files: XML external entities (XXE), entity expansion ("billion
  laughs"), YAML features that construct objects or run code.
- Any change in behaviour when the feature is switched off.
- A wrong or misleading formatted view presented as correct (silently dropping content, reordering keys,
  changing numbers or strings).

## Approaches

- **A. Formatted copy on disk, opened as a normal document (chosen).** A streaming formatter writes the
  formatted text to a temporary file in the cache directory; LogLens opens that file as a regular
  `LogDocument`. The copy grows while it is written, and the existing engine already handles a growing file
  (indexing, follow), so the first screen appears at once. Search, find all, filtered view, go to line,
  bookmarks, the GUI text control and the terminal viewer all work unchanged, because they work on
  documents. Cost: disk space (about 1.5–3× the source for compact JSON/XML), removed on close.
- B. Virtual formatted document formatting on demand from checkpoints. No disk use, but `ITextDocument`,
  the search engine (byte chunks), the line index and the filter all assume a real file; each would need a
  second implementation over generated text. Much more work and risk to save disk space. Rejected.
- C. In-memory formatting with a collapsible tree. Pleasant on small files, but breaks "files of any size"
  (memory grows with the document). Rejected for v1; a tree could later be offered for small files.
- **CSV:** the grid reads the **source file directly** through a record index (no copy): a CSV record is a
  line, or several lines when a quoted field contains line breaks. No copy is needed because no text is
  rewritten.

## Design

### Settings and switching

- `settings.json` (shared by GUI and CLI, design §10) gains **[call]**:
  ```json
  "formattedView": { "enabled": true, "indent": 2, "maxTempGiB": 0 }
  ```
  `enabled` false = feature off everywhere. `indent` 2 or 4 (default 2). `maxTempGiB` 0 = no limit other
  than free disk space (see "Temporary copies").
- LogLens Studio: **View** menu → *Formatted view* (checkable, `Ctrl+Shift+B`) **[call]**, *View as ▸ Text /
  JSON / JSON Lines / YAML / XML / CSV / TSV*, *Format line* (`Ctrl+Shift+J`) **[call]**; settings dialog
  gains "Enable formatted view (beautify)". When the feature is off these items are hidden.
- Status bar: the detected format as a small label (e.g. `JSON`, `CSV ;`) next to the encoding; clicking it
  toggles the formatted view. When the formatted view is active the tab title shows the file name with a
  suffix, e.g. `orders.json · formatted` **[call]**.
- Terminal viewer: `P` toggles the formatted view (CSV: column view), `J` shows the current line's
  payload formatted ("format line") **[call]**; `-P/--pretty` opens directly formatted. Help screen and
  `docs/cli.md` list them.
- Toggling keeps the reader's place: the view switches to the formatted (or source) line that corresponds
  to the top line (see "Position mapping"). Search text, filter text and bookmarks are kept per view
  **[call]** (bookmarks are per view, since line numbers differ).

### Format detection (Core)

- On open (feature on), read the first 64 KiB (and the extension) and classify **[call]**:
  - JSON: first non-space character `{` or `[` and the sample parses as JSON (allowing a truncated end);
    a 64 KiB sample of a big single-line file counts.
  - JSON Lines: at least 2 of the first non-empty lines (up to 100) are each a complete JSON object or
    array, and ≥ 90 % of the sampled non-empty lines are.
  - XML: optional BOM/whitespace then `<?xml` or `<` followed by a name, and the sample is well-formed as
    far as it goes.
  - YAML: extension `.yml`/`.yaml`, or `---` start / key-colon structure parsing as YAML with at least one
    mapping or sequence (plain words are not YAML).
  - CSV/TSV: extension `.csv`/`.tsv`, or a delimiter among `,` `;` tab `|` that gives the same field count
    (≥ 2) on ≥ 90 % of the first 100 records (quote-aware). Header row: detected when the first record's
    fields are all non-numeric and differ from the second record's types **[call]**.
  - Otherwise: text (no indicator).
- Extensions win over a weak content guess; content wins when the extension is generic (`.log`, `.txt`).
- Detection runs once per open (and after a reload) and never blocks the first screen of the plain view.
- The user can always override via *View as*; the choice is remembered per file path in the recent-files
  entry **[call]**.

### Formatter pipeline (Core, `LogLens.Core.Formatting`)

- `IFormatter` per format, streaming: reads the source document's bytes (through `ITextDocument` /
  `ReadBytes`, so it works while the source is still indexing, honours the read mode and never locks),
  writes UTF-8 formatted text to the temporary copy, flushing in blocks so the copy document can show the
  first lines within ≤ 200 ms of the toggle **[call]** on any size.
- Output is UTF-8 with LF line endings regardless of the source **[call]**; strings and numbers are copied
  **byte-exact** (no re-encoding of numbers, no unescaping or re-escaping of strings beyond what layout
  needs), object member order preserved, duplicates kept.
- Input encodings: those the engine supports (UTF-8, UTF-16 LE/BE, single-byte code pages); the formatter
  decodes as needed.
- **JSON**: `Utf8JsonReader` over a sliding buffer (never the whole document in memory); indentation by
  `indent`; empty `{}`/`[]` on one line; a string longer than 64 KiB stays on one line (the text control
  already cuts display at 64 KiB with a marker). **Comments (`//`, `/* */`) and trailing commas are
  accepted** **[call]** (`JsonCommentHandling.Allow`-style handling, `AllowTrailingCommas`), because common
  configuration files such as `appsettings.json` use them: comments are kept in the output on their own
  lines (a trailing `// …` stays at the end of its value's line), trailing commas are dropped, and the
  status shows the format as "JSON (with comments)", not as an error. Detection accepts them too.
- **JSON Lines**: each source line formatted as a JSON value, records separated by one blank line
  **[call]**; a line that does not parse is copied unchanged with an error mark (see Errors).
- **XML**: an **own streaming XML tokenizer** **[call]**, not `XmlReader`: `XmlReader` expands entities and
  character references, normalises attribute values and drops the quote character, so it cannot copy text
  byte-exact, and it reports line/column rather than the byte offsets that position mapping and "rest
  copied from the error" need. The tokenizer recognises markup (declaration, elements, attributes,
  comments, CDATA, processing instructions, DOCTYPE) and copies every text and attribute value
  byte-exact, entities unexpanded. It checks well-formedness as far as layout needs (tag nesting, quoting);
  it never processes a DTD, never resolves or expands any entity (the DOCTYPE is copied as text), so XXE
  and entity-expansion attacks cannot apply (anti-goal). It works on the decoded text for UTF-16 sources
  and keeps the source byte offset of each token. One element per line,
  attributes kept on the element's line in source order, comments, CDATA and processing instructions
  preserved; **mixed content and `xml:space="preserve"` are not re-indented** (text kept exactly);
  whitespace-only text between elements is dropped and replaced by indentation.
- **YAML**: no rewrite. The "formatted view" of YAML is the source itself with syntax colouring and
  validation marks **[call]**; no copy is made. Parsing uses a safe, event-level parser (YamlDotNet's
  `Parser`, no object construction, no tags resolved to types) on the visible region plus a background
  validation pass that records the first errors.
- **Errors** (all formats): formatting proceeds up to the first error; then an error line is written,
  e.g. `⚠ JSON error at line 1, byte 5,321,004: unexpected '}'` **[call]**, followed by the rest of the
  source copied unchanged, so nothing is lost. The status bar / status line shows "Formatted with errors
  (1)"; the error line is a search target and "go to next error" (`F8` / TUI `e`) **[call]** jumps to it.
  JSON Lines: each bad line marked, formatting continues with the next line.
- Cancellation: switching the view off, closing the tab or reloading cancels the formatter.

### Temporary copies

- Location: the per-user cache directory **[call]** (`%LOCALAPPDATA%\LogLens\formatted`,
  `$XDG_CACHE_HOME/loglens/formatted` or `~/.cache/loglens/formatted`, `~/Library/Caches/LogLens/formatted`),
  one file per formatted document, owned by the running process.
- Removed when the formatted view is switched off, the tab closes or the app exits; copies older than
  24 h left by a crash are removed on the next start.
- Space check before starting: estimated size = 3 × source size **[call]**; if free space minus estimate
  < 1 GiB, or above `maxTempGiB`, the formatted view is refused with a message giving the numbers. While
  writing, if the disk fills, formatting stops with "Formatted view incomplete: disk full", the copy so far
  stays readable.
- Reuse: toggling off and on again within the same session reuses the finished copy if the source did not
  change (same length and modification time, same settings) **[call]**.

### JSON Lines records (product owner decision)

In a JSON Lines log a record is one source line; formatted, it spans several lines. Searching or filtering
fragments such as `"level": "error",` without their record would be useless, so in the formatted view of
JSON Lines everything that numbers or selects lines works per record:

- **Record map**: while formatting, the formatter records for each source line its formatted line range
  (first formatted line, line count). Memory: a few bytes per record, like the line index.
- **Gutter and status**: line numbers show the **source line number** on the first line of each record;
  continuation lines show no number (a thin marker) **[call]**. The status shows `record N / M` (N = source
  line).
- **Go to line N** goes to the first formatted line of source line N.
- **Filter**: a record is kept when **any** of its formatted lines matches (also matches spanning its
  lines are not needed: search stays per line **[call]**); the filtered view shows **all** formatted lines
  of kept records, with the record separator. Implemented as a filtered row source that expands matched
  lines to their record's range; live in follow like today's filter.
- **Find all**: one entry per matching record, labelled with its source line number; the preview is the
  first matching formatted line; Enter goes to that line.
- **Search** `n`/`N` moves between matching lines as today (inside and across records).
- Bookmarks are set on records (stored by source line), so they survive toggling views **[call]**.
- Same behaviour in LogLens Studio and the terminal viewer; `loglens format --as jsonl` prints records
  separated by a blank line.

For one large JSON or XML document (not JSON Lines) the formatted view works per formatted line, with
formatted line numbers **[call]**: there is no natural record, and the line numbers of a one-line source
would be meaningless.

### Following a growing file

- JSON Lines: follow works in the formatted view — new complete source lines are formatted and appended to
  the copy, which the formatted document follows as today.
- CSV grid: follow appends new complete records.
- JSON, XML: a single document being written is incomplete until it ends; follow is not offered in the
  formatted view **[call]**; on source change the status shows "Source changed — reformat" and `F5` /
  TUI `r` rebuilds.
- Source rotation / truncation: the formatted view is rebuilt from the new content (JSON Lines, CSV) or
  marked stale (JSON, XML).

### Position mapping

- While writing the copy, the formatter records checkpoints **[call]**: every 1,024 formatted lines, the
  pair (formatted line, source byte offset of the token that starts it). Memory: tens of bytes per
  checkpoint, so about 20 bytes per thousand formatted lines.
- Switching views maps the current top line through the nearest checkpoint (then scans forward up to the
  exact token) so the same content stays at the top; "Show in source" / "Show formatted" on a selected
  line does the same.
- CSV: grid row ↔ source line via the record index (exact).

### Syntax colouring

- Colours per token class: keys/attribute names, strings, numbers, true/false/null, punctuation, element
  names, comments, error marks **[call]**; light and dark theme in Studio; terminal viewer maps to 16 or 256
  colours and degrades to none on monochrome.
- Applied to visible lines only, by a per-format line lexer. Because the formatter writes one token group
  per line, a line can be coloured on its own; constructs spanning lines (XML comments, CDATA, YAML block
  scalars) take their state from the nearest previous line that starts outside such a construct, searching
  back at most 1,000 lines **[call]**; beyond that, the line is shown uncoloured rather than wrongly
  coloured.
- Plain (unformatted) view stays uncoloured.

### CSV grid (LogLens Studio)

- **Record index** (Core): built in the background like the line index, quote-aware (RFC 4180: `"`
  quotes, `""` escaped quote, delimiter and line breaks allowed inside quotes). Memory about the same as
  the line index (offsets of record starts). A quoted field that does not close within 1 MiB, or a record
  longer than 16 MiB, is treated as malformed: the record ends at the next line break and is marked
  **[call]**.
- **Layout**: a frozen header row (the detected or user-chosen header; "No header" shows `A, B, C…` like a
  spreadsheet), a frozen row-number column (record number, 1-based), cells drawn only for visible rows and
  columns, so files with millions of rows and thousands of columns scroll smoothly. Column widths: from the
  header and the first 1,000 records, clamped to 4–60 characters **[call]**; the user can drag a border to
  resize, double-click to fit the visible rows. Numbers right-aligned, text left-aligned (number = invariant
  culture or the file's decimal comma when the delimiter is `;`) **[call]**.
- Cell content: one line; embedded line breaks shown as `↵`, cut with `…` when wider than the column;
  a tooltip and a details bar under the grid show the full selected cell (up to 64 KiB).
- Rows with fewer or more fields than the header are marked in the row-number column, extra fields
  shown in extra unnamed columns.
- **Interaction**: keyboard and mouse navigation like a spreadsheet (arrows, PgUp/PgDn, Home/End,
  Ctrl+Home/End, Tab), cell and range selection, Ctrl+C copies as TSV (Excel-compatible), go to row
  (`Ctrl+G`), go to column by header name **[call]**. **Search, find all and the filter match decoded cell
  values** **[call]** (quotes removed, `""` unescaped, one cell at a time, so `^`/`$` anchor to a cell and a
  match never crosses cells): this is what lets the grid highlight matching cells, move cell by cell and
  limit the filter to one column. A grid matcher decodes records from the record index in parallel chunks
  like the existing search engine (the engine's literal pre-check on raw bytes may be used to skip records
  that cannot match). Search highlights matching cells and moves cell by cell; find all lists records;
  filtered view shows only matching records (optionally limited to one column, chosen from the header
  **[call]**). Copying a whole column of a huge file is limited to the
  existing export path ("Export filtered / selection").
- Delimiter, quote character, header on/off and encoding can be changed in a small bar above the grid;
  the change rebuilds the record index.
- Terminal viewer: the same record index drawn as aligned columns separated by `│`, header pinned on top,
  `←`/`→` move by column, cell text cut with `…` **[call]**; no cell selection.

### Format line (payload inside a log line)

- On the current line (Studio: caret line or selected line; TUI: top line or current match line), find
  the first `{`, `[` or `<` from which a complete JSON value or XML element parses, scanning at most
  16 MiB of the line **[call]**; prefer the longest parse.
- Studio: a docked panel below the text (like Find All) shows it formatted and coloured, with copy;
  follows the caret while open. TUI: a full-screen pane, `q`/`Esc` closes, keys as the viewer.
- Nothing found: "No JSON or XML found on this line".
- Available in the plain view of any document (also when no format was detected), not only for
  structured files.

### CLI

- `loglens format <file> [--as json|jsonl|yaml|xml|csv|tsv] [--indent 2|4] [--line N]` writes the
  formatted text to stdout, streaming (memory bounded on any size); CSV/TSV are printed as aligned columns
  **[call]**; `--line N` formats the payload of line N. Exit 0; 2 on open errors; 3 when the input had
  format errors (output still produced, errors on stderr with positions) **[call]**. Ignores the
  `formattedView.enabled` setting (an explicit command) **[call]**.
- `loglens stats` shows the detected format.

### Performance targets [call]

On the reference machine (docs/perf), files from the generator (LogGen gains JSON, JSON Lines, XML and
CSV document modes):

| Operation | Target |
|---|---|
| First formatted screen after the toggle (any size) | ≤ 200 ms |
| Formatting throughput, JSON / XML | ≥ 150 MB/s of source |
| CSV grid first screen after open (any size) | ≤ 200 ms |
| CSV record index | ≥ 300 MB/s |
| Grid scroll / jump (10 GiB CSV) | p95 ≤ 50 ms |
| Format line (1 MB payload) | ≤ 100 ms |
| Memory of formatter and record index | bounded, independent of file size except the index |

UI never blocked: formatting, record index and validation run in the background with progress in the
status bar / status line.

### Testing

- Core unit tests per formatter: canonical inputs vs. expected output files; byte-exact preservation of
  strings and numbers; member order and duplicates; deep nesting (10,000 levels without stack overflow);
  huge single-line input (100 MB, bounded memory); every supported encoding; truncated and invalid input
  (error line, rest copied); XML security cases (external entity, billion laughs) refused; YAML safe
  parsing.
- Round-trip check for JSON and XML: parsing the formatted output gives the same data model as the source.
- Detection tests: positive and negative samples per format, including look-alikes (log lines that start
  with `[`, YAML-looking plain text).
- CSV record index: quoted line breaks, escaped quotes, malformed records, all delimiters, follow.
- Grid and views: Avalonia headless tests (as phase 3) for drawing, navigation, copy; Terminal.Gui
  headless tests (as phase 4) for the TUI views.
- Feature switched off: tests that no detection runs and the UI shows no new items.
- Folding: node end by depth (nested, empty, single-line nodes), collapse/expand mapping of rows and lines,
  collapse to level on a large file with bounded memory, search into a collapsed node expands it.
- Performance benchmark mode recorded in `docs/perf/phase5.md`.

### Expand and collapse (folding)

Folding hides lines; the engine already shows a subset of lines through a row source (the filtered
view), so a collapsed node is a row source that skips the node's inner lines and shows a summary on its
first line. No change to the copy or the source.

- **Where**: the formatted view of JSON, JSON Lines and XML, and YAML (its source view). Not in the CSV
  grid or the plain view.
- **Depth of each line**: the formatter knows the nesting depth of every formatted line and stores it in
  a side file next to the temporary copy, 1 byte per line (depth capped at 255) **[call]**; YAML uses the
  indentation of its lines (block structure is indentation in YAML). A node starting on line *L* at depth
  *d* ends at the first later line with depth ≤ *d* (its closing line for JSON/XML).
- **Collapse one node**: gutter marker `▾` on lines that open a node with inner lines; click (or
  `Ctrl+Shift+[` / TUI `-`) collapses it, `▸` and the summary show it collapsed, click (or `Ctrl+Shift+]`
  / TUI `+`) expands. The summary keeps the opening text and adds a count, e.g.
  `"items": [ … 1,204 items ]`, `<order id="42"> … </order>` **[call]**. Finding a node's end on a huge
  node runs in the background (the marker shows progress); the UI never waits.
- **Collapse to level N** (`Ctrl+K` then `1`–`9` in Studio, TUI `z` then a digit; `Ctrl+K 0` / `z0` expands
  all) **[call]**: shows only lines with depth ≤ N, each collapsed node summarised. Implemented as a
  progressive row source over the depth file, like the live filter (works while formatting continues,
  bounded memory). JSON Lines: level 0 shows one line per record (its first formatted line with a
  summary).
- **State**: a set of collapsed nodes (by first line) plus an optional level; kept while the view is
  open, reset when the formatted copy is rebuilt.
- **With other features**: search moves into collapsed nodes and expands the node holding the match;
  go to line expands as needed; the filtered view and folding are exclusive (turning the filter on shows
  the filter; turning it off restores the folding) **[call]**; copy of a collapsed line copies the whole
  node's text up to the 64 MiB clipboard limit, else offers export **[call]**; export of the formatted view
  exports all lines (folding is a display state).
- Line numbers stay those of the formatted copy (or the source's, for JSON Lines records), so hidden
  lines leave a visible gap in the numbering.

## Scope and order

Everything above is in scope for the first release (product owner: "serve tutto"). Suggested build order,
each step usable on its own:

1. Core: detection, settings switch, streaming JSON / JSON Lines / XML formatters, temporary copies,
   position mapping, JSON Lines record map; LogLens Studio formatted view with colouring; format line.
2. CSV: record index, grid control in LogLens Studio, grid search / filter / find all.
3. Terminal viewer (formatted view, records, CSV column view, format line) and `loglens format`.
4. YAML colouring and validation.
5. Expand and collapse (all views and the terminal viewer); benchmarks, docs, status. Built last
   **[call]**, so that if it runs late it can follow shortly after the first release without holding back
   the rest.

## Left to the builder

Exact detection thresholds and the header heuristic; the colour palette; the lexer design and its state
search; checkpoint spacing; the buffer sizes of the streaming formatters; how the grid control is built
(own control in the style of `LogTextView` is expected — Avalonia's `DataGrid` does not virtualise
millions of rows well); the details bar layout; the TUI column view layout; the cache-directory naming;
whether YamlDotNet or another safe YAML parser is used (license must be permissive, MIT/Apache).
