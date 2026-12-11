# Terminal viewer (TUI) — design

Date: 2026-12-11. Phase 4 of `2026-12-09-loglens-design.md` (§9.2, §15). Branch: from `phase3-gui`.

## Intent

Read logs on servers over SSH, where there is no desktop: `loglens <file>` in a terminal opens a full-screen,
read-only viewer with the same core abilities as LogLens Studio — any file size, no lock on the file, search,
find all, filtered view, follow. Product owner: "per leggere i log sui server via SSH". How the executable gets on
the servers is not this phase's concern (product owner: "il programma sarà già presente").

## Goals

- `loglens <file>` / `loglens view <file>` with a TTY on both stdin and stdout opens the viewer; otherwise
  (output or input redirected) the current behaviour stays: the whole file is printed (spec §9.1).
- First screen ≤ 200 ms on any size, measured from the open (spec §11 "after open"), not from process start;
  process start-up time is measured and reported in `docs/perf/phase4.md` but Native AOT stays in phase 7
  **[call]**. UI never blocked (spec §11).
- Features (spec §9.2 minus what needs profiles):
  - scroll by line/page, top/bottom, horizontal scroll for long lines; mouse wheel;
  - go to line;
  - search forward/backward (literal, regex, case, whole word), next/previous match, match highlighted;
  - find all: a list of matching lines, Enter jumps to the line;
  - filtered view: only matching lines, toggled;
  - follow (tail -f), robust to rotation, as in the GUI;
  - status line: file name, position (line / total, %), indexing progress, follow state, read mode when
    `Detached`, "file deleted" / "modified" notices;
  - help screen.
- Works in xterm-256color, Windows Terminal, macOS Terminal, PuTTY; degrades to 16 colours.
- Options `--lock detached|none` and `--encoding` apply as for the other commands.

## Non-goals

- Profiles, go to time, level filter/colouring, highlighting rules (phase 5, postponed by the product owner).
- Editing (spec: TUI is read-only). Several files / tabs in one session. Changes to Studio's behaviour (only the code move). Bookmarks. Copy to clipboard (the terminal's
  own selection is used; see "Mouse" below). Packaging and server deployment (phase 7).

## Anti-goals

- Freezing on a huge file (waiting for the full index before showing or jumping).
- Locking the file or stopping the writer from rotating it.
- Leaving the terminal in a broken state on exit, Ctrl+C, crash or SSH drop.
- Breaking `loglens <file> | grep …` or other pipe usage.

## Approaches

- **A. Terminal.Gui v2 (stable 2.6.0)** — chosen by the product owner. Screen, input, resize, colours and OS
  differences come from the library, plus ready views (prompt field, list, dialogs). The log view is our own
  `View` subclass drawing only visible rows, as in the GUI. Cost: library churn between versions, a few MB more.
- B. Own ANSI screen engine (less-style): full control, small, instant start; but keys/escape sequences, resize,
  Windows console, list and help screen all ours, and every odd terminal becomes our bug. Rejected.
- Spectre.Console: formatted output, not an interactive viewer. Rejected.

## Design

### Shared viewing code (Core)

The GUI's view-independent pieces move from `LogLens.Gui/TextView` to `LogLens.Core/Viewing` (namespace
`LogLens.Core.Viewing`), unchanged in behaviour, used by both GUI and TUI: `IRowSource`, `DocumentRowSource`,
`FilteredRowSource`, `DisplayText` / `DisplayLine`, `VisibleLineCache`. **[call]** — avoids a second
implementation of windowed line loading and the filtered view; they have no Avalonia dependency. GUI tests keep
passing; their tests move with them where they test only these classes.

### Project layout **[call]**

- The viewer lives in `LogLens.Cli` (one `loglens` executable, as spec §4 says), folder `Tui/`, with
  `Terminal.Gui` 2.6.0 as a package reference.
- `view` command: TTY → `TuiViewer.Run(path, options)`; no TTY → current `LinesCommand` path.
  `LOGLENS_NO_TUI=1` forces the print path **[call]** (escape hatch for odd terminals).
- Separation: a UI-free `ViewerModel` (document, row source, top row, left column, search state, follow, status
  text, commands such as `ScrollBy`, `GoToLine`, `FindNext`, `ToggleFilter`) holds all logic and is unit-tested
  without a terminal; Terminal.Gui views (`LogView`, `StatusLine`, `PromptLine`, `FindAllList`, `HelpView`) only
  draw and map keys to model commands.

### Screen

```
 2026-12-11 10:00:01,123 [12] INFO  App.Startup - Service started
 2026-12-11 10:00:01,456 [12] ERROR App.Db - Connection failed      <- match in reverse video
 ...
 app.log  line 1,204,551 / 467,282,698  (0%)  indexing 42%  FOLLOW    h:help
```

- Log rows fill the screen above one status line. No line-number gutter by default; `-N` / `--line-numbers`
  option and the `#` key toggle it **[call]** (less: `-N`).
- Long lines are cut at the right edge; `←`/`→` scroll horizontally by half a screen **[call]** (less behaviour).
  No wrapping in v1 **[call]**.
- Control characters shown with the GUI's symbols (`DisplayText.ForDisplay`); tabs expanded to 8 columns
  **[call]**; wide and combining characters measured by Terminal.Gui's width handling; bidi in logical order
  (spec §7.10).
