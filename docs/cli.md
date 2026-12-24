# loglens: command-line guide

`loglens` reads log files of any size (several GB included) from the command line without loading
them into memory: it prints line ranges, the start or end of a file, follows a growing file (`tail -f`),
searches (literal or regular expression), reports file statistics and prints or shows JSON, JSON Lines, YAML,
XML, CSV and TSV files formatted. It is **read-only**: it never
writes to the files it reads.

Who it is for: developers analysing logs locally, support staff receiving log files from customers,
and system administrators working on a server over SSH.

All examples below were run against files made by the project's log generator (`tools/LogGen`);
outputs are real, long ones are trimmed (`…`). To reproduce them:

```
dotnet run -c Release --project tools/LogGen -- --out app.log --size 10MB --seed 1
mkdir logs
dotnet run -c Release --project tools/LogGen -- --out logs/app-1.log --size 1MB --seed 2
dotnet run -c Release --project tools/LogGen -- --out logs/app-2.log --size 1MB --seed 3 --line-endings crlf
dotnet run -c Release --project tools/LogGen -- --out logs/app-utf16.log --size 1MB --seed 4 --encoding utf16le
```

## Install and run

The [release archives](https://github.com/mpavone/LogLens-Studio/releases) contain a self-contained
`loglens` for Linux x64, Windows x64 and macOS; no .NET install is needed (see "Getting started" in the
[README](../README.md#getting-started) for the Linux installer). From a clone of the repository, with the .NET 10
SDK:

```
dotnet run --project src/LogLens.Cli -- <command> [arguments] [options]
```

Everything after `--` goes to `loglens`. For example:

```
$ dotnet run --project src/LogLens.Cli -- head -n 1 app.log
2026-12-09 00:00:00,002 [24] INFO Contoso.Web.RequestLogger - Request 51180 GET /api/orders/91958 completed with 200 in 815 ms
```

`dotnet run` builds first, which costs a few seconds per call. For repeated use, build once and run the
`loglens` executable directly (a Release build is faster on large files):

```
dotnet build -c Release src/LogLens.Cli
src/LogLens.Cli/bin/Release/net10.0/loglens head -n 1 app.log
```

If .NET was installed in a private folder (for example `~/.dotnet`, not a system location), the
executable stops with `You must install .NET to run this application ... .NET location: Not found`.
Tell it where the runtime is:

```
export DOTNET_ROOT="$HOME/.dotnet"
```

In the rest of this guide, `loglens` stands for either form.

```
$ loglens --help
Description:
  loglens - read-only command-line access to large log files.
  loglens <file> is the same as loglens view <file>.

Usage:
  loglens [command] [options]

Options:
  --lock <detached|none>  Read mode: none (keep the file open) or detached (open it for each read). Neither locks the file. [default: none]
  --encoding <encoding>   Force the text encoding (Encoding.GetEncoding name or code page); UTF-32, UTF-7 and non-ASCII-compatible encodings are rejected.
  -?, -h, --help          Show help and usage information
  --version               Show version information

Commands:
  lines <file> <ranges>    Print selected lines of a file.
  view <file>              View a file in the interactive viewer (prints it when output is not a terminal).
  head <file>              Print the first lines of a file.
  tail <file>              Print the last lines of a file.
  search <pattern> <file>  Print the lines of files (or standard input) that match a pattern.
  stats <file>             Print statistics (size, lines, encoding, line endings, longest line) of files.
  format <file>            Print a JSON, JSON Lines, YAML, XML, CSV or TSV file formatted. Exit 3 when the input has format errors (the output is still produced).
```

`loglens <command> --help` describes each command. A mistake on the command line prints the problem
and where to look (exit code 2):

```
$ loglens head
Required argument missing for command: 'head'.
Run 'loglens head --help' for usage.
```

## Output

- Lines are printed whole (no length limit), decoded from the file's encoding and written as UTF-8,
  each ending with a single `\n`, whatever the file's line endings (CRLF files print as LF).
- Line numbers are 1-based, as in editors and `grep -n`.
- Errors go to standard error as `loglens: <file>: <message>`.
- When the reader of the output goes away (`loglens ... | head -1`), `loglens` notices at its next
  write and stops quietly with exit code 0, without reading further files. Output is written in
  64 KiB blocks, so the next write comes soon when there is a lot of output; a `search` with only a few
  matches still scans to the end before it writes. `tail -f` notices with the next appended line.
  With a 1 GiB file: `loglens search Timeout big.log | head -1` ends in 0.38 s (most of it indexing),
  `cat big.log | loglens search Timeout | head -1` in 0.1 s.

## Commands

### lines: print line ranges

```
loglens lines <file> [<range>...]
```

A range is `N` (one line), `N-M` (inclusive) or `N-` (to the end). Several ranges are printed in the
order given. Without a range the whole file is printed.

```
$ loglens lines app.log 10-12 100
2026-12-09 00:00:00,009 [14] ERROR Contoso.Billing.PaymentGateway - Message 667600 moved to dead-letter queue after 5 attempts
System.NullReferenceException: Object reference not set to an instance of an object.
   at Contoso.Messaging.QueuePublisher.SaveChanges(String key, CancellationToken ct) in /src/Contoso/Messaging/QueuePublisher.cs:line 807
   at Contoso.Orders.OrderRepository.Dispatch(String key, CancellationToken ct) in /src/Contoso/Orders/OrderRepository.cs:line 694

$ loglens lines app.log 91271-
2026-12-09 00:01:09,077 [25] DEBUG Contoso.Orders.OrderService - Cache miss for key order:398906 (size 179 bytes)
2026-12-09 00:01:09,078 [17] INFO Contoso.Billing.PaymentGateway - User user1673 logged in from 10.0.17.143
LOGLENS-LOGGEN END OF LOG seed=1
```

Lines beyond the end of the file are simply not printed (exit code 0). An invalid range is an error:

```
$ loglens lines app.log 5-3
loglens: invalid line range '5-3' (expected N, N-M or N-)
```

### view, or just a file name: the terminal viewer

```
loglens view [-N] [-P] <file>
loglens <file>
```

On a terminal (standard input and standard output are both terminals) this opens the **interactive
viewer**, modelled on `less`: it shows a screenful of the file at once, whatever its size, and indexes
the rest in the background, so you can scroll, jump, search and filter while it indexes. Like the other
commands it never locks the file, and it never writes to it. `q` or `Esc` leaves it and restores the
terminal (so do SIGTERM and SIGHUP, for example when an SSH connection drops); the exit code is 0, or 2
when the file cannot be opened (the same message as `lines`, printed before the screen starts).

When output is **not** a terminal (a pipe or a file) or standard input is not one, `view` prints the whole
file, like `lines <file>`; so does `LOGLENS_NO_TUI=1`, an escape hatch for terminals the viewer does not
work well in. Over SSH, ask for a terminal with `ssh -t host loglens view big.log`: a command given to
`ssh host …` runs without a TTY, so without `-t` the file is printed instead. A sub-command name wins over a
file of the same name: use `loglens view lines` for a file called `lines`.

```
$ loglens app.log | wc -l
91273
$ loglens view app.log | tail -n 1
LOGLENS-LOGGEN END OF LOG seed=1
$ LOGLENS_NO_TUI=1 loglens app.log | head -n 1
2026-12-09 00:00:00,002 [24] INFO Contoso.Web.RequestLogger - Request 51180 GET /api/orders/91958 completed with 200 in 815 ms
```

Options of `view` (global options work too, `loglens --lock detached app.log`):

| Option | Effect |
|---|---|
| `-N`, `--line-numbers` | Show line numbers in a left column (the `#` key switches them on and off). |
| `-P`, `--pretty` | Open directly in the formatted view (see "Formatted view" below). On a file with no detected format the plain view opens with the notice `No format detected`. When the output is not a terminal, `view -P` prints the file as `view` does and ignores `-P`. |
| `--lock <detached\|none>` | Read mode, as for the other commands (see "Read modes" below). |
| `--encoding <name>` | Force the text encoding (see "Encodings" below). |

The screen has the lines of the file and, on the last row, a status line: file name, position
(`line N / M (P%)`), the indexing progress while the file is being indexed, `FOLLOW`, `[Detached]`,
`file deleted` and a notice such as `Pattern not found` or `search hit BOTTOM, continuing at TOP`. When the
terminal is too narrow for all of it (an 80-column window often is), the notice and the modes (`FOLLOW`,
the filter, indexing, `[Detached]`, `file deleted`) are kept first, then the position, and the file name is
shortened in the middle with `…`. While a file is indexed, the log rows are redrawn only when they change
and the status line at most about 4 times a second, which keeps the traffic low over SSH. Press
`h` for the key list. Long lines are cut at the right edge (`Left` / `Right` scroll sideways); control
characters are shown as visible symbols, tabs are expanded to 8 columns, and at most the first 64 KiB of a
line are read, so a file with a line of many MB and no line break does not slow the viewer down.

#### Keys

| Key | Action |
|---|---|
| `j`, `Down`, `Enter` / `k`, `Up` | One line down / up |
| `f`, `PgDn`, `Space` / `b`, `PgUp` | One page down / up |
| `d` / `u` | Half a page down / up |
| `g`, `Home` / `G`, `End` | Start / end of the file |
| `:` *N* `Enter`, or *N* `g` | Go to line *N* (waits for the index if the line is not indexed yet; Ctrl+C cancels) |
| `Left` / `Right` | Scroll sideways by half a screen |
| `/` *text* / `?` *text* | Search forward / backward from the screen |
| `n` / `N` | Next / previous match |
| `&` *text* | Filter: show only the matching lines, with their line numbers; `&` and `Enter` on an empty text leaves the filter |
| `L` | Find all: a full-screen list of the matching lines of the current search (`Enter` goes to a line, `q` or `Esc` closes the list) |
| `F` | Follow the end of the file, like `tail -f` (any key stops it) |
| `#` | Line numbers on / off |
| `P` | Formatted view on / off (JSON, JSON Lines, XML, YAML; on CSV and TSV the column view). Keeps your place. See "Formatted view" below |
| `J` | Format line: the JSON or XML payload of the top line (or of the current match line, when it is on the screen) in a full-screen pane |
| `E` | Formatted view: go to the next format error |
| `r` | Formatted view: rebuild after the source changed |
| `-`  `+` | Collapse / expand the node at the top (formatted view) |
| `z 1-9`  `z 0` | Collapse to level / expand all |
| `Ctrl+C` | Stop a running search (or a go-to waiting for the index or for formatting); it never quits the viewer |
| Mouse wheel | Scroll 3 lines |
| `h`, `F1` | Help (any key closes it) |
| `q`, `Esc` | Quit |

In the search prompts (`/`, `?`, `&`): `Ctrl+R` switches regular expressions on or off, `Ctrl+E` exact case,
`Ctrl+W` whole word; the prompt shows the active flags. By default a search is literal and ignores case
unless the text has an upper-case letter ("smart case", like `less -i`). `Esc` or `Ctrl+C` (or
`Backspace` on an empty text) closes the prompt without running it.

- **`G` and `F` on a file that is still being indexed** show the real last lines at once (the rows are read
  from the end of the file); the status line shows `line ? / ?` with the position by bytes until the index
  reaches the screen. Scrolling up from there works without waiting.
- **The filter and Find all are one result set**: the lines of one search feed both the `&` view and the `L`
  list, up to 1,000,000 lines. With a filter and `F` (follow), new matching lines are added as the file
  grows, like `tail -f | grep`; if the file is truncated or rotated, the filter is run again on the new file.
- **A file that changes**: appended lines appear (follow keeps the end in view), a truncated or rotated
  file is reloaded with a notice in the status line, and a deleted file is shown as deleted.
- **Selecting text**: the viewer has no selection of its own. Hold `Shift` while dragging with the mouse
  (in most terminals) to select with the terminal's own selection and copy as usual.
- **Colours** follow the terminal's default foreground and background. The status line is in reverse
  video, the current match in reverse video and the other matches on the screen underlined, so a 16-colour
  terminal is enough. Only the formatted view and the format line add syntax colours (see below).

#### Formatted view

`P` (or `-P` / `--pretty` on the command line) shows the file formatted, whatever its size: the viewer
detects the format from the file name and content, formats it in the background into a private temporary
copy (a JSON file of many GB shows its first formatted screen at once and the status line shows
`Formatting N%`), and everything else (scrolling, search, go to line, filter, Find all, follow) works on the
formatted text. `P` again returns to the source. The line at the top stays at the top: it is mapped between
the two views (for JSON Lines, the record is kept; for CSV, the record), and search and filter text are kept
for each view. A complete JSON or XML copy is kept while the viewer runs (so toggling back and forth
does not format again; a JSON Lines file is formatted again each time) and deleted when it ends;
`formattedView.maxTempGiB` (below) limits its size.

| Format | In the formatted view |
|---|---|
| JSON | Indented (2 or 4 spaces) and coloured. There is no follow: when the source changes the status line shows `Source changed — reformat` and `r` rebuilds the view. |
| JSON Lines | One indented block per record. The gutter (`#`) shows the source line number on the first line of a record and a thin `│` on the continuation lines; the status shows `record N / M`; go to line *N* goes to *source* line N (while the formatter has not reached it yet the status shows `Waiting for formatting… (Ctrl+C to cancel)`); the filter keeps whole records; Find all gives one entry per matching record; follow works. A line that is not valid JSON is shown unchanged after a `⚠` error line. |
| XML | As JSON: indented and coloured; no follow, `Source changed — reformat`, `r`. |
| YAML | Not reformatted: the file stays as it is, with colours and a background syntax check (the status shows `Checking YAML N%`, then `YAML errors (N)`). |
| CSV, TSV | The **column view**, see below. |

Format errors (JSON, JSON Lines, XML) are marked in the text and counted in the status line
(`Format errors (N)`); `E` goes to the next one (`Format error at line N`, or `No format errors`). If the
formatting cannot finish (for example not enough free disk space for the copy) the status line says
`Formatted view incomplete: …` and what was formatted so far is shown.

**Collapse and expand (formatted view).** In the formatted view of JSON, JSON Lines and XML, and in the YAML view
(not the column view, not the plain view), nodes can be collapsed. A line that opens a node shows `▾` (expanded) or
`▸` (collapsed) in front of it.

- `-` collapses the node the top line belongs to (the line itself when it opens one) and puts its opening line at the
  top; `+` expands the top line when it is collapsed.
- `z` then a digit `1`-`9` collapses to that level; `z` `0` expands all. Level 1 shows only the top level (in JSON
  Lines, one line per record); level 2 shows the second level as well, and so on.
- A collapsed line ends with a summary: `"items": [ … 1,204 items ],` for an array, `{ … 3 keys }` for an object,
  `<order id="42"> … </order>` for XML, `key: … (12 lines)` for YAML; `… 42%` while the end of a very large node
  is still being found. The summary is not part of the text: it is not searched.
- Search (`n`, `N`), go to line, `E` (next format error) and `Enter` in the Find all list (`L`) open the collapsed
  nodes that contain the target. The filter (`&`) and folding do not mix: with the filter on, `-` `+` and `z` show
  `Folding is not available while the filter is on`; leaving the filter brings the folding back.
- Hidden lines leave a gap in the line numbers. The folding is reset when the formatted copy is rebuilt (`r`, a
  JSON Lines restart) or when a YAML file is reloaded or rotated.
- It needs `formattedView.enabled` (below): with `false` the keys do nothing.

**Column view (CSV, TSV).** The file is shown as a table with a header row, columns aligned and cut with
`…` at 40 characters (never wrapped), and the status line shows `row N / M`. A record with line breaks inside
a quoted cell is one row; the line breaks show as `↵`. `Left` / `Right` scroll by whole columns, `/` `?`
`n` `N` search the cells, `:` or *N* `g` goes to row *N*, `F` follows, `P` returns to the source. The
delimiter is detected (`,` `;` tab `|`). `&` shows `Filter is not available in the column view`, and `J` is
ignored. While following, a last record that has no end yet is held back until it is complete.

**Format line (`J`).** On any line of any file, `J` looks for a JSON or XML document inside the line
(the longest one that parses, in the first 16 MiB of the line), for example `… payload {"id":1,…} done`,
and shows it formatted and coloured in a full-screen pane titled `Line N — JSON` (or `XML`). In the
formatted JSON Lines view the title shows the record's source line. `q` or `Esc` closes the pane; the
scroll keys (`j` `k` `f` `b` `d` `u` `g` `G`, arrows, `Left` / `Right`) work in it. When the line has no
payload the status line shows `No JSON or XML found on this line`.

**Colours.** The formatted view and the format line are coloured token by token (keys, strings, numbers,
literals, element and attribute names, comments, errors), only on the lines on the screen. With a terminal
that supports true colour (`COLORTERM=truecolor` or `24bit`) the viewer uses the Studio's dark-theme
colours; otherwise the 16 ANSI colours. There are no colours on a monochrome terminal or when the
`NO_COLOR` environment variable is set (to any non-empty value). The plain view is never coloured.

**Settings.** The `formattedView` section of `settings.json` is shared with LogLens Studio:

```
{ "formattedView": { "enabled": true, "indent": 2, "maxTempGiB": 0 } }
```

| Key | Meaning |
|---|---|
| `enabled` | Default `true`. With `false` the feature is off in the viewer: nothing is detected, `P`, `J` and `-P` show `Formatted view is off (settings: formattedView.enabled)` and the help screen does not list them. `loglens format` ignores it. |
| `indent` | `2` (default) or `4` spaces per level (any other value gives 2). |
| `maxTempGiB` | Most GiB the temporary formatted copy may take; `0` (default) means only the free disk space limits it. |

`settings.json` is in the per-user configuration folder: `%APPDATA%\LogLens` on Windows,
`~/Library/Application Support/LogLens` on macOS, and `$XDG_CONFIG_HOME/loglens` (or `~/.config/loglens`
when `XDG_CONFIG_HOME` is not set) on Linux. A missing or unreadable file gives the defaults.

#### Manual checks

The viewer is tested with a headless terminal and with a pseudo-terminal on Linux (a start-up and exit smoke
test: `q`, Ctrl+C, SIGTERM and SIGHUP restore the terminal). These have **not** been done yet; please check
and report:

- A real SSH session (`ssh -t host loglens view big.log`), including closing the connection while the viewer
  runs (the remote process must end and leave no terminal in a bad state).
- `TERM=xterm-256color` in a real terminal emulator, and a 16-colour terminal (`TERM=xterm`, or the Linux
  console).
- PuTTY, Windows Terminal, macOS Terminal (macOS has not been tried).
- Resizing the window while it runs, including very small sizes: the screen redraws and the status line
  stays in place.
- Shift+drag selection and copy in each terminal above.
- Wide, combining and right-to-left characters on the terminal's own font.

### head and tail: first or last lines

```
loglens head <file> [-n N]
loglens tail <file> [-n N] [-f]
```

`-n` / `--lines` is the number of lines (default 10; `0` prints nothing). `head` starts printing at
once, without waiting for the file to be indexed, so it is instant even on multi-GB files.

```
$ loglens head -n 3 app.log
2026-12-09 00:00:00,002 [24] INFO Contoso.Web.RequestLogger - Request 51180 GET /api/orders/91958 completed with 200 in 815 ms
2026-12-09 00:00:00,002 [28] INFO Contoso.Billing.InvoiceGenerator - User user3567 logged in from 10.0.11.83
2026-12-09 00:00:00,004 [28] DEBUG Contoso.Web.RequestLogger - Cache hit for key order:836638 (size 2097 bytes)

$ loglens tail -n 2 app.log
2026-12-09 00:01:09,078 [17] INFO Contoso.Billing.PaymentGateway - User user1673 logged in from 10.0.17.143
LOGLENS-LOGGEN END OF LOG seed=1
```

#### tail -f: follow a growing file

`tail -f` (`--follow`) prints the last N lines, then every new line as it is written, until you press
Ctrl+C (exit code 0). The file is checked about twice a second.

- **Partial lines**: a line is printed once its line break is written. A last line without a line
  break is printed once it has not changed for about a second.
- **Truncation** (the file is emptied or rewritten shorter): `loglens: <file>: file truncated` on
  standard error, then the file is printed again from its new start.
- **Rotation** (the file is renamed, e.g. to `app.log.1`, and a new `app.log` is created): the rest
  of the old file is printed to its end, then `loglens: <file>: file rotated; following new file`
  on standard error, then the new file from its start.
- **Detached mode limitation**: with `--lock detached` no handle to the file is kept, so lines
  written to the old file just before a rotation (since the last check) can be lost. Use the default
  `--lock none` for `tail -f`.

Example: while `loglens tail -f -n 1 svc.log` ran, another shell appended `line 3`, truncated the file
and wrote `after truncate 1`, appended a last line, renamed the file to `svc.log.1`, created a new
`svc.log` with one line and appended another; then Ctrl+C:

```
$ printf 'line 1\nline 2\n' > svc.log
$ loglens tail -f -n 1 svc.log
line 2
line 3
loglens: svc.log: file truncated
after truncate 1
last line of old file
loglens: svc.log: file rotated; following new file
new file line 1
new file line 2
^C
$ echo $?
0
```

(The `loglens:` notices are on standard error, so `> file` captures only the log lines.)

### search: lines matching a pattern

```
loglens search <pattern> [<file>...] [options]
```

The pattern comes first, as with `grep`, then any number of files or globs. Without a file (or with
`-`) it reads standard input.

| Option | Meaning |
|---|---|
| `-E`, `--regex` | The pattern is a .NET regular expression (default: literal text). |
| `-i`, `--ignore-case` | Ignore case. |
| `-w`, `--word` | Match whole words only. |
| `-c`, `--count` | Print only the number of matching lines. |
| `-m N`, `--max N` | Stop after N matching lines (per file). |
| `-C N`, `--context N` | Also print N lines before and after each match. |
| `-n`, `--line-numbers` | Prefix lines with their line number. |
| `--non-backtracking` | Use the non-backtracking regex engine: linear time on any input, but no lookarounds or backreferences. |

Output format, as `grep`: with `-n`, matching lines are `N:text` and context lines `N-text`; groups
of lines that are not adjacent are separated by `--`. With several files, each line starts with the
file name (`name:` for matches, `name-` for context). A file is searched in parallel; matches are
printed in file order.

```
$ loglens search -n -m 3 Timeout app.log
170:2026-12-09 00:00:00,142 [18] ERROR Contoso.Data.SqlExecutor - Timeout after 1318 ms calling payment-service for order 72356
171:System.TimeoutException: The operation has timed out.
279:2026-12-09 00:00:00,210 [24] ERROR Contoso.Web.AuthMiddleware - Timeout after 15426 ms calling payment-service for order 449466

$ loglens search -c Timeout app.log
1590

$ loglens search -i -m 2 "TIMEOUT AFTER" app.log
2026-12-09 00:00:00,142 [18] ERROR Contoso.Data.SqlExecutor - Timeout after 1318 ms calling payment-service for order 72356
2026-12-09 00:00:00,210 [24] ERROR Contoso.Web.AuthMiddleware - Timeout after 15426 ms calling payment-service for order 449466

$ loglens search -n -C 1 -m 1 Timeout app.log
169-2026-12-09 00:00:00,142 [15] INFO Contoso.Cache.RedisCache - Processed batch 187313 with 43 items
170:2026-12-09 00:00:00,142 [18] ERROR Contoso.Data.SqlExecutor - Timeout after 1318 ms calling payment-service for order 72356
171-System.TimeoutException: The operation has timed out.

$ loglens search -n -m 3 -E 'Slow query: 49[0-9]{2} ms' app.log
1303:2026-12-09 00:00:01,004 [23] WARN Contoso.Orders.OrderRepository - Slow query: 4952 ms for customer 271227
1310:2026-12-09 00:00:01,011 [5] WARN Contoso.Data.SqlExecutor - Slow query: 4941 ms for customer 704715
1726:2026-12-09 00:00:01,288 [17] WARN Contoso.Billing.InvoiceGenerator - Slow query: 4931 ms for customer 240794

$ loglens search -c -E --non-backtracking 'ERROR.*(Timeout|dead-letter)' app.log
1641

$ loglens search -w -c user42 app.log
4
```

No match gives exit code 1 and no output:

```
$ loglens search nothing-like-this app.log
$ echo $?
1
```

An invalid regular expression is an error (exit code 2):

```
$ loglens search -E '(' app.log
loglens: Invalid regular expression: Invalid pattern '(' at offset 1. Not enough )'s.
```

#### Several files and globs

Globs are expanded by `loglens` itself (on every OS, also Windows `cmd`), so quote them to keep the
shell from expanding them first (unquoted works too on Unix shells). Only the file-name part may
contain `*` or `?` (`logs/*.log`, not `*/app.log`); matches are sorted by name. A glob matching
nothing, or whose directory cannot be read, is an error for that argument (the other files are still
searched, exit code 2):

```
$ loglens search -c Timeout 'noperm/*.log' app.log
loglens: noperm/*.log: Permission denied
app.log:1590
```

```
$ loglens search -c Timeout 'logs/*.log' app.log
logs/app-1.log:168
logs/app-2.log:174
logs/app-utf16.log:86
app.log:1590

$ loglens search -m 1 Timeout 'logs/app-?.log'
logs/app-1.log:2026-12-09 00:00:00,187 [28] ERROR Contoso.Data.ConnectionPool - Timeout after 11195 ms calling payment-service for order 418930
logs/app-2.log:2026-12-09 00:00:00,013 [21] ERROR Contoso.Cache.RedisCache - Timeout after 8388 ms calling payment-service for order 18768
```

#### Standard input

With no file, or `-`, `search` reads standard input once, in a stream (no index is built, so it works
on pipes of any length). `-C` keeps only the few lines it needs. With several inputs, standard input is
shown as `(standard input)`.

```
$ loglens lines app.log 1-2000 | loglens search -c ERROR
77

$ cat app.log | loglens search -n -m 2 dead-letter -
10:2026-12-09 00:00:00,009 [14] ERROR Contoso.Billing.PaymentGateway - Message 667600 moved to dead-letter queue after 5 attempts
31:2026-12-09 00:00:00,024 [21] ERROR Contoso.Orders.OrderService - Message 612293 moved to dead-letter queue after 5 attempts
```

With no file and a terminal as standard input, `search` stops with
`loglens: no file given and standard input is not redirected` (exit code 2) instead of waiting for
typed input. Standard input is always decoded as UTF-8 (a UTF-8 or UTF-16 byte-order mark is honoured
and skipped), whatever the console code page or locale; `--encoding` applies to files only.

### format: print a file formatted

```
loglens format <file> [--as json|jsonl|yaml|xml|csv|tsv] [--indent 2|4] [--line N]
```

Prints a JSON, JSON Lines, YAML, XML, CSV or TSV file formatted to standard output. It streams: memory stays
bounded whatever the size of the file (a 1 GiB file needs about 60 MB), and output starts before the input has
been read to the end, so `loglens format big.json | head` works and ends quietly when the reader goes away.
The file is never modified. The `formattedView.enabled` setting does not apply here: it is an explicit
command.

| Option | Effect |
|---|---|
| `--as <format>` | The format: `json`, `jsonl`, `yaml`, `xml`, `csv` or `tsv`. Default: detected from the file name and content; when the content does not show a format (for example a JSON file broken within its first 64 KiB), the file name's extension decides: `.json`, `.jsonl` / `.ndjson`, `.xml`, `.yaml` / `.yml`, `.csv`, `.tsv`, so that its errors are reported with their positions (exit 3). For `csv` the delimiter is the detected one (`,` when the file does not look like CSV). |
| `--indent <2\|4>` | Spaces per indentation level (default 2). |
| `--line <N>` | Instead of the whole file, format the JSON or XML payload found on line *N* (1-based), as `J` does in the viewer. |
| `--lock`, `--encoding` | As for the other commands. |

What is printed:

- **JSON, XML:** indented. **JSON Lines:** each record indented, records separated by a blank line.
- **YAML:** printed unchanged; the file is checked for syntax errors meanwhile.
- **CSV, TSV:** aligned columns (widths from the first 1,000 records).
- **`--line N`:** the payload of that line only.

Exit codes of `format` (see also "Exit codes" below):

| Code | Meaning |
|---|---|
| 0 | Success. |
| 1 | No format detected (a plain text file without `--as` whose extension is none of those above): `No format detected; use --as json\|jsonl\|yaml\|xml\|csv\|tsv`. |
| 2 | The file cannot be opened (the usual open errors), or `--line` is past the end of the file. |
| 3 | The input had format errors, or `--line` found no JSON or XML on the line. The output is still produced and the errors go to standard error with their positions (`JSON error at line N: …` or `XML error at line N: …`; JSON Lines errors are `JSON error at line N: …` too; at most 1,000 are listed for JSON Lines, the rest is counted: `JSON: N more errors not listed`). For CSV or TSV: a record longer than 16 MiB was cut (warning on standard error). For YAML: syntax errors are listed as `YAML error at line N, column M: <message>` (more than the listed ones are counted: `YAML: N more errors not listed`), and a check that could not finish prints `YAML: check stopped: <reason>`; both give exit 3. |

### stats: file statistics

```
loglens stats <file>...
```

Size, line count, encoding, line endings, longest line, the detected format and how long indexing took. Accepts several
files and globs (each block is headed `==> name <==`).

```
$ loglens stats app.log
File: app.log
Size: 10485807 bytes (10.0 MB)
Lines: 91273
Encoding: UTF-8
Line endings: LF
Longest line: 141 bytes (line 37)
Format: Text
Indexing time: 16 ms

$ loglens stats 'logs/*.log'
==> logs/app-1.log <==
File: logs/app-1.log
Size: 1049350 bytes (1.0 MB)
Lines: 9137
Encoding: UTF-8
Line endings: LF
Longest line: 141 bytes (line 140)
Format: Text
Indexing time: 13 ms

==> logs/app-2.log <==
File: logs/app-2.log
Size: 1049544 bytes (1.0 MB)
Lines: 9052
Encoding: UTF-8
Line endings: CRLF
Longest line: 142 bytes (line 102)
Format: Text
Indexing time: 1 ms

==> logs/app-utf16.log <==
File: logs/app-utf16.log
Size: 1050556 bytes (1.0 MB)
Lines: 4559
Encoding: UTF-16 LE
Line endings: LF
Longest line: 282 bytes (line 200)
Format: Text
Indexing time: 1 ms
```

Sizes use 1024-based units. The longest line's length is in bytes and includes its line break; an
empty file shows `Longest line: none`.
Line endings are `LF`, `CRLF`, `none` (no line break at all) or `mixed (N LF, M CRLF)`.
`Format:` is `JSON`, `JSON Lines`, `YAML`, `XML`, `CSV (,)` (with its delimiter), `TSV` or `Text` (a log file or
anything else); it is what `P` and `format` use.

## Exit codes

| Code | Meaning |
|---|---|
| 0 | Success; for `search`, at least one line matched. |
| 1 | `search`: no line matched. `format`: no format detected. |
| 2 | Error (file not found, a directory, permission denied, locked, invalid option, range or pattern, unsupported encoding, output that cannot be written such as a full disk: `loglens: write error: No space left on device`). If any file failed, the exit code is 2 even if other files matched. |
| 3 | `format` only: the input had format errors (the output is still produced), a CSV or TSV record longer than 16 MiB was cut, or `--line` found no JSON or XML on the line. |
| 130 | Cancelled with Ctrl+C (also while waiting for standard input). Exception: `tail -f`, whose normal end is Ctrl+C, exits with 0. A second Ctrl+C ends the process at once. |

```
$ loglens head missing.log
loglens: missing.log: No such file or directory
$ echo $?
2
$ loglens lines logs
loglens: logs: Is a directory
```

Set `LOGLENS_DEBUG=1` to also print the technical details (stack trace) of unexpected errors.

## Read modes (`--lock`)

`loglens` never locks a file: while it reads, other programs can always write, rename and delete it.
Every command that reads files accepts `--lock` (the option keeps its name), which only chooses how the
file is read:

| Mode | Meaning |
|---|---|
| `none` (default) | Keeps the file open while reading; others may read, write, rename and delete it. |
| `detached` | Keeps no file open between reads (each read opens and closes it), so not even a program that wants the file exclusively (e.g. a Windows logger rotating its file) is ever refused because of `loglens`. |

Any other value (including the former `write` and `exclusive`) is an invalid option: exit code 2.
The details, per OS, are in [locking.md](locking.md).

```
$ loglens head -n 1 --lock detached app.log
2026-12-09 00:00:00,002 [24] INFO Contoso.Web.RequestLogger - Request 51180 GET /api/orders/91958 completed with 200 in 815 ms
$ loglens head -n 1 --lock exclusive app.log
Argument 'exclusive' not recognized. Must be one of:
	'detached'
	'none'
Run 'loglens head --help' for usage.
```

When *another* program holds the file exclusively, the command fails with exit code 2:

```
$ loglens head -n 1 app.log
loglens: app.log: File is locked by another process (none)
$ loglens head -n 1 --lock detached app.log
loglens: app.log: File is locked by another process (detached)
```

## Encodings (`--encoding`)

The encoding is detected automatically from the start of the file: a BOM selects UTF-8, UTF-16 LE or
UTF-16 BE; without a BOM, valid UTF-8 is read as UTF-8 and anything else as Windows-1252. The CRLF and
UTF-16 (with BOM) files above needed no option:

```
$ loglens head -n 2 logs/app-utf16.log
2026-12-09 00:00:00,001 [31] WARN Contoso.Data.ConnectionPool - Slow query: 306 ms for customer 355148
2026-12-09 00:00:00,002 [10] INFO Contoso.Scheduler.JobRunner - Request 383433 GET /api/orders/60163 completed with 200 in 10 ms
```

`--encoding <name>` forces one: any .NET encoding name or code page number (`utf-8`, `utf-16`,
`latin1`, `windows-1252`, `1252`, …). Output is always UTF-8. UTF-32, UTF-7 and encodings that are
not ASCII-compatible (for example EBCDIC) are rejected, as are unknown names:

```
$ loglens head -n 1 --encoding latin1 app.log
2026-12-09 00:00:00,002 [24] INFO Contoso.Web.RequestLogger - Request 51180 GET /api/orders/91958 completed with 200 in 815 ms

$ loglens head --encoding utf-32 app.log
loglens: Unsupported encoding 'utf-32'

$ loglens head --encoding nosuch app.log
loglens: Unsupported encoding 'nosuch'
```

## Performance

Measured on a 1 GiB log (warm OS cache, output discarded; details in [perf/phase2.md](perf/phase2.md)):
`lines` of the whole file 0.67 s (1.6 GB/s), a literal `search` printing a few hundred lines
0.26 s (4.1 GB/s), a regex search 0.82 s (1.3 GB/s). `head` does not wait for the index: a whole
`loglens head` process on a 5 GiB file takes about 70–80 ms, nearly all of it .NET start-up (the command
itself prints its first line in under a millisecond). Files are never loaded whole: memory stays small
(the line index takes a few bytes per line).

## Known limitations

- The terminal viewer is only verified on Linux (headless tests and a pseudo-terminal); Windows, macOS and
  real SSH sessions are not (see "Manual checks"). On a very narrow terminal parts of the status line are
  left out (lowest priority first: the file name, then the position), the help screen is not paginated
  (on fewer than 20 rows its end is cut), and a line longer than the viewer reads is shown without a marker
  that it was cut. The viewer starts in about 0.3 s (see [perf/phase4.md](perf/phase4.md)).
- No `filter` command, log profiles (`--profile`, `profiles list`), level or time-range filtering, and
  `stats` shows no time range or counts per level; no colours or highlighting rules. These are not part of
  the first release.
- `tail -f` checks the file by polling (about twice a second); with `--lock detached`, growth just
  before a rotation can be lost (see above).
- Only `search` reads standard input; UTF-16 files without a BOM need `--encoding utf-16` (or `utf-16BE`).
