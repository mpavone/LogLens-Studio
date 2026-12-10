# mlogpad: command-line guide

`mlogpad` reads log files of any size (several GB included) from the command line without loading
them into memory: it prints line ranges, the start or end of a file, follows a growing file (`tail -f`),
searches (literal or regular expression) and reports file statistics. It is **read-only**: it never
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

There is no package yet (self-contained executables come with Phase 7). Until then, run it from a
clone of the repository with the .NET 10 SDK:

```
dotnet run --project src/MLogPad.Cli -- <command> [arguments] [options]
```

Everything after `--` goes to `mlogpad`. For example:

```
$ dotnet run --project src/MLogPad.Cli -- head -n 1 app.log
2026-12-09 00:00:00,002 [24] INFO Contoso.Web.RequestLogger - Request 51180 GET /api/orders/91958 completed with 200 in 815 ms
```

`dotnet run` builds first, which costs a few seconds per call. For repeated use, build once and run the
`mlogpad` executable directly (a Release build is faster on large files):

```
dotnet build -c Release src/MLogPad.Cli
src/MLogPad.Cli/bin/Release/net10.0/mlogpad head -n 1 app.log
```

If .NET was installed in a private folder (for example `~/.dotnet`, not a system location), the
executable stops with `You must install .NET to run this application ... .NET location: Not found`.
Tell it where the runtime is:

```
export DOTNET_ROOT="$HOME/.dotnet"
```

In the rest of this guide, `mlogpad` stands for either form.

```
$ mlogpad --help
Description:
  mlogpad - read-only command-line access to large log files.
  mlogpad <file> is the same as mlogpad view <file>.

Usage:
  mlogpad [command] [options]

Options:
  --lock <detached|exclusive|none|write>  File lock mode: detached, none, write or exclusive. [default: none]
  --encoding <encoding>                   Force the text encoding (Encoding.GetEncoding name or code page); UTF-32, UTF-7 and non-ASCII-compatible encodings are rejected.
  -?, -h, --help                          Show help and usage information
  --version                               Show version information

Commands:
  lines <file> <ranges>    Print selected lines of a file.
  view <file>              View a file (prints it whole until the interactive viewer exists).
  head <file>              Print the first lines of a file.
  tail <file>              Print the last lines of a file.
  search <pattern> <file>  Print the lines of files (or standard input) that match a pattern.
  stats <file>             Print statistics (size, lines, encoding, line endings, longest line) of files.
```

`mlogpad <command> --help` describes each command. A mistake on the command line prints the problem
and where to look (exit code 2):

```
$ mlogpad head
Required argument missing for command: 'head'.
Run 'mlogpad head --help' for usage.
```

## Output

- Lines are printed whole (no length limit), decoded from the file's encoding and written as UTF-8,
  each ending with a single `\n`, whatever the file's line endings (CRLF files print as LF).
- Line numbers are 1-based, as in editors and `grep -n`.
- Errors go to standard error as `mlogpad: <file>: <message>`.
- When the reader of the output goes away (`mlogpad ... | head -1`), `mlogpad` notices at its next
  write and stops quietly with exit code 0, without reading further files. Output is written in
  64 KiB blocks, so the next write comes soon when there is a lot of output; a `search` with only a few
  matches still scans to the end before it writes. `tail -f` notices with the next appended line.
  With a 1 GiB file: `mlogpad search Timeout big.log | head -1` ends in 0.38 s (most of it indexing),
  `cat big.log | mlogpad search Timeout | head -1` in 0.1 s.

## Commands

### lines: print line ranges

```
mlogpad lines <file> [<range>...]
```

A range is `N` (one line), `N-M` (inclusive) or `N-` (to the end). Several ranges are printed in the
order given. Without a range the whole file is printed.

