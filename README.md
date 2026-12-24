# LogLens Studio

**Open, search and follow log files of any size, including files another program is still writing.
LogLens never locks them.**

LogLens is a cross-platform (.NET 10) viewer for large text files, mainly log files of several GB or
tens of GB, where ordinary editors become slow or unusable because they load the whole file into
memory. It comes in two front-ends that share one engine:

- **LogLens Studio** (`loglens-studio`): a desktop window for developers and support staff.
- **`loglens`**: a command-line tool for servers and scripts, for example over SSH, with an interactive
  terminal viewer (`loglens view app.log`).

![A 10 GiB log open in LogLens Studio](docs/perf/screenshots/phase3-10gib.png)

## Why LogLens

### Log files of any size

Files are never loaded into memory. The first screen appears at once, from the lines read so far,
while the rest of the file is indexed in the background. You can scroll, jump, search and copy while
it indexes. Memory stays small: the line index takes a few bytes per line.

A 50 GiB log of 467 million lines opens in under 10 ms (see [Performance](#performance)).

### Files that are open and locked by another program

Many programs keep their log file open while they write to it, and some editors and viewers then
refuse to open it, or open it only once the program stops. LogLens opens every file **read-only and
fully shared**, so it can read a log that its application keeps open, including files the writer has
locked against other *writers*.

The one exception is a program that opens its file with no sharing at all (exclusive access). Then
nobody can read the file, LogLens included, and LogLens reports *"File is locked by another
process"*.

### No locks: the application keeps logging

**LogLens never locks a file.** While a file is open in LogLens (GUI or CLI), other programs can always
write to it, rename it and delete it. The application that produces the log does not notice LogLens:
it keeps writing, and log rotation (renaming `app.log` to `app.log.1` and creating a new `app.log`)
keeps working.

There are two read modes:

| Mode | Behaviour |
|---|---|
| `none` (default) | LogLens keeps one read handle open, which does not restrict any other program. |
| `detached` (advanced) | No handle is kept between reads: each read opens and closes the file. Use it with a program that needs its file exclusively from time to time, for example a Windows logger that rotates by reopening its file without sharing. |

What other programs can and cannot do on each operating system is described in
[docs/locking.md](docs/locking.md).

### Follow a growing log

Like `tail -f`, LogLens follows a log while it grows:

- **LogLens Studio:** **View › Follow** (Ctrl+Shift+F, or the **Follow** button in the status bar)
  keeps the view at the end of the file as new lines arrive. Even without follow, the status bar shows
  *"Modified by another program"* when the file changes, and new lines are added to the view.
- **CLI:** `loglens tail -f app.log` prints the last lines, then every new line as it is written.

Both handle **rotation** (they finish the old file, then move to the new one) and **truncation** (they
start again from the new beginning of the file).

## Features

**LogLens Studio (desktop)**

- **Open Folder**: a sidebar lists a folder's files; a click opens a file.
- **Find in Files**: search every file of a folder (file-name patterns such as `*.log;*.txt`, subfolders
  included or not, literal text or regular expressions); results grouped by file, a click opens the match.
- Tabs, recent files, drag and drop; encoding (UTF-8, UTF-16, single-byte code pages) and line
  endings detected automatically.
- Go to line, bookmarks, smooth scrolling on files of tens of GB.
- Search: literal text or regular expressions, match case, whole word, find next / previous.
- **Find all** with a result list, and a **filtered view** that shows only the matching lines with their
  original line numbers.
- Copy and export (selection or filtered lines) without loading the file.
- **Formatted view**: JSON, JSON Lines and XML shown indented and coloured, on files of any size, with
  whole records for JSON Lines and **Format Line** for a JSON or XML payload inside a log line.
- **Expand and collapse** in the formatted and YAML views: `▾` / `▸` markers (click, or Ctrl+Shift+[ and
  Ctrl+Shift+], View › Fold for levels 1 to 9), a summary such as `{ … 3 keys }` on a collapsed line; search, go to
  line and F8 open the blocks they need.
- **YAML view**: YAML files coloured in the same tab, with a background syntax check (red gutter marks, F8 to the
  next error), on files of any size.
- **CSV grid**: CSV and TSV files as a table (dialect bar, search, filter, sort by a column, go to row and column, export), on files
  of any size.
- Full Unicode display (emoji, CJK, right-to-left), light and dark theme.

**`loglens` (command line)**

- `lines`, `head`, `tail` (with `-f` to follow), `search` (grep-like: regex, ignore case, whole word,
  context, count, several files and globs, standard input) and `stats`.
- **Terminal viewer** (`loglens view <file>`, or just `loglens <file>` on a terminal), modelled on `less`:
  scroll, go to line, search forward and backward, a filtered view of the matching lines, a find-all list,
  follow (`F`), `G` to the real end of a file that is still being indexed. It works over SSH; in a pipe
  `loglens <file>` still prints the file.
- **Formatted view in the terminal** (`P` in the viewer, or `loglens view -P <file>`): JSON, JSON Lines and XML
  indented and coloured, YAML coloured and syntax-checked, on files of any size (whole records for JSON Lines),
  CSV and TSV as a column view, and `J` to format the JSON or XML payload inside a log line. `-` and `+` collapse
  and expand the node at the top, `z` then 1-9 collapses to a level, `z 0` expands all.
- **`loglens format <file>`**: prints JSON, JSON Lines, YAML, XML, CSV or TSV formatted, streaming with bounded
  memory (`--as`, `--indent`, `--line N`); `loglens stats` shows the detected format.
- Read-only: it never writes to the files it reads.

See the guides: [LogLens Studio](docs/gui.md) and [the command-line tool and terminal viewer](docs/cli.md).

## Performance

Measured in LogLens Studio on one laptop (Intel i7-12700H, 30 GiB RAM, NVMe disk, Linux). The 10 GiB
file fits in the operating system's file cache; the 50 GiB file does not, so it is read from disk.

| | 10 GiB log | 50 GiB log |
|---|---|---|
| **Lines in the file** | **93,454,414** | **467,282,698** |
| First screen drawn | 7.6 ms | 9.1 ms |
| Whole file indexed (in the background) | 1.9 s (5.8 GB/s) | 37.9 s (1.4 GB/s, from disk) |
| Jump to a random line (mean / p95) | 3.9 / 4.9 ms | 4.1 / 5.5 ms |
| Scroll one page (mean / p95) | 1.3 / 2.0 ms | 1.5 / 3.7 ms |
| Memory after indexing | 136 MB | 680 MB |
| Find all `for order 42` | 9,766 lines in 1.0 s | 48,961 lines in 13.8 s |
| Window responsiveness during find all (p95) | 41 ms | 22 ms |

The terminal viewer (headless, 80x24 screen) draws its first screen in about 5 ms after the open and
shows the end of a 10 GiB file in 3 ms while it is still being indexed; the whole `loglens view` process
takes about 0.33 s to show its first screen under a pseudo-terminal, most of it start-up
([docs/perf/phase4.md](docs/perf/phase4.md)).

Collapsing the root of a 1 GiB JSON file (37 million formatted lines) shows its first row in about 7 ms and
finds the whole node in 0.12 s with 18 MB more memory; level 1 of a 1 GiB JSON Lines file takes 26 ms to the
first screen ([docs/perf/phase5.md](docs/perf/phase5.md)).

With the command-line tool on the 50 GiB log, `loglens head` prints in 0.07 s. Commands that need
the whole line index (`stats`, `tail`, a range deep in the file) take about 38 s. A full `search` takes
52 s (literal text) or 82 s (regular expression).

The first screen and navigation do not depend on the file size. Memory grows with the number of lines
only (about 1.5 bytes per line for the line index), never with the file size. Method and full results:
[docs/perf/phase3.md](docs/perf/phase3.md) (1, 5 and 10 GiB) and
[docs/perf/50gib.md](docs/perf/50gib.md) (50 GiB, GUI and CLI).

## Getting started

### From a release archive

[Releases](https://github.com/mpavone/LogLens-Studio/releases) has ready-made archives for Linux x64,
Windows x64 and macOS (Apple Silicon and Intel). They are self-contained: no .NET install is needed.

On Linux, unpack the archive and run its installer. It copies `loglens` and `loglens-studio` to
`~/.local/bin` and adds LogLens Studio to the application menu, with its icon:

```
tar xzf loglens-<version>-linux-x64.tar.gz
cd loglens-<version>-linux-x64
./install.sh                # for the current user, no root needed
sudo ./install.sh --system  # or for every user, in /usr/local
./install.sh --uninstall    # removes it again (add --system if installed with it)
```

On Windows and macOS, unpack the archive and run the programs from the unpacked folder.

### From the source code

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download). Run LogLens from a clone of this
repository:

```
git clone https://github.com/mpavone/LogLens-Studio.git
cd LogLens-Studio

# Desktop viewer: each file opens in its own tab
dotnet run -c Release --project src/LogLens.Gui -- app.log

# Command line
dotnet run -c Release --project src/LogLens.Cli -- tail -f app.log
```

For repeated use, build once and run the executables directly:

```
dotnet build -c Release
src/LogLens.Gui/bin/Release/net10.0/loglens-studio app.log
src/LogLens.Cli/bin/Release/net10.0/loglens search -n -i timeout app.log
```

If .NET is installed in a private folder (for example `~/.dotnet`), set
`export DOTNET_ROOT="$HOME/.dotnet"` first. On Linux, `assets/linux/install-user.sh` installs a desktop
entry and the icons for a build of your own (see [docs/gui.md](docs/gui.md#icon)).

To build the release archives yourself, and for how releases and the automatic checks work, see
[docs/release.md](docs/release.md).

To make test log files of any size, use the log generator:

```
dotnet run -c Release --project tools/LogGen -- --out app.log --size 1GB --seed 1
```

## Platforms

Windows, Linux and macOS (x64 and arm64). Development and measurements are on Linux. LogLens has also
been tried by hand on Windows, where it works; macOS has not been tried yet. How files are shared with the
program writing them on Windows and macOS is described in [docs/locking.md](docs/locking.md).

## Project status

**Version 1.0.** The phases below are done; editing in LogLens Studio and log format profiles are not
part of 1.0.

| Phase | Content | Status |
|---|---|---|
| 1 | Core engine: indexing, encodings, reading, search, file watching | Done |
| 2 | Command-line tool `loglens` | Done |
| 3 | Desktop viewer LogLens Studio (read-only) | Done |
| 4 | Interactive terminal viewer (TUI) | Done (verified on Linux only) |
| 5 | Formatted view (beautify): JSON, JSON Lines, YAML, XML, CSV grid, expand/collapse | Done |
| 7 | Self-contained executables for Linux, Windows and macOS; Linux installer | Done |

The full design is in [docs/superpowers/specs/2026-12-09-loglens-design.md](docs/superpowers/specs/2026-12-09-loglens-design.md).

## Repository layout

| Folder | Content |
|---|---|
| `src/LogLens.Core` | The engine shared by both front-ends |
| `src/LogLens.Gui` | LogLens Studio (Avalonia) |
| `src/LogLens.Cli` | The `loglens` command-line tool |
| `tests/` | Unit and integration tests (`dotnet test`) |
| `benchmarks/` | Performance benchmarks ([docs/perf/](docs/perf/)) |
| `tools/LogGen` | Generator of realistic test logs |
| `tools/IconGen` | Generator of the application icons |
| `docs/` | User guides, locking details, performance reports |

## License

LogLens is released under the [MIT License](LICENSE). The release archives also contain third-party
software, each part under its own license: see [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).
