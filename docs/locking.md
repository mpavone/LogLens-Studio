# File lock modes

`FileSource` offers four modes (`MLogPad.Core.IO.LockMode`). Share flags are what MLogPad
passes to `File.OpenHandle` (always `FileAccess.Read`).

| Mode | Handle held | FileShare |
|---|---|---|
| `Detached` | No. Each `Read` opens and closes the file; no handle is held between reads. | `ReadWrite \| Delete` (per read) |
| `None` | Yes | `ReadWrite \| Delete` |
| `Write` | Yes | `Read` (others may read, not write) |
| `Exclusive` | Yes | `None` |

`ChangeLockMode` closes the old handle before opening the new one (our own handle would
conflict with the new share mode on Windows). If the new open fails, the previous mode is
reopened and `FileLockException` is thrown. A file deleted while `Detached` reads as length 0.
`LogDocument.ChangeLockMode` refuses (`InvalidOperationException`) once the document is deleted
or a rotation is pending: reopening by path would drop the only handle to the content or switch
to the new file.

A `Detached` read refused because another process holds the file exclusively (sharing/lock
violation) is retried briefly (3 attempts, 10 ms apart), then treated as transient: line and
byte reads return what they could read (nothing is cached from it), indexing pauses, and the
next change check resumes it.

## Behaviour by OS

"Other process" columns describe what a second opener experiences while MLogPad holds the file.

### Linux (observed, .NET 10, ext4/tmpfs, same process as the holder)

| Mode | Other opens for write (`FileShare.ReadWrite`) | Other opens with `FileShare.None` | Other deletes |
|---|---|---|---|
| `Detached` | allowed | allowed | allowed |
| `None` | allowed | **blocked** (IOException) | allowed |
| `Write` | allowed | **blocked** | allowed |
| `Exclusive` | **blocked** | **blocked** (also blocks readers) | allowed |

Why: .NET on Unix emulates `FileShare` with advisory `flock`. A `FileShare.None` open
takes `LOCK_EX`; any other open of a file we hold takes `LOCK_SH` (our `None`/`Write` handles
are read-only, so they hold `LOCK_SH`). Writers that pass `FileShare.ReadWrite` take no lock, so
`Write` mode does NOT stop another writer on Unix; only `Exclusive` (holding `LOCK_EX`) does,
and only against .NET-style cooperating openers. Unlinking is never blocked. Non-.NET
processes (editors, `cat`, loggers) ignore advisory locks entirely, so `LocksAreAdvisory` is
true on every non-Windows OS.

Setting `DOTNET_SYSTEM_IO_DISABLEFILELOCKING=1` disables this emulation: verified on this
machine that then every cell above becomes "allowed" and `Exclusive`/`None` stop blocking
anything (two tests, `Exclusive_BlocksOtherExclusiveOpen` and `UnixNone_BlocksExclusiveOpen`,
fail under that variable by design).

### Windows (expected, unverified on this machine)

Mandatory sharing enforced by the kernel for all processes.

| Mode | Other opens for write | Other opens with `FileShare.None` | Other deletes |
|---|---|---|---|
| `Detached` | allowed between reads (momentary conflict only while a read is in flight) | allowed between reads | allowed between reads |
| `None` | allowed | blocked (sharing violation) | allowed (delete-share granted; file disappears when closed) |
| `Write` | blocked | blocked | blocked (no `FileShare.Delete`) |
| `Exclusive` | blocked | blocked | blocked |

Reasoning: Windows checks each open's requested access against the share flags of existing
handles, and delete requires `FileShare.Delete` on all handles. Also, a writer already open
without sharing for readers makes `ChangeLockMode(Exclusive)` fail (covered by a Windows-only test).

### macOS (expected, unverified on this machine)

Same .NET `flock` emulation as Linux, so expected to match the Linux table. Not observed here.