```
$ mlogpad lines app.log 10-12 100
2026-12-09 00:00:00,009 [14] ERROR Contoso.Billing.PaymentGateway - Message 667600 moved to dead-letter queue after 5 attempts
System.NullReferenceException: Object reference not set to an instance of an object.
   at Contoso.Messaging.QueuePublisher.SaveChanges(String key, CancellationToken ct) in /src/Contoso/Messaging/QueuePublisher.cs:line 807
   at Contoso.Orders.OrderRepository.Dispatch(String key, CancellationToken ct) in /src/Contoso/Orders/OrderRepository.cs:line 694

$ mlogpad lines app.log 91271-
2026-12-09 00:01:09,077 [25] DEBUG Contoso.Orders.OrderService - Cache miss for key order:398906 (size 179 bytes)
2026-12-09 00:01:09,078 [17] INFO Contoso.Billing.PaymentGateway - User user1673 logged in from 10.0.17.143
MLOGPAD-LOGGEN END OF LOG seed=1
```

Lines beyond the end of the file are simply not printed (exit code 0). An invalid range is an error:

```
$ mlogpad lines app.log 5-3
mlogpad: invalid line range '5-3' (expected N, N-M or N-)
```

### view, or just a file name

```
mlogpad view <file>
mlogpad <file>
```

Both print the whole file, like `lines <file>`; global options work in both forms
(`mlogpad --lock detached app.log`). (An interactive terminal viewer replaces this in a later phase.)
A sub-command name wins over a file of the same name: use `mlogpad view lines` for a file called
`lines`.

```
$ mlogpad app.log | wc -l
91273
$ mlogpad view app.log | tail -n 1
MLOGPAD-LOGGEN END OF LOG seed=1
```

### head and tail: first or last lines

```
mlogpad head <file> [-n N]
mlogpad tail <file> [-n N] [-f]
```

`-n` / `--lines` is the number of lines (default 10; `0` prints nothing). `head` starts printing at
once, without waiting for the file to be indexed, so it is instant even on multi-GB files.

```
$ mlogpad head -n 3 app.log
2026-12-09 00:00:00,002 [24] INFO Contoso.Web.RequestLogger - Request 51180 GET /api/orders/91958 completed with 200 in 815 ms
2026-12-09 00:00:00,002 [28] INFO Contoso.Billing.InvoiceGenerator - User user3567 logged in from 10.0.11.83
2026-12-09 00:00:00,004 [28] DEBUG Contoso.Web.RequestLogger - Cache hit for key order:836638 (size 2097 bytes)

$ mlogpad tail -n 2 app.log
2026-12-09 00:01:09,078 [17] INFO Contoso.Billing.PaymentGateway - User user1673 logged in from 10.0.17.143
MLOGPAD-LOGGEN END OF LOG seed=1
```

#### tail -f: follow a growing file

`tail -f` (`--follow`) prints the last N lines, then every new line as it is written, until you press
Ctrl+C (exit code 0). The file is checked about twice a second.

- **Partial lines**: a line is printed once its line break is written. A last line without a line
  break is printed once it has not changed for about a second.
- **Truncation** (the file is emptied or rewritten shorter): `mlogpad: <file>: file truncated` on
  standard error, then the file is printed again from its new start.
- **Rotation** (the file is renamed, e.g. to `app.log.1`, and a new `app.log` is created): the rest
  of the old file is printed to its end, then `mlogpad: <file>: file rotated; following new file`
  on standard error, then the new file from its start.
- **Detached mode limitation**: with `--lock detached` no handle to the file is kept, so lines
  written to the old file just before a rotation (since the last check) can be lost. Use the default
  `--lock none` for `tail -f`.

Example: while `mlogpad tail -f -n 1 svc.log` ran, another shell appended `line 3`, truncated the file
and wrote `after truncate 1`, appended a last line, renamed the file to `svc.log.1`, created a new
`svc.log` with one line and appended another; then Ctrl+C:

