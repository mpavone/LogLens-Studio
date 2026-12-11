# Read modes: LogLens never locks files

Product owner decision (2026-12-10): LogLens never locks a file. While a file is open in
LogLens (GUI or CLI), other programs can always write to it, rename it and delete it. The
former `Write` and `Exclusive` lock modes are removed everywhere (Core, CLI, GUI), and a
dirty (edited) document does not lock its file either.

`FileSource` offers two **read modes** (`LogLens.Core.IO.LockMode`; the enum keeps its name).
Both open with `FileAccess.Read` and `FileShare.ReadWrite | FileShare.Delete`:

| Mode | Handle held | Where it is chosen |
|---|---|---|
| `None` (default) | Yes, for the whole time the file is open. | Default everywhere. |
| `Detached` | No. Each `Read` opens and closes the file; no handle is held between reads. | Advanced option: setting `defaultLockMode: "detached"` (GUI), `--lock detached` (CLI). |

The GUI offers no lock selector. Its status bar shows the read mode only when it is
`Detached`, and shows "Modified by another program" for about 5 seconds whenever another
program changes the opened file (growth or rewrite; each change restarts the 5 seconds).
Rotation, truncation/replacement and deletion keep their own notifications. A settings file
that still names a removed mode (`"write"`, `"exclusive"`) is reset to `"none"` with the usual
"invalid settings" status message; the CLI rejects `--lock write|exclusive` as an invalid
option (exit code 2).

## Switching modes

`ChangeLockMode` switches between `None` and `Detached` (any other value:
`ArgumentOutOfRangeException`). On any failure the previous mode and handle are kept:

- to `Detached`: the path is checked first (missing → `FileNotFoundException`, a directory →
  `PathIsDirectoryException`), so the handle to a file deleted meanwhile is never closed (it
  would lose the content); then the handle is closed.
- to `None`: there is no handle yet; the open either succeeds or changes nothing. Another
  process holding the file exclusively → `FileLockException`; access denied →
  `UnauthorizedAccessException`.

`LogDocument.ChangeLockMode` refuses (`InvalidOperationException`) once the document is deleted
or a rotation is pending: reopening by path would drop the only handle to the content or switch
to the new file. It waits for a running change check and refuses after `Dispose` (checked under
the lock `Dispose` takes, so no handle is ever reopened after it).

A `Detached` read refused because another process holds the file exclusively (sharing/lock
violation) is retried briefly (3 attempts, 10 ms apart), then treated as transient: line and
byte reads return what they could read (nothing is cached from it), indexing pauses, and the
next change check resumes it. A file deleted while `Detached` reads as length 0.

## What other programs can do, by OS

"Other" columns describe what a second opener experiences while LogLens has the file open.

### Linux (observed, .NET 10, ext4/tmpfs)

| Mode | Other writes | Other renames / deletes | Other opens with `FileShare.None` (.NET) |
|---|---|---|---|
| `None` | allowed | allowed | **refused** (IOException) |
| `Detached` | allowed | allowed | allowed |

Why the one refusal: .NET on Unix emulates `FileShare` with advisory `flock`. Any .NET open
of a file takes `LOCK_SH` unless it is opened with `FileShare.None`, which takes `LOCK_EX`. Our
`None` handle therefore holds `LOCK_SH`, and another .NET program's `FileShare.None` open
(`LOCK_EX`) fails. Writers that pass `FileShare.ReadWrite`, and all non-.NET programs
(editors, `cat`, loggers, `logrotate`), are never affected: advisory locks bind only programs
that ask for them, and unlinking/renaming is never blocked. `Detached` holds nothing between
reads, so it avoids even this case (covered by `UnixNone_BlocksExclusiveOpen` and
`Detached_AllowsExclusiveOpenByOthers`).

Setting `DOTNET_SYSTEM_IO_DISABLEFILELOCKING=1` disables the emulation: then `None` no longer
refuses anything either (the test `UnixNone_BlocksExclusiveOpen` fails under that variable by
design).

### Windows (expected, unverified on this machine)

Sharing is enforced by the kernel for all processes.

| Mode | Other writes | Other renames / deletes | Other opens with `FileShare.None` |
|---|---|---|---|
| `None` | allowed | allowed (delete-share granted; a deleted file disappears when LogLens closes it) | refused (sharing violation) |
| `Detached` | allowed between reads (momentary conflict only while a read is in flight) | allowed between reads | allowed between reads |

A program that needs the file exclusively (for example a logger that rotates by reopening
without sharing) should be paired with `Detached`.

### macOS (expected, unverified on this machine)

Same .NET `flock` emulation as Linux, so expected to match the Linux table. Not observed here.