- Current match: reverse video; other matches on screen: underline/colour **[call]**.
- Colours follow the terminal's default foreground/background; only the status line and highlights use colours.

### Keys (modeled on `less`, spec §9.2)

| Key | Action |
|---|---|
| `↑` `↓` `j` `k` `Enter` | one line |
| `PgDn` `Space` `f` / `PgUp` `b` | one page |
| `d` / `u` | half page |
| `g` `Home` / `G` `End` | first / last line |
| `←` `→` | horizontal scroll |
| `:` *N* or *N* `g` | go to line N |
| `/` *text* / `?` *text* | search forward / backward from the screen |
| `n` / `N` | next / previous match in the same / opposite direction |
| `Ctrl+R` in the prompt | toggle regex; `Ctrl+E` exact case; `Ctrl+W` whole word **[call]** (`Ctrl+I` is Tab in a terminal) — prompt shows the active flags |
| `&` *text* | filtered view of lines matching *text* (also becomes the current search); `&` + Enter on empty text leaves it |
| `L` | find all list of the current search **[call]** |
| `F` | follow; any key or Ctrl+C stops following (less behaviour) |
| `#` | toggle line numbers |
| `h` `F1` | help |
| `q` `Esc` (outside prompts) | quit |
| `Ctrl+C` | cancels a running search/prompt; outside them does nothing (less) **[call]**. While the viewer runs, the CLI's `InterruptHandler` must not turn Ctrl+C into exit 130 |

Search defaults: literal, case-insensitive when the text is all lower case ("smart case", like less `-i`)
**[call]**.

### Behaviour

- Search runs in the background (`SearchEngine.FindNextAsync`), shows progress in the status line, wraps with a
  notice "search hit BOTTOM, continuing at TOP" **[call]**, Ctrl+C cancels; "Pattern not found" when none.
- Find all and filtered view are **one result set, as in the GUI** **[call]**: one search's matching lines feed
  both the `L` list and the `&` filter. `L` while a filter is active lists the filter's lines. Capped at
  1,000,000 lines (`FindAllViewModel.MaxMatchingLines`, as in the GUI). The UI-free part of the GUI's find-all
  accumulation (collecting hits per line, cap, progress) moves to `LogLens.Core.Viewing` with the row sources so
  both front-ends share it **[call]**; the Avalonia view model keeps only its UI throttling.
- Find all list: full-screen list (line number + preview), filled incrementally; Enter jumps and closes;
  `q`/`Esc` closes.
- Filtered view: `FilteredRowSource`; status shows "filter: text (N lines)"; scrolling and search work inside it.
- Follow: document follow on, view sticks to the end while the user is at the end; rotation and truncation
  handled by the Core as in the GUI; deleted file shown in the status line.
- **End of file before the index is complete** (product owner: show it at once). `G`/End and `F` on a file still
  being indexed show the last screen of the file immediately: rows are found from byte offsets
  (`FindNextLineStart`, `ReadLineAt`, reading backwards from the end for previous line starts), not from line
  numbers. While in this mode the status line shows `line ? / ?` with the byte position as a percentage; scrolling
  up and down works by reading neighbouring lines from bytes; when indexing reaches the shown position the view
  switches to normal line-numbered rows without moving on screen. `:N` and `g` still need the index for lines
  beyond it and wait for it with progress, cancellable (as in the GUI). This byte-offset row source lives in
  `LogLens.Core.Viewing` so Studio can adopt it later **[call]**; Studio is not changed in this phase.
- **Live filter in follow** (product owner: like `tail -f | grep`). With a filter active and the file growing, new
  matching lines are appended to the filter (and to the find-all list) and the view stays at the end when it was
  there. On truncation or rotation the filter is run again on the new file. Built into the shared find-all
  accumulation in `LogLens.Core.Viewing`; Studio keeps its snapshot behaviour in this phase **[call]** (wiring it
  there is a small follow-up).
- Open errors (missing, permission, directory, lock) print the same message and exit code as `lines` before the
  screen starts. Binary file: open anyway, notice in the status line (GUI behaviour).
- Mouse: wheel scrolls; no in-app selection — Shift+drag (terminal's own selection) works in common terminals
  **[call]**.
- Exit: terminal restored on `q`, SIGTERM, SIGHUP (SSH drop) and unhandled exceptions; exit code 0, 2 on errors.

### Testing

- `ViewerModel` unit tests (scrolling, go to line, search next/prev/wrap, filter, follow stickiness, status text)
  over real temp files, in `LogLens.Cli.Tests`.
- View tests with Terminal.Gui's fake driver: draw a known file and assert screen text; key mapping.
- CLI test: `view` with redirected output still prints the file.
- Performance check: first screen and a jump on the 10 GiB benchmark file, recorded in `docs/perf/phase4.md`.
- Manual checks list (real terminals over SSH, 16 colours, resize, PuTTY) in `docs/cli.md`.

## Left to the builder

The nearest stable Terminal.Gui v2 release may replace 2.6.0 (verified stable on NuGet, 2026-12-11) if its API
needs it. Exact Terminal.Gui view structure and colour scheme; how the status line is laid out when narrow; timing of
indexing-progress refreshes; the fake-driver test helpers; how `VisibleLineCache` is sized for a terminal.