```
$ printf 'line 1\nline 2\n' > svc.log
$ mlogpad tail -f -n 1 svc.log
line 2
line 3
mlogpad: svc.log: file truncated
after truncate 1
last line of old file
mlogpad: svc.log: file rotated; following new file
new file line 1
new file line 2
^C
$ echo $?
0
```

(The `mlogpad:` notices are on standard error, so `> file` captures only the log lines.)

### search: lines matching a pattern

```
mlogpad search <pattern> [<file>...] [options]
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
$ mlogpad search -n -m 3 Timeout app.log
170:2026-12-09 00:00:00,142 [18] ERROR Contoso.Data.SqlExecutor - Timeout after 1318 ms calling payment-service for order 72356
171:System.TimeoutException: The operation has timed out.
279:2026-12-09 00:00:00,210 [24] ERROR Contoso.Web.AuthMiddleware - Timeout after 15426 ms calling payment-service for order 449466

$ mlogpad search -c Timeout app.log
1590

$ mlogpad search -i -m 2 "TIMEOUT AFTER" app.log
2026-12-09 00:00:00,142 [18] ERROR Contoso.Data.SqlExecutor - Timeout after 1318 ms calling payment-service for order 72356
2026-12-09 00:00:00,210 [24] ERROR Contoso.Web.AuthMiddleware - Timeout after 15426 ms calling payment-service for order 449466

$ mlogpad search -n -C 1 -m 1 Timeout app.log
169-2026-12-09 00:00:00,142 [15] INFO Contoso.Cache.RedisCache - Processed batch 187313 with 43 items
170:2026-12-09 00:00:00,142 [18] ERROR Contoso.Data.SqlExecutor - Timeout after 1318 ms calling payment-service for order 72356
171-System.TimeoutException: The operation has timed out.

$ mlogpad search -n -m 3 -E 'Slow query: 49[0-9]{2} ms' app.log
1303:2026-12-09 00:00:01,004 [23] WARN Contoso.Orders.OrderRepository - Slow query: 4952 ms for customer 271227
1310:2026-12-09 00:00:01,011 [5] WARN Contoso.Data.SqlExecutor - Slow query: 4941 ms for customer 704715
1726:2026-12-09 00:00:01,288 [17] WARN Contoso.Billing.InvoiceGenerator - Slow query: 4931 ms for customer 240794

$ mlogpad search -c -E --non-backtracking 'ERROR.*(Timeout|dead-letter)' app.log
1641

$ mlogpad search -w -c user42 app.log
4
```

No match gives exit code 1 and no output:

```
$ mlogpad search nothing-like-this app.log
$ echo $?
1
```

An invalid regular expression is an error (exit code 2):

```
$ mlogpad search -E '(' app.log
mlogpad: Invalid regular expression: Invalid pattern '(' at offset 1. Not enough )'s.
```

#### Several files and globs

Globs are expanded by `mlogpad` itself (on every OS, also Windows `cmd`), so quote them to keep the
shell from expanding them first (unquoted works too on Unix shells). Only the file-name part may
contain `*` or `?` (`logs/*.log`, not `*/app.log`); matches are sorted by name. A glob matching
nothing, or whose directory cannot be read, is an error for that argument (the other files are still
searched, exit code 2):

```
$ mlogpad search -c Timeout 'noperm/*.log' app.log
mlogpad: noperm/*.log: Permission denied
app.log:1590
```

```
$ mlogpad search -c Timeout 'logs/*.log' app.log
logs/app-1.log:168
logs/app-2.log:174
logs/app-utf16.log:86
app.log:1590

$ mlogpad search -m 1 Timeout 'logs/app-?.log'
logs/app-1.log:2026-12-09 00:00:00,187 [28] ERROR Contoso.Data.ConnectionPool - Timeout after 11195 ms calling payment-service for order 418930
logs/app-2.log:2026-12-09 00:00:00,013 [21] ERROR Contoso.Cache.RedisCache - Timeout after 8388 ms calling payment-service for order 18768
```

