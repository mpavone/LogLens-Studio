# LogLens — Design Specification

- **Date:** 2026-12-09
- **Status:** Approved by product owner (2026-12-09)
- **Platform:** .NET 10 (LTS), C#
- **Renamed:** Project renamed from MLogPad to LogLens (product owner decision, 2026-12-11).
  The GitHub repository (https://github.com/mpavone/MLogPad) keeps its old name for now; it will be
  renamed by the owner.
- 2026-12-11: GUI executable is loglens-studio, display name LogLens Studio; CLI stays loglens (product owner decision)

Items marked **[call]** are decisions made by the designer (not explicitly by the
product owner) and may be revisited. Everything else was decided with the product owner.

---

## 1. Intent

LogLens is a viewer (and, in the GUI, an editor) for very large text files, primarily
log files of several GB, where ordinary editors become slow or unusable because they
load the whole file into memory. It must open any file instantly, scroll smoothly, and
search fast, while using memory that does not grow with file size.

It is used in CloudOps work by three groups:

| Who | Situation | Primary front-end |
|---|---|---|
| Developers | Analyze product logs locally | GUI |
| Support staff | Receive logs (often several files) from customers; must find errors and time windows quickly | GUI |
| Sysadmins | Work on servers over SSH, no desktop | CLI + terminal viewer (TUI) |

It is also used for **configuration files**, where users need to change values. Config
files are usually small; logs are usually large. Both go through the same engine.

## 2. Goals

1. Open files of any size (target: tens of GB) with the first screen visible almost immediately.
2. Smooth, random-access navigation: scroll, go to line, go to time, jump to search hits.
3. Fast search: literal and regular expressions, find next/previous, find all, filtered view.
4. LogLens never locks files (product owner decision, 2026-12-10): other programs can always
   write, rename and delete an opened file. Two read modes exist: `None` (default, handle
   held without restricting others) and `Detached` (no handle held, advanced option).
5. Editing in the GUI on files of any size (typing, selection, clipboard, undo/redo,
   find & replace, save / save as).
6. Cross-platform: Windows, Linux, macOS (x64 and arm64).
7. Two front-ends over one engine: a desktop GUI and a command line tool (one-shot
   commands plus an interactive full-screen terminal viewer).
8. Understand log structure when possible (timestamp, level, multi-line records) via
   format profiles, and work as plain text when not.
9. Follow mode (tail) for growing logs, robust to log rotation.
10. Full Unicode support in the GUI text control (display and editing, §7.10).

## 3. Non-goals (v1)

- Editing in the terminal (TUI and CLI are **read-only**). The engine must allow adding
  it later without redesign.
- Opening compressed files/archives (`.gz`, `.zip`) directly.
- Merging several logs into one time-ordered view.
- Syntax highlighting / validation for config formats (JSON, YAML, XML, INI).
- Word wrap **[call]** (keeps the "one logical line = one visual row" model that makes
  scrolling of huge files simple; can be added later).
- Same-length in-place overwrite of the original file (risky; not needed).
- Installers, code signing, macOS notarization.
- Remote file access (SFTP etc.). Sysadmins run the CLI on the server itself.

## 4. Anti-goals (would be a failure even if it "works")

- **Slowness on large files.** Any operation (open, scroll, jump, search, filter, follow,
  edit, save) that feels sluggish on multi-GB files is a failure, regardless of feature
  completeness. The targets in §11 are the measurable form of this anti-goal; a feature
  that cannot meet them on large files must be redesigned, not shipped slow.
- Memory usage proportional to file size, or loading the whole file at any point.
- A UI that freezes during indexing, searching or saving.
- Interfering with the application producing the log when the user did not ask for a
  lock (e.g. a hidden lock caused by memory-mapping on Windows).
- Corrupting a file on save: changed encoding, BOM or line endings; lost permissions or
  owner; a symlink replaced by a regular file; a partially written file after a crash.
- Presenting a Unix advisory lock as if it were a real protection.

## 5. Constraints

- .NET 10 SDK (installed at `~/.dotnet` on the dev machine; a `global.json` pins 10.0.x).
- Same behavior on Windows, Linux, macOS, except where the OS forces differences (locking, §7.1).
- The CLI must run on a server **without a .NET installation**: self-contained single executable.
- All file offsets and line numbers are 64-bit.

## 6. Approaches considered

| | Approach | Trade-off |
|---|---|---|
| **A (chosen)** | Avalonia UI with a **custom-drawn text control** that reads lines from the Core; editing goes through a piece table | One engine for 5 KB configs and 3 GB logs, consistent performance, no third-party limits. Cost: caret, selection, keyboard, IME are written in-house — the most laborious part. |
| B | Avalonia: custom viewer for big files + AvaloniaEdit for files below a threshold | Syntax highlighting and editing for configs for free, but AvaloniaEdit loads everything in memory → large files not editable, or two different experiences; search/lock/highlighting integrated twice. |
| C | Web UI in a native window (Photino/Blazor) | Easy styling, but depends on WebKitGTK on Linux, weaker scrolling on tens of millions of lines, adds a second technology stack. |

The product owner chose **A** because it is the only option that gives identical behavior
(including editing) at any file size.

Terminal side (all options): **System.CommandLine** for commands, **Terminal.Gui v2** for
the interactive viewer.

## 7. Architecture

```
LogLens.sln
├─ src/
│  ├─ LogLens.Core        engine, no UI dependencies
│  ├─ LogLens.Gui         Avalonia desktop app
│  └─ LogLens.Cli         System.CommandLine commands + Terminal.Gui v2 viewer
├─ tests/
│  ├─ LogLens.Core.Tests
│  ├─ LogLens.Gui.Tests   (Avalonia headless, control logic)
│  └─ LogLens.Cli.Tests
├─ benchmarks/
│  └─ LogLens.Benchmarks  BenchmarkDotNet
└─ tools/
   └─ LogGen              synthetic log/config generator for tests and benchmarks
```

Two executables **[call]**: CLI `loglens`, GUI `loglens-studio`, display name "LogLens Studio" (`LogLens Studio.app` on macOS).
Separate executables avoid the Windows console/GUI subsystem problem and keep the CLI small.

### 7.1 FileSource — opening, locking, change detection

Single component that owns the OS file handle. Used identically by GUI and CLI.

**Reading** uses `RandomAccess.Read(SafeFileHandle, Span<byte>, long)`.
**Memory-mapped files are not used**: on Windows a mapped file cannot be truncated by
other processes (a hidden lock), and on all OSes truncation of a mapped file can crash
the process.

**Read modes** (product owner decision, 2026-12-10: LogLens never locks a file; the former
`Write` and `Exclusive` lock modes are removed from Core, CLI and GUI. The enum keeps the
name `LockMode`. Switching closes and reopens the handle):

| Mode | .NET open | Effect on other processes |
|---|---|---|
| `Detached` | No handle kept: each read opens the file with `FileShare.ReadWrite \| FileShare.Delete`, reads, closes | Anything, including opening the file exclusively (`FileShare.None`) and deleting it; LogLens never holds the file between reads |
| `None` (default) | `FileShare.ReadWrite \| FileShare.Delete` | May read, write, rename, delete, but cannot open it exclusively while LogLens holds it: on Windows through mandatory sharing; on Linux/macOS .NET also takes a shared `flock` on the handle, so other processes' exclusive opens (`FileShare.None`, i.e. `flock` `LOCK_EX`) fail too. `Detached` is the mode that avoids this (see `docs/locking.md`) |

- **Detached mode** (requested by the product owner: "open files without keeping a
  lock, so other processes can write to them"):
  - guarantee: no handle is held longer than a single read call (one scan buffer or one
    cache block); idle documents hold nothing;
  - the document is bound to the **path**, not to a file identity: if the file is
    replaced or rotated, the next poll detects it (fingerprint/length) and the document
    reloads from the new file — the old file cannot be retained, regardless of follow;
  - if the path disappears, content already cached stays visible, other reads fail
    gracefully and the status shows "file not available";
  - cost: one open per read (negligible compared with a 1 MB scan buffer); between two
    polls a read may hit a just-replaced file — accepted, corrected at the next poll.
- `Detached` is an advanced option (setting `DefaultLockMode`, CLI `--lock detached`); the GUI
  offers no lock selector and shows the read mode only when it is `Detached`.
- When another program modifies the opened file (growth, rewrite), the GUI shows a transient
  status-bar indicator "Modified by another program"; the notifications of the table below
  (rotated, truncated/replaced, deleted) are unchanged.

**Change detection** (mode `None`): polling (default 500 ms **[call]**) of size and
last-write time, plus `FileSystemWatcher` as a hint (unreliable on macOS and network
shares, so polling is authoritative). A fingerprint (hash of the first 4 KB **[call]**)
detects replacement.

| Detected | Reaction |
|---|---|
| File grew | Index the new tail incrementally; in follow mode scroll to end |
| File shrank or fingerprint changed (rotation, rewrite) | Read-only doc: re-index from scratch, keep position if possible, notify. Edited doc: see §7.6 |
| File deleted/renamed, **follow off** | Keep reading the open handle (Unix always; Windows thanks to `FileShare.Delete`); show "file deleted/moved" in status |
| File renamed and a new file appears at the path, **follow on** (rotation) | Behave like `tail -F` **[call]**: finish reading the old handle, then switch the document to the new file at the path (new handle with the same read mode, index/cache reset), notify "rotated — now showing new file". An edited (dirty) document never switches automatically. |

Change detection therefore watches both the open handle and the path.

### 7.2 Encoding and line endings

- Detection: BOM (UTF-8, UTF-16 LE/BE); without BOM, a sample is checked as UTF-8
  **tolerantly** (product owner decision, 2026-12-10): it is UTF-8 if it is valid UTF-8, or
  if its valid multi-byte UTF-8 sequences are at least 4 times its invalid sequences
  (so a few corrupted bytes in a UTF-8 log show as U+FFFD instead of turning the whole file
  into mojibake); otherwise fall back to a single-byte code page (Windows-1252 default
  **[call]**, configurable; requires `CodePagesEncodingProvider`). User can override encoding.
- UTF-32 not supported **[call]**.
- Line endings: LF and CRLF recognized; the CR of CRLF is not displayed. Lone CR is
  treated as an ordinary character **[call]**. The document remembers the dominant line
  ending and uses it **only for newly typed/pasted line breaks**; existing line endings
  are never normalized (see §7.7, byte fidelity).
- The encoding override is a **view** setting: it never converts the file. Converting
  requires the explicit command "Save with encoding…" **[call]**.
- For UTF-16, newline scanning looks for the 2-byte code unit at even offsets.

### 7.3 Line index

- Built by a background task that scans the file with vectorized `IndexOf` on large
  buffers (e.g. 1–4 MB). Reports progress; consumers can use lines already indexed.
- Memory target: **≤ 4 bytes per line on average** **[call]** (e.g. absolute `long`
  checkpoint every N lines + compact relative offsets). Exact layout left to the builder.
- Incremental: appending data extends the index without rescanning.
- **Before indexing completes**, the viewer still works: the scrollbar maps to byte
  offset, and jumping to an unindexed region finds the next line start locally. Line
  numbers there are shown as unknown/estimated **[call]**.
- Files without a trailing newline: the last line is still a line.

### 7.4 Reading and caching

- LRU cache of fixed-size blocks (e.g. 64 KB) with a total budget (default 64 MB **[call]**).
- Decoding to text only for lines actually displayed or matched.
- **Very long lines** (e.g. 50 MB single-line JSON): the views render only the first
  64 KB of a line **[call]** with a visible truncation marker; search still covers the
  whole line; "copy/export line" works on the whole line.

### 7.5 Search engine

- Modes: literal (case-sensitive / insensitive), regular expression (.NET `Regex`),
  whole word option.
- Literal case-sensitive search works on **encoded bytes** (pattern encoded in the file's
  encoding), using `IndexOf` / `SearchValues`. Case-insensitive and regex decode chunks
  as needed (ASCII fast path left to builder).
- Regex is evaluated **per line** (a match cannot span lines) **[call]**. With a
  profile active, search is still per line, but the **filtered view shows the whole
  record** containing a matching line (e.g. a hit in a stack trace shows the record's
  header line and all its continuation lines) **[call]**. Patterns spanning several lines
  of a record are out of v1; option
  `NonBacktracking` exposed; a per-search timeout protects from catastrophic patterns.
- Large files are split into chunks searched in parallel; matches are emitted in file
  order, incrementally (first hit appears as soon as found), with progress and cancellation.
- Result = ordered set of line numbers (and match positions for highlighting).
- Operations: find next/previous from the caret, find all (results list), **filtered
  view** (show only matching lines/records), match count.
- Search works over the **document** (§7.6), so it sees unsaved edits.

### 7.6 Document model and editing (GUI only in v1)

- A `TextDocument` abstraction sits over `FileSource` and is what every view and the
  search engine read from. Read-only documents are a thin pass-through.
- Editing uses a **piece table** organized as a balanced tree (as in VS Code's piece
  tree), each node caching byte length and line-feed count, so line ↔ offset lookups
  stay logarithmic. Pieces refer either to the original file (by offset) or to an
  in-memory add buffer.
- **Edit mode is explicit** **[call]**: files open in view mode; the user enables
  editing (menu/shortcut). Prevents accidental edits to logs.
- Editing is enabled only once the line index is complete **[call]**.
- Features: typing, delete, selection (incl. keyboard), copy/cut/paste, undo/redo
  (unbounded within memory), find & replace, replace all, save, save as, dirty marker,
  prompt on close.
- **Clipboard limit:** copying more than 64 MB **[call]** is refused with an offer to
  "Export selection to file".
- **Replace All on large files** **[call]**: if the number of replacements would exceed
  a threshold (e.g. 100,000), the operation is executed as a streaming transform into a
  new file (user picks: overwrite with confirmation, or save as). It is not undoable
  inside the session, and the user is told so before it runs. Below the threshold it is
  a normal undoable edit.
- **No lock while editing** (product owner decision, 2026-12-10): a dirty document keeps
  the file unlocked; external changes are handled as below.
- **External change while dirty**:
  - append-only growth: harmless, pieces refer to old ranges; follow is paused while dirty.
  - shrink/rewrite/fingerprint change: original pieces may be invalid. Edits are
    frozen, the user is warned, and offered to reload (discarding edits). Save is
    blocked to avoid writing corrupted content.
- **Byte fidelity** **[call]**: pieces referring to the original file are kept as raw
  bytes and written back unchanged (mixed line endings, lone CRs and invalid byte
  sequences included). Text typed or pasted by the user is encoded into the add buffer
  in the file's encoding. If it contains characters the encoding cannot represent
  (e.g. "€" in ISO-8859-1, CJK in Windows-1252), the user is warned at input time and,
  on save, offered "convert to UTF-8" or "cancel"; nothing is ever silently replaced
  with `?`.

### 7.7 Save pipeline

1. Check free disk space in the target directory ≥ expected output size.
2. Write the document (streaming over pieces) to a temp file **in the same directory**,
   preserving encoding, BOM and line-ending convention; flush to disk.
3. Release LogLens's handle on the original, replace atomically:
   Windows `File.Replace` (keeps ACLs/attributes); Unix rename over the original after
   copying mode (`File.GetUnixFileMode`/`SetUnixFileMode`) and, if running with rights,
   owner/group (P/Invoke `chown`). If the owner cannot be preserved, warn.
4. **Symlinks:** resolve to the final target and replace the target, never the link.
5. **Hard links** (link count > 1, Unix): temp+rename would break the link; warn and ask
   **[call]** (builder may implement copy-back instead if simple).
6. Reopen the new file with the document's read mode, rebuild the index (or derive it from
   the piece tree — builder's choice), reset the undo history base.
7. On any failure the original file is untouched and the temp file removed.

Progress and cancellation for large saves.

### 7.10 Unicode and text rendering

Full Unicode support was required by the product owner (customers may produce logs and
configs in any script).

GUI text control:
- Rendering uses Avalonia's text shaping (HarfBuzz via `TextLayout`/`TextShaper`) for
  **visible lines only**, with a cache of shaped lines; the grid model is not assumed.
- **Grapheme clusters** are the unit for caret movement, selection, delete and
  "column" numbers (combining marks, emoji ZWJ sequences, flags, Hangul jamo).
- **Wide characters** (East Asian) and **emoji** render at their real width; font
  fallback for scripts missing from the chosen monospace font.
- **Bidirectional text** (Arabic, Hebrew): Unicode Bidi Algorithm per line for display;
  caret movement and hit-testing follow visual order; selection is logical
  (contiguous in memory), drawn as possibly discontinuous visual ranges.
- **IME composition** (Chinese, Japanese, Korean, etc.) on Windows, macOS and Linux via
  Avalonia's text input method client: preedit text shown inline at the caret,
  committed into the piece table only on commit.
- Tabs: configurable width, aligned on a column grid measured in the font's average
  advance **[call]**.
- Horizontal extent: lines have variable width; horizontal scroll range is the widest
  line seen so far in the viewport neighbourhood **[call]**, not a full-file scan.
- Control characters and invalid sequences rendered visibly (e.g. `␀`, U+FFFD).
- Search: case-insensitive matching uses Unicode simple case folding (invariant
  culture) **[call]**; "whole word" uses Unicode word boundaries.

TUI (read-only): shows wide characters and combining sequences as the terminal allows
(Terminal.Gui v2 width handling); bidi is displayed in logical order, since terminals
do not reliably support it **[call]**.

This is one of the largest work items; Phase 3 and Phase 6 estimates must reflect it,
and there are dedicated test corpora (multi-script samples) in `LogGen`.

### 7.8 Format profiles and records

- A **profile** defines: a regex identifying the start of a record (lines not matching
  are continuation lines, e.g. stack traces), a timestamp capture group + format
  (or ISO 8601), a level capture group + mapping to `Trace/Debug/Info/Warn/Error/Fatal`.
- Built-in profiles: log4net default pattern, NLog default layout, Serilog default text
  output, JSON lines (common field names such as `@t`/`@l`, `timestamp`/`level`).
  Exact patterns left to the builder, based on each framework's default layout.
- User profiles: JSON files in the per-user config directory (§10).
- **Auto-detection:** on open, test profiles against the first few hundred lines; pick
  the best match above a confidence threshold, else plain text. User can override.
- With a profile:
  - record index (subset of line index, built in background),
  - level filter (combinable with search filter),
  - level coloring,
  - **go to time**: binary search on record timestamps, tolerant of small local
    disorder (exact algorithm left to builder),
  - record-aware navigation (next/previous error).
- Without a profile everything still works line-based.

### 7.9 Highlighting rules

- User-defined rules: regex → foreground/background color, applied to visible lines only.
- Work with or without a profile. Stored in config (§10), shared by GUI and TUI
  (TUI maps colors to the terminal palette).

## 8. GUI (Avalonia): LogLens Studio

- Tabs, one document per tab; open via dialog, drag & drop, command-line argument,
  recent files.
- Custom text control: line numbers gutter, horizontal scroll, monospace font
  (configurable), light/dark theme following the OS.
- Navigation: go to line, go to time (with profile), next/previous error, bookmarks
  **[call]** (in-memory, per tab).
- Search bar (literal/regex, case, whole word), find all results panel, filtered view
  toggle, level filter.
- Follow mode toggle.
- No lock selector; a "Modified by another program" indicator; read mode shown only when `Detached`.
- Status bar: encoding, line ending, size, line count / indexing progress, read mode (when `Detached`),
  profile, follow state, edit/view mode, dirty.
- Edit mode features per §7.6.
- Export selection / filtered lines to file.
- One document per tab; search across all open tabs is out of v1 **[call]**.
- Highlighting rules and profiles are edited as JSON config files in v1 **[call]**
  (a UI editor can come later).

## 9. CLI (`loglens`) — read-only

### 9.1 Commands (System.CommandLine)

Commands that read files (`search`, `filter`, `stats`) accept **several files or glob
patterns** (e.g. `*.log`); output is prefixed with the file name, as `grep` does **[call]**.

| Command | Purpose |
|---|---|
| `loglens <file>` / `loglens view <file>` | Open the interactive viewer (TUI). With no TTY, behaves like `lines` for the whole file |
| `search <file> <pattern>` | `--regex --ignore-case --word --count --context N --max N --line-numbers` |
| `lines <file> <from>[-<to>]` | Print a line range |
| `head` / `tail <file> [-n N] [-f]` | `-f` follows growth and rotation |
| `filter <file>` | `--level`, `--from/--to` time, `--grep`; uses profile |
| `stats <file>` | Size, line count, encoding, line ending, detected profile, time range, count per level |
| `profiles list` | Built-in + user profiles |

Global options: `--lock detached|none`, `--encoding`, `--profile`.
Exit codes grep-like: 0 found/ok, 1 no match, 2 error.
`search` and `filter` also accept **stdin** (streaming, no index) **[call]**.

### 9.2 Terminal viewer (Terminal.Gui v2)

- Same Core features as the GUI, read-only: scroll, go to line/time, search with
  n/N, find all list, filtered view, level filter, follow, highlighting, read mode.
- Keys modeled on `less` where natural **[call]**: arrows, PgUp/PgDn, `g`/`G`, `/`, `?`,
  `n`/`N`, `:` go to line, `t` go to time, `F` follow, `&` filter, `q` quit; help screen
  on `h`.
- Must work over SSH in common terminals (xterm-256color, Windows Terminal, macOS
  Terminal, PuTTY); degrade to 16 colors.

## 10. Configuration

- Per-user directory: `%APPDATA%\LogLens` (Windows), `~/.config/loglens`
  (Linux, honoring `XDG_CONFIG_HOME`), `~/Library/Application Support/LogLens` (macOS).
- On first start, when this directory does not exist and the pre-rename MLogPad directory does
  (`MLogPad` / `mlogpad` in the same places), its contents are copied over; the old directory is never deleted.
- Files: `settings.json`, `profiles/*.json`, `highlighting.json`. Shared by GUI and CLI.
- Missing/invalid config never prevents opening a file: fall back to defaults and report.

## 11. Performance targets [call]

Reference: local NVMe SSD, file in OS cache unless stated ("warm").

| Metric | Target |
|---|---|
| First screen visible after open | ≤ 200 ms, any size |
| Line indexing throughput (warm) | ≥ 1 GB/s; cold = disk-bound |
| Memory for a read-only document | ≤ 64 MB cache + ≤ 4 B/line index + UI |
| Jump anywhere (indexed) and render | ≤ 16 ms |
| Literal case-sensitive search (warm) | ≥ 1 GB/s |
| Simple regex search (warm) | ≥ 200 MB/s |
| Save of a 3 GB edited file | disk-bound, with progress |
| UI responsiveness | no blocking operations on the UI thread; everything long is async, cancellable, with progress |

Benchmarks in `LogLens.Benchmarks` track these; regressions are visible in CI.

## 12. Errors and edge cases to cover

Empty file; file without trailing newline; binary file (show with replacement chars,
warn); file > 4 GB and > 2^31 lines; very long lines; mixed line endings; invalid UTF-8
sequences; file deleted/rotated/truncated while open; permission denied; network share;
disk full during save; lock refused; config file invalid.

## 13. Testing

- Unit tests for Core (xUnit **[call]**): index, encodings, search (literal/regex,
  chunk boundaries, matches across chunk edges), read modes per OS (no lock on others), change detection.
- **Piece table property tests**: random edit sequences compared against a naive
  string model (content, line count, line↔offset mapping, undo/redo).
- Save pipeline tests: encoding/BOM/line-ending preservation, permissions, symlink,
  failure midway leaves original intact.
- Large-file tests (multi-GB, generated by `LogGen` in a temp dir) run on demand / nightly,
  not in every build.
- Avalonia headless tests for the text control's logic (caret, selection, scrolling math),
  including grapheme, bidi and IME-composition cases.
- CLI tests: command output and exit codes.

## 14. Packaging

- CLI: self-contained single-file per RID: `win-x64`, `win-arm64`, `linux-x64`,
  `linux-arm64`, `linux-musl-x64`, `osx-x64`, `osx-arm64`. **Native AOT vs.
  self-contained JIT is left to the builder**, decided by benchmark: Native AOT gives
  instant startup but `RegexOptions.Compiled` falls back to the interpreter (slower
  regex search); Terminal.Gui v2 AOT compatibility must also be verified. Acceptance:
  startup ≤ 300 ms, no .NET install required.
- GUI: self-contained per RID; Windows zip, Linux tar.gz, macOS `.app` in a zip.
- Native AOT cannot cross-compile across OSes: builds need per-OS runners (CI design
  left to the builder).

## 15. Delivery phases

1. **Core read-only:** FileSource + read modes, encoding, line index, block cache,
   search, change detection/follow. Tests + benchmarks + `LogGen`.
2. **CLI commands** (`search`, `lines`, `head`, `tail`, `stats`) — first real consumer of Core.
3. **GUI read-only:** tabs, custom text control with full Unicode rendering
   (shaping, bidi, wide chars), search/find all/filtered view, go to line, lock UI, follow.
4. **Terminal viewer (TUI).**
5. **Profiles & highlighting** across Core, CLI (`filter`), GUI and TUI.
6. **GUI editing:** piece tree, edit mode, grapheme-aware caret/selection, IME, undo/redo,
   clipboard, find & replace, save pipeline.
7. **Packaging** for all RIDs.

Each phase ends with a usable, tested deliverable.

## 16. Left to the builder

Exact line-index layout; block size and cache policy; chunking and parallelism of
search; piece-tree implementation details and undo representation; index rebuild vs.
derivation after save; built-in profile regexes; go-to-time algorithm; Native AOT vs.
JIT for the CLI; CI setup; the exact Unix `flock` semantics of each read mode
(must be verified and documented).