#### Standard input

With no file, or `-`, `search` reads standard input once, in a stream (no index is built, so it works
on pipes of any length). `-C` keeps only the few lines it needs. With several inputs, standard input is
shown as `(standard input)`.

```
$ mlogpad lines app.log 1-2000 | mlogpad search -c ERROR
77

$ cat app.log | mlogpad search -n -m 2 dead-letter -
10:2026-12-09 00:00:00,009 [14] ERROR Contoso.Billing.PaymentGateway - Message 667600 moved to dead-letter queue after 5 attempts
31:2026-12-09 00:00:00,024 [21] ERROR Contoso.Orders.OrderService - Message 612293 moved to dead-letter queue after 5 attempts
```

With no file and a terminal as standard input, `search` stops with
`mlogpad: no file given and standard input is not redirected` (exit code 2) instead of waiting for
typed input. Standard input is always decoded as UTF-8 (a UTF-8 or UTF-16 byte-order mark is honoured
and skipped), whatever the console code page or locale; `--encoding` applies to files only.

### stats: file statistics

```
mlogpad stats <file>...
```

Size, line count, encoding, line endings, longest line and how long indexing took. Accepts several
files and globs (each block is headed `==> name <==`).

```
$ mlogpad stats app.log
File: app.log
Size: 10485807 bytes (10.0 MB)
Lines: 91273
Encoding: UTF-8
Line endings: LF
Longest line: 141 bytes (line 37)
Indexing time: 16 ms

$ mlogpad stats 'logs/*.log'
==> logs/app-1.log <==
File: logs/app-1.log
Size: 1049350 bytes (1.0 MB)
Lines: 9137
Encoding: UTF-8
Line endings: LF
Longest line: 141 bytes (line 140)
Indexing time: 13 ms

==> logs/app-2.log <==
File: logs/app-2.log
Size: 1049544 bytes (1.0 MB)
Lines: 9052
Encoding: UTF-8
Line endings: CRLF
Longest line: 142 bytes (line 102)
Indexing time: 1 ms

==> logs/app-utf16.log <==
File: logs/app-utf16.log
Size: 1050556 bytes (1.0 MB)
Lines: 4559
Encoding: UTF-16 LE
Line endings: LF
Longest line: 282 bytes (line 200)
Indexing time: 1 ms
```

Sizes use 1024-based units. The longest line's length is in bytes and includes its line break; an
empty file shows `Longest line: none`.
Line endings are `LF`, `CRLF`, `none` (no line break at all) or `mixed (N LF, M CRLF)`.

## Exit codes

| Code | Meaning |
|---|---|
| 0 | Success; for `search`, at least one line matched. |
| 1 | `search` only: no line matched. |
| 2 | Error (file not found, a directory, permission denied, locked, invalid option, range or pattern, unsupported encoding, output that cannot be written such as a full disk: `mlogpad: write error: No space left on device`). If any file failed, the exit code is 2 even if other files matched. |
| 130 | Cancelled with Ctrl+C (also while waiting for standard input). Exception: `tail -f`, whose normal end is Ctrl+C, exits with 0. A second Ctrl+C ends the process at once. |

```
$ mlogpad head missing.log
mlogpad: missing.log: No such file or directory
$ echo $?
2
$ mlogpad lines logs
mlogpad: logs: Is a directory
```

Set `MLOGPAD_DEBUG=1` to also print the technical details (stack trace) of unexpected errors.

## Lock modes (`--lock`)

Every command that reads files accepts `--lock`, which decides what `mlogpad` lets other programs
do with the file while it reads it:

| Mode | Meaning |
|---|---|
| `none` (default) | Keeps the file open; others may read, write, rename and delete it. |
| `detached` | Keeps no file open between reads (each read opens and closes it), so it never stands in the way of the program writing the log, e.g. on Windows. |
| `write` | Keeps the file open and asks others not to write to it. |
| `exclusive` | Keeps the file open and asks others not to open it at all. |

What "asks" means depends on the OS: Windows enforces it for every program; Linux and macOS locks are
advisory, honoured only by cooperating (.NET) programs; `cat`, editors and most loggers ignore them.
The details, per OS, are in [locking.md](locking.md).

```
$ mlogpad head -n 1 --lock detached app.log
2026-12-09 00:00:00,002 [24] INFO Contoso.Web.RequestLogger - Request 51180 GET /api/orders/91958 completed with 200 in 815 ms
```

When another program holds the file with a conflicting lock, the command fails with exit code 2. Here a
`mlogpad tail -f --lock exclusive app.log` was running in another shell (on Linux, an exclusive lock
also stops `none` readers that use .NET; `detached` is refused too):

```
$ mlogpad head -n 1 --lock exclusive app.log
mlogpad: app.log: File is locked by another process (exclusive)
$ mlogpad head -n 1 app.log
mlogpad: app.log: File is locked by another process (none)
$ mlogpad head -n 1 --lock detached app.log
mlogpad: app.log: File is locked by another process (detached)
```

## Encodings (`--encoding`)

The encoding is detected automatically from the start of the file: a BOM selects UTF-8, UTF-16 LE or
UTF-16 BE; without a BOM, valid UTF-8 is read as UTF-8 and anything else as Windows-1252. The CRLF and
UTF-16 (with BOM) files above needed no option:

```
$ mlogpad head -n 2 logs/app-utf16.log
2026-12-09 00:00:00,001 [31] WARN Contoso.Data.ConnectionPool - Slow query: 306 ms for customer 355148
2026-12-09 00:00:00,002 [10] INFO Contoso.Scheduler.JobRunner - Request 383433 GET /api/orders/60163 completed with 200 in 10 ms
```

`--encoding <name>` forces one: any .NET encoding name or code page number (`utf-8`, `utf-16`,
`latin1`, `windows-1252`, `1252`, …). Output is always UTF-8. UTF-32, UTF-7 and encodings that are
not ASCII-compatible (for example EBCDIC) are rejected, as are unknown names:

```
$ mlogpad head -n 1 --encoding latin1 app.log
2026-12-09 00:00:00,002 [24] INFO Contoso.Web.RequestLogger - Request 51180 GET /api/orders/91958 completed with 200 in 815 ms

$ mlogpad head --encoding utf-32 app.log
mlogpad: Unsupported encoding 'utf-32'

$ mlogpad head --encoding nosuch app.log
mlogpad: Unsupported encoding 'nosuch'
```

## Performance

Measured on a 1 GiB log (warm OS cache, output discarded; details in [perf/phase2.md](perf/phase2.md)):
`lines` of the whole file 0.67 s (1.6 GB/s), a literal `search` printing a few hundred lines
0.26 s (4.1 GB/s), a regex search 0.82 s (1.3 GB/s). `head` does not wait for the index: a whole
`mlogpad head` process on a 5 GiB file takes about 70–80 ms, nearly all of it .NET start-up (the command
itself prints its first line in under a millisecond). Files are never loaded whole: memory stays small
(the line index takes a few bytes per line).

## Known limitations

- No interactive viewer yet: `view` / `mlogpad <file>` print the whole file. The terminal viewer (TUI)
  comes in Phase 4.
- No `filter` command, log profiles (`--profile`, `profiles list`), level or time-range filtering, and
  `stats` shows no time range or counts per level: these come with profiles in Phase 5. So do colours and
  highlighting.
- Not yet packaged as a self-contained executable (Phase 7): a .NET 10 runtime or SDK is needed.
- `tail -f` checks the file by polling (about twice a second); with `--lock detached`, growth just
  before a rotation can be lost (see above).
- Only `search` reads standard input; UTF-16 files without a BOM need `--encoding utf-16` (or `utf-16BE`).
