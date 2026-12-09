# MLogPad Phase 1 — Core (read-only) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Build `MLogPad.Core`, the UI-free engine that opens files of any size with
selectable locking, detects encoding, indexes lines in the background, reads/decodes
lines through a block cache, detects external changes (growth, truncation, rotation),
and searches (literal and regex) fast — plus tests, a synthetic log generator and
benchmarks.

**Architecture:** `FileSource` owns the OS handle (`RandomAccess`, never memory-mapped).
A compact `LineIndex` (varint line lengths + checkpoints) is filled by `LineScanner` on a
background task. `LogDocument` ties them together behind `ITextDocument`, which every
later consumer (CLI, GUI, TUI, search) reads from. `SearchEngine` scans chunks in
parallel and emits hits in file order.

**Tech Stack:** .NET 10 (C#), xUnit v3, System.IO.Hashing (XxHash3), BenchmarkDotNet.

**Spec:** `docs/superpowers/specs/2026-12-09-mlogpad-design.md` (§5, §7.1–7.5, §11–13, §15 phase 1)

## Global Constraints

- Target framework `net10.0`; `global.json` pins SDK `10.0.405` with `rollForward: latestFeature`.
- SDK lives in `$HOME/.dotnet`; `/snap/bin/dotnet` is .NET 8. Every command below assumes
  `export PATH="$HOME/.dotnet:$PATH"` was run in the shell.
- `Nullable` enabled, `TreatWarningsAsErrors` true, `ImplicitUsings` enabled.
- `MLogPad.Core` has no UI dependencies. Allowed packages: `System.IO.Hashing` only.
- All byte offsets and line numbers are `long` (0-based).
- Never memory-map files; read with `RandomAccess.Read(SafeFileHandle, Span<byte>, long)`.
- Never load a whole file: memory for a read-only document ≤ 64 MB cache + ≤ 4 bytes/line index.
- Long operations never block the caller's thread: async, cancellable, with progress.
- Lock modes: `Detached` = no handle held, each `Read` opens with `FileShare.ReadWrite | FileShare.Delete`
  and closes; `None` = handle held, `FileShare.ReadWrite | FileShare.Delete`; `Write` = `FileShare.Read`;
  `Exclusive` = `FileShare.None`.
- Defaults: poll interval 500 ms; fingerprint sample 4096 bytes; block size 65,536 bytes;
  cache budget 64 MiB; display line cap 65,536 bytes; encoding fallback code page 1252.
- Performance targets (warm cache, local NVMe): first line readable ≤ 200 ms after open;
  indexing ≥ 1 GB/s; literal case-sensitive search ≥ 1 GB/s; simple regex ≥ 200 MB/s.
- Anti-goal: anything slow on multi-GB files is a failure, not a trade-off.

## Review Focus

1. **A writer appends while the index is being built** → index stays a consistent prefix,
   no line is split or duplicated, later scans pick up the rest (Task 9 test `Append_DuringIndexing_IndexStaysConsistent`).
2. **CR/LF or a UTF-16 newline split across a scan-buffer boundary** → counted once, CRLF
   recognized (Task 5 tests with `bufferSize: 3` / `bufferSize: 5`).
3. **File truncated while lines are being read** → reads return fewer bytes, no exception
   escapes `GetLine`; a `Reloaded` change follows (Task 7 `GetLine_AfterTruncation_DoesNotThrow`, Task 9).
4. **Line longer than a cache block and than the 64 KB display cap, cut in the middle of
   a multi-byte character** → text ends on a whole code point, `IsTruncated` true (Task 7).
5. **File without trailing newline that then grows** → line count unchanged, last line's
   text updated (stale cached block invalidated) (Task 9 `Append_ToUnterminatedLastLine_ExtendsIt`).

---

## File Structure

```
global.json
Directory.Build.props
.gitignore
MLogPad.slnx
docs/locking.md                                  (Task 2: observed lock semantics per OS)
docs/perf/phase1.md                              (Task 12: benchmark results)
src/MLogPad.Core/MLogPad.Core.csproj
src/MLogPad.Core/IO/IByteSource.cs               byte-level read abstraction
src/MLogPad.Core/IO/ByteArraySource.cs           in-memory IByteSource (tests, stdin later)
src/MLogPad.Core/IO/LockMode.cs
src/MLogPad.Core/IO/FileSource.cs                handle, lock modes, reopen
src/MLogPad.Core/IO/FileLockException.cs
src/MLogPad.Core/IO/BlockCache.cs                LRU block cache over IByteSource
src/MLogPad.Core/IO/FileFingerprint.cs
src/MLogPad.Core/IO/FileChangeMonitor.cs         Poll() → FileChange?
src/MLogPad.Core/Text/DetectedEncoding.cs
src/MLogPad.Core/Text/EncodingDetector.cs
src/MLogPad.Core/Text/LineEnding.cs
src/MLogPad.Core/Text/LineIndex.cs               compact line-start storage
src/MLogPad.Core/Text/LineScanner.cs             fills LineIndex from bytes
src/MLogPad.Core/Documents/ITextDocument.cs
src/MLogPad.Core/Documents/LineText.cs
src/MLogPad.Core/Documents/LogDocument.cs
src/MLogPad.Core/Documents/LogDocumentOptions.cs
src/MLogPad.Core/Documents/DocumentChangedEventArgs.cs
src/MLogPad.Core/Search/SearchQuery.cs
src/MLogPad.Core/Search/SearchHit.cs
src/MLogPad.Core/Search/InvalidSearchPatternException.cs
src/MLogPad.Core/Search/LineMatcher.cs           per-line matching (literal/regex/word)
src/MLogPad.Core/Search/SearchEngine.cs          chunking, parallelism, ordering
tests/MLogPad.Core.Tests/MLogPad.Core.Tests.csproj
tests/MLogPad.Core.Tests/TestSupport/TempFile.cs
tests/MLogPad.Core.Tests/<Component>Tests.cs     one file per component
tools/LogGen/LogGen.csproj, Program.cs           synthetic file generator
benchmarks/MLogPad.Benchmarks/...                BenchmarkDotNet
```

---

### Task 1: Solution scaffold

**Files:**
- Create: `global.json`, `Directory.Build.props`, `.gitignore`, `MLogPad.slnx`,
  `src/MLogPad.Core/MLogPad.Core.csproj`, `tests/MLogPad.Core.Tests/MLogPad.Core.Tests.csproj`,
  `tests/MLogPad.Core.Tests/TestSupport/TempFile.cs`, `tests/MLogPad.Core.Tests/TempFileTests.cs`

**Interfaces:**
- Produces (test-only): `sealed class TempFile : IDisposable` with `string Path`,
  `static TempFile WithBytes(byte[] bytes)`, `static TempFile WithText(string text, Encoding? encoding = null)`
  (default UTF-8 **without** BOM, preamble written when the encoding has one),
  `void AppendBytes(byte[] bytes)`, `void AppendText(string text)` (UTF-8, no BOM),
  `void Truncate(long length)`. Files live in `Path.GetTempPath()/mlogpad-tests/`.

- [ ] **Step 1:** `git init`; create `global.json`, `Directory.Build.props` (Global
  Constraints values), `.gitignore` (`bin/ obj/ *.user BenchmarkDotNet.Artifacts/`).
- [ ] **Step 2:** `dotnet new sln -n MLogPad` (produces `MLogPad.slnx`); `dotnet new classlib`
  for Core (delete `Class1.cs`); test project as console app referencing `xunit.v3`,
  `xunit.runner.visualstudio`, `Microsoft.NET.Test.Sdk` (latest stable; `OutputType Exe`
  as xUnit v3 requires) and Core; add both to the solution.
- [ ] **Step 3: Write the failing test** `TempFileTests.WithText_WritesUtf8WithoutBom`:

```csharp
using var f = TempFile.WithText("a\nb");
Assert.Equal(new byte[] { (byte)'a', 10, (byte)'b' }, File.ReadAllBytes(f.Path));
f.Dispose();
Assert.False(File.Exists(f.Path));
```

- [ ] **Step 4:** `dotnet test` → FAIL (TempFile missing). Implement `TempFile`. `dotnet test` → PASS.
- [ ] **Step 5: Commit** (includes `docs/superpowers/`):
  `git add -A && git commit -m "chore: scaffold solution, Core and test projects"`

---

### Task 2: FileSource and lock modes

**Files:**
- Create: `src/MLogPad.Core/IO/IByteSource.cs`, `ByteArraySource.cs`, `LockMode.cs`,
  `FileSource.cs`, `FileLockException.cs`, `docs/locking.md`
- Test: `tests/MLogPad.Core.Tests/FileSourceTests.cs`

**Interfaces:**
- Produces:
  - `interface IByteSource { long Length { get; } int Read(long offset, Span<byte> destination); }`
    — `Read` returns bytes read (0 at/after EOF, fewer than requested near EOF; never throws for offset ≥ Length).
  - `sealed class ByteArraySource(byte[] data) : IByteSource`
  - `enum LockMode { Detached, None, Write, Exclusive }` (default parameter values stay `None`)
  - `sealed class FileSource : IByteSource, IDisposable`:
    `static FileSource Open(string path, LockMode lockMode = LockMode.None)`,
    `string Path`, `LockMode LockMode`, `long Length` (live: `RandomAccess.GetLength` on the
    held handle; in `Detached`, `new FileInfo(path).Length`, 0 if missing),
    `bool IsDetached => LockMode == LockMode.Detached`, `void ChangeLockMode(LockMode mode)`,
    `static bool LocksAreAdvisory => !OperatingSystem.IsWindows()`.
  - `sealed class FileLockException(string path, LockMode requested, Exception inner) : IOException`.

- [ ] **Step 1: Write the failing tests:**
  - `Read_ReturnsRequestedRange`: file `"0123456789"`, `Read(3, buf[4])` → 4 bytes `"3456"`.
  - `Read_PastEnd_ReturnsZero`: `Read(10, buf[4]) == 0`; `Read(8, buf[4]) == 2`.
  - `None_AllowsOtherWriterAndDelete`: open with `None`; another
    `new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)`
    writes `"x"` → `source.Length == 11`; `File.Delete(path)` does not throw.
  - `Exclusive_BlocksOtherExclusiveOpen` (all OSes; .NET honours `flock` in-process):
    open `Exclusive`; `new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None)` throws `IOException`.
  - `Write_BlocksWriter_OnWindows`: `Assert.SkipUnless(OperatingSystem.IsWindows(), ...)`;
    open `Write`; opening with `FileAccess.Write, FileShare.ReadWrite` throws `IOException`.
  - `ChangeLockMode_WhenRefused_KeepsPreviousMode`: `SkipUnless(IsWindows)`; open `None`;
    hold an external `FileStream(FileAccess.Write, FileShare.ReadWrite)`;
    `ChangeLockMode(Exclusive)` throws `FileLockException`; `LockMode == None`; `Read` still works.
  - `ChangeLockMode_ReopensWithNewMode`: `None` → `Exclusive`; `LockMode == Exclusive`; content readable.
  - `Detached_AllowsExclusiveOpenByOthers` (all OSes): open `Detached`, read once; another
    `new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)` succeeds and writes;
    after it is closed, `source.Read` sees the new bytes.
  - `Detached_FileDeleted_ReadReturnsZeroAndLengthZero`: open `Detached`, `File.Delete(path)` →
    `Length == 0`, `Read(0, buf) == 0`, no exception.
  - `ChangeLockMode_DetachedToNoneAndBack`: content readable in each mode.
- [ ] **Step 2:** `dotnet test --filter FileSourceTests` → FAIL.
- [ ] **Step 3: Implement.** In `Detached`, `Read` opens, reads, disposes the handle each call
  (never cached). Otherwise open with `File.OpenHandle(path, FileMode.Open, FileAccess.Read, share, FileOptions.RandomAccess)`.
  `ChangeLockMode` cannot open the new handle while the old one is open (on Windows our
  own handle would conflict with `Exclusive`), so: close old, open new; if the new open
  fails, reopen with the previous mode and throw `FileLockException`.
- [ ] **Step 4:** `dotnet test --filter FileSourceTests` → PASS.
- [ ] **Step 5: Characterize Unix semantics.** Add tests `UnixWrite_DoesNotBlockWriter` and
  `UnixNone_DoesNotBlockExclusiveOpen` (each `SkipWhen(IsWindows)`) asserting what .NET 10
  actually does on Linux; write `docs/locking.md` with a table (mode × OS × "other
  process opens for write / opens with FileShare.None / deletes") from the observed results,
  and note `DOTNET_SYSTEM_IO_DISABLEFILELOCKING`. If observed behaviour contradicts a test,
  fix the test to the observed behaviour and record it — this task documents reality.
- [ ] **Step 6: Commit** `feat(core): FileSource with selectable lock modes`

---

### Task 3: Encoding detection

**Files:**
- Create: `src/MLogPad.Core/Text/DetectedEncoding.cs`, `EncodingDetector.cs`
- Test: `tests/MLogPad.Core.Tests/EncodingDetectorTests.cs`

**Interfaces:**
- Produces:
  - `enum TextEncodingKind { Utf8, Utf8Bom, Utf16LE, Utf16BE, SingleByte }`
  - `sealed record DetectedEncoding(TextEncodingKind Kind, Encoding Encoding, int PreambleLength)`
    with `int CodeUnitSize => Kind is Utf16LE or Utf16BE ? 2 : 1`.
    `Encoding` must not emit a preamble and must replace invalid input with U+FFFD.
  - `static class EncodingDetector`: `const int SampleSize = 65536`;
    `static DetectedEncoding Detect(ReadOnlySpan<byte> sample, int fallbackCodePage = 1252)`;
    `static DetectedEncoding FromEncoding(Encoding encoding, ReadOnlySpan<byte> sample)` (user override;
    keeps the BOM length if the sample's BOM matches, else 0).

- [ ] **Step 1: Write the failing tests** (`[Theory]` where natural):
  - BOM `EF BB BF` → `Utf8Bom`, preamble 3; `FF FE` → `Utf16LE`, 2; `FE FF` → `Utf16BE`, 2.
  - `"héllo"` UTF-8 without BOM → `Utf8`, 0.
  - sample ending in the first byte of a 2-byte UTF-8 sequence (`"ab" + 0xC3`) → still `Utf8`.
  - `0x68 0xE9 0x6C` (Latin-1 "hél") → `SingleByte`, `Encoding.CodePage == 1252`.
  - empty sample → `Utf8`.
  - `Detected.Encoding.GetString([0xFF])` for `Utf8` → `"�"`.
- [ ] **Step 2:** run → FAIL. **Step 3:** implement — register `CodePagesEncodingProvider`
  once (static ctor); validate with `System.Text.Unicode.Utf8.IsValid` after trimming an
  incomplete trailing sequence (≤ 3 bytes). **Step 4:** run → PASS.
- [ ] **Step 5: Commit** `feat(core): encoding detection`

---

### Task 4: LineIndex storage

**Files:**
- Create: `src/MLogPad.Core/Text/LineEnding.cs`, `LineIndex.cs`
- Test: `tests/MLogPad.Core.Tests/LineIndexTests.cs`

**Interfaces:**
- Produces:
  - `enum LineEnding { Lf, CrLf }`
  - `sealed class LineIndex`:
    `long LineCount { get; }`, `long ScannedBytes { get; }`, `long LfCount { get; }`, `long CrLfCount { get; }`,
    `LineEnding DominantLineEnding` (`CrLf` iff `CrLfCount > LfCount - CrLfCount`, else `Lf`),
    `long GetLineStart(long line)` (`ArgumentOutOfRangeException` if `line >= LineCount`),
    `long FindLine(long byteOffset)` (largest line whose start ≤ offset; −1 if none),
    `void Append(long lineStart)` (strictly increasing, else `ArgumentException`),
    `void Commit(long scannedBytes, long lfCount, long crLfCount)` (publishes progress),
    `void Clear()`, `long ApproximateMemoryBytes { get; }`.
  - Concurrency contract: **one writer** (`Append`/`Commit`/`Clear`), many readers.
    Readers only see lines `< LineCount`, published with `Volatile.Write` in `Commit`;
    storage segments are never reallocated, so reads of published lines need no lock.

**Layout (the algorithm the signature does not determine):**
- Lines grouped in blocks of 64. Per block a checkpoint `(long firstStart, long varintPos)`.
- For each line after the first in a block, store `start[i] - start[i-1]` as an unsigned
  LEB128 varint in a byte stream made of fixed 1 MiB segments (`List<byte[]>`).
- Checkpoints stored in chunked `long[]` segments (e.g. 64 Ki entries each).
- `GetLineStart(n)`: checkpoint `n / 64`, decode `n % 64` varints. `FindLine`: binary search
  over checkpoints, then decode linearly inside the block.

- [ ] **Step 1: Write the failing tests:**
  - `Empty_HasNoLines`: `LineCount == 0`, `FindLine(0) == -1`.
  - `AppendedStarts_AreReturned`: append starts `[0, 5, 300, 70_000, 5_000_000_000]`, commit;
    `GetLineStart(i)` equals each; `FindLine(299) == 1`, `FindLine(300) == 2`, `FindLine(6_000_000_000) == 4`.
  - `ManyLines_RoundTrip`: 1,000,000 starts with pseudo-random gaps 1..20,000 (seed 42); every
    10,007th line and the last one round-trip; `FindLine(start[k] + 1) == k` for sampled k.
  - `Memory_IsUnder4BytesPerLine`: 1,000,000 lines of 120-byte gaps →
    `ApproximateMemoryBytes / 1_000_000.0 <= 4`.
  - `Uncommitted_AreInvisible`: append 3, no commit → `LineCount == 0`.
  - `NonIncreasing_Throws`.
  - `DominantLineEnding`: `Commit(…, lf: 10, crlf: 6)` → `CrLf`; `(10, 5)` → `Lf`.
- [ ] **Step 2:** run → FAIL. **Step 3:** implement. **Step 4:** run → PASS.
- [ ] **Step 5: Commit** `feat(core): compact LineIndex`

---

### Task 5: LineScanner

**Files:**
- Create: `src/MLogPad.Core/Text/LineScanner.cs`
- Test: `tests/MLogPad.Core.Tests/LineScannerTests.cs`

**Interfaces:**
- Consumes: `IByteSource`, `DetectedEncoding`, `LineIndex` (Tasks 2–4).
- Produces: `sealed class LineScanner(LineIndex index, DetectedEncoding encoding, int bufferSize = 1 << 20)`:
  `void Scan(IByteSource source, long endOffset, CancellationToken ct, Action<long>? progress = null)` —
  scans `[index.ScannedBytes, endOffset)` (rounded down to a code-unit boundary after the
  preamble), appends line starts, commits at least every buffer. Callable repeatedly as the
  file grows; keeps state (previous byte, pending line start) between calls.
  `void Reset()` clears index and state.

**Line rules:** first line starts at `PreambleLength` once data exists beyond it. A line
starts at `p` when the code unit before `p` is LF **and** `p < endOffset`; if the scanned
range ends exactly after an LF, that start is deferred until a later `Scan` sees more data.
A file ending with LF has **no** extra empty last line. CRLF counted when LF is preceded by
CR (even across buffers). UTF-16 LF = code unit `0x000A` at an even offset relative to the
preamble. Search for LF with `Span<byte>.IndexOf` (vectorized).

- [ ] **Step 1: Write the failing tests** (sources are `ByteArraySource`):
  - `"a\nbb\nccc"` → starts `[0, 2, 5]`.
  - `"a\nb\n"` → starts `[0, 2]` (no trailing empty line); `""` → no lines; `"\n"` → `[0]`.
  - `CrLf_SplitAcrossBuffers` (`bufferSize: 3`): `"ab\r\ncd\r\n"` → starts `[0, 4]`, `CrLfCount == 2`, `LfCount == 2`.
  - UTF-8 BOM + `"x\ny"` → starts `[3, 5]`.
  - UTF-16LE BOM + `"a\nb"` (`bufferSize: 5`) → starts `[2, 6]`; the byte `0x0A` as the high
    byte of `U+0A41` does **not** start a line.
  - UTF-16BE BOM + `"a\nb"` → starts `[2, 6]`.
  - `Incremental`: scan `"a\nb"` to 3, then source grows to `"a\nb\nc"`, scan to 5 → starts `[0, 2, 4]`.
  - `Incremental_DeferredStart`: scan `"a\n"` → `[0]`; grows to `"a\nb"` → `[0, 2]`.
  - `Cancellation`: pre-cancelled token → `OperationCanceledException`, index consistent (prefix).
  - `RandomContent_MatchesNaive` (`bufferSize: 7`, 200 random cases, seed 1): bytes from
    `{a, \r, \n, é}`; compare starts with a naive loop implementing the same rules.
- [ ] **Step 2:** run → FAIL. **Step 3:** implement. **Step 4:** run → PASS.
- [ ] **Step 5: Commit** `feat(core): vectorized LineScanner`

---

### Task 6: BlockCache

**Files:**
- Create: `src/MLogPad.Core/IO/BlockCache.cs`
- Test: `tests/MLogPad.Core.Tests/BlockCacheTests.cs`

**Interfaces:**
- Consumes: `IByteSource`.
- Produces: `sealed class BlockCache : IByteSource` —
  `BlockCache(IByteSource inner, int blockSize = 65536, long budgetBytes = 64L * 1024 * 1024)`,
  `int Read(long offset, Span<byte> destination)` (may span blocks), `long Length => inner.Length`,
  `void InvalidateFrom(long offset)` (drops blocks containing bytes ≥ offset), `void Clear()`,
  `void SetInner(IByteSource inner)` (clears), `long CachedBytes { get; }`.
  Thread-safe (single lock around the LRU map is acceptable). A block read short (EOF) is
  cached with its actual length and re-read if a later request needs bytes beyond it.

- [ ] **Step 1: Write the failing tests** with a counting `IByteSource` fake:
  - reading `[10, 20)` twice → one inner read.
  - read spanning 3 blocks (`blockSize: 16`) returns correct bytes.
  - budget `2 * blockSize`: touching blocks 0,1,2 then 0 → block 0 re-read (LRU evicted it); `CachedBytes <= 32`.
  - `InvalidateFrom(20)` with `blockSize: 16` → next read of byte 17 hits inner again; byte 5 does not.
  - short last block: source of 20 bytes, read `[16,20)`, source grows to 30, read `[16,30)` → returns new bytes.
- [ ] **Step 2:** run → FAIL. **Step 3:** implement. **Step 4:** run → PASS.
- [ ] **Step 5: Commit** `feat(core): LRU BlockCache`

---

### Task 7: LogDocument (read-only) and ITextDocument

**Files:**
- Create: `src/MLogPad.Core/Documents/ITextDocument.cs`, `LineText.cs`, `LogDocument.cs`,
  `LogDocumentOptions.cs`, `DocumentChangedEventArgs.cs`
- Test: `tests/MLogPad.Core.Tests/LogDocumentTests.cs`

**Interfaces:**
- Consumes: Tasks 2–6.
- Produces:

```csharp
public readonly record struct LineText(long Line, long StartOffset, long ContentEndOffset,
    long NextLineStart, string Text, bool IsTruncated)
{ public const int DefaultMaxBytes = 65536; }   // Line = -1 when not known (unindexed)

public interface ITextDocument
{
    DetectedEncoding Encoding { get; }
    long ByteLength { get; }          // length as last observed
    long LineCount { get; }           // indexed so far
    bool IsIndexComplete { get; }
    LineEnding DominantLineEnding { get; }
    LineText GetLine(long line, int maxBytes = LineText.DefaultMaxBytes);
    LineText ReadLineAt(long startOffset, int maxBytes = LineText.DefaultMaxBytes); // no index needed
    long FindNextLineStart(long byteOffset);   // first line start >= offset; ByteLength if none
    long LineAtOffset(long byteOffset);        // −1 if offset not yet indexed
    int ReadBytes(long offset, Span<byte> destination);
    Task WaitForIndexAsync(CancellationToken ct = default);
    event EventHandler<DocumentChangedEventArgs>? Changed;
}

public sealed record LogDocumentOptions
{
    public LockMode LockMode { get; init; } = LockMode.None;
    public Encoding? EncodingOverride { get; init; }
    public int FallbackCodePage { get; init; } = 1252;
    public int BlockSize { get; init; } = 65536;
    public long CacheBudgetBytes { get; init; } = 64L * 1024 * 1024;
    public int ScanBufferSize { get; init; } = 1 << 20;
    public bool MonitorChanges { get; init; } = true;      // Task 9
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(500);
}

public enum DocumentChangeKind { IndexProgress, IndexCompleted, Appended, Reloaded, Rotated, Deleted }
public sealed class DocumentChangedEventArgs(DocumentChangeKind kind, long oldLength, long newLength) : EventArgs

public sealed class LogDocument : ITextDocument, IDisposable
{
    public static LogDocument Open(string path, LogDocumentOptions? options = null);
    public string Path { get; }
    public LockMode LockMode { get; }
    public void ChangeLockMode(LockMode mode);
    public bool Follow { get; set; }                       // Task 9
    public bool IsDeleted { get; }                         // Task 9
    public Task CheckForChangesAsync();                    // Task 9
}
```

  `Open` reads the first `EncodingDetector.SampleSize` bytes synchronously, then starts
  indexing on `Task.Run`, raising `IndexProgress` (at most ~10/s) and `IndexCompleted`.
  `Changed` is raised on a thread-pool thread. Text excludes the LF and a preceding CR.
  Truncated text ends on a whole code point (never a partial sequence → no trailing U+FFFD
  caused by the cut). A line shorter than `maxBytes` is never truncated.

- [ ] **Step 1: Write the failing tests:**
  - `GetLine_ReturnsTextWithoutTerminators`: `"one\r\ntwo\nthree"` after `WaitForIndexAsync` →
    `LineCount == 3`, texts `"one","two","three"`, `GetLine(0).NextLineStart == 5`, `DominantLineEnding == Lf` (1 CRLF vs 1 LF → `Lf`).
  - `Utf16File_DecodesLines`: UTF-16LE with BOM `"α\nβ"` → `"α"`, `"β"`.
  - `LongLine_IsTruncatedOnCodePoint`: one line of 70,000 × `"é"` (2 bytes each) →
    `GetLine(0)` text length `32768`, `IsTruncated`; `GetLine(0, int.MaxValue).Text.Length == 70000`.
  - `LineLongerThanBlock_ReadsCorrectly`: `BlockSize = 16`, line of 100 `'x'` + `"\nend"` → texts correct.
  - `ReadLineAt_WorksBeforeIndexing` and `FindNextLineStart`: `FindNextLineStart(1)` on `"ab\ncd"` → 3; `ReadLineAt(3).Text == "cd"`, `.Line == -1` allowed.
  - `LineAtOffset`: on `"ab\ncd"` after indexing, offset 4 → 1; `LineAtOffset(ByteLength + 10) == -1`.
  - `FirstLine_AvailableQuickly`: 200 MB file from a helper writing repeated lines; `Open` +
    `ReadLineAt(0)` completes in < 200 ms (warm: write then read once first).
  - `GetLine_AfterTruncation_DoesNotThrow`: index `"aaaa\nbbbb\ncccc"`, `TempFile.Truncate(6)`,
    `GetLine(2)` returns (any text, no exception).
  - `EncodingOverride_IsUsed`: Latin-1 bytes `"h\xE9"` with override `Encoding.Latin1` → `"hé"`.
- [ ] **Step 2:** run → FAIL. **Step 3:** implement (Task 9 members may throw
  `NotImplementedException` for now except `Follow`/`IsDeleted` auto-properties).
  **Step 4:** run → PASS.
- [ ] **Step 5: Commit** `feat(core): read-only LogDocument`

---

### Task 8: FileFingerprint and FileChangeMonitor

**Files:**
- Create: `src/MLogPad.Core/IO/FileFingerprint.cs`, `FileChangeMonitor.cs`; add package `System.IO.Hashing`
- Test: `tests/MLogPad.Core.Tests/FileChangeMonitorTests.cs`

**Interfaces:**
- Consumes: `FileSource`, `IByteSource`.
- Produces:
  - `readonly record struct FileFingerprint(int SampleLength, ulong Hash)` with
    `const int SampleSize = 4096`, `static FileFingerprint Compute(IByteSource s, int maxLength = SampleSize)`
    (XxHash3 of the first `min(maxLength, Length)` bytes).
  - `enum FileChangeKind { Grew, Shrunk, Replaced, Deleted, Rotated }`
  - `readonly record struct FileChange(FileChangeKind Kind, long OldLength, long NewLength)`
  - `sealed class FileChangeMonitor(FileSource source)`: captures baseline (length + fingerprint);
    `FileChange? Poll()` returns at most one change per call and updates the baseline;
    `void ResetBaseline()`.

**Decision order in `Poll()`** (in `Detached` there is no separate handle: steps 1–2 and 5
read through the path, step 4 is skipped, and a missing path is `Deleted`):
1. Handle length < baseline → `Shrunk`.
2. Fingerprint of the handle over the **baseline's** `SampleLength` differs → `Replaced`.
3. Path missing → `Deleted` (reported once until it reappears).
4. Path opened with `FileShare.ReadWrite | FileShare.Delete`: fingerprint over the same
   sample length differs, or its length < handle length → `Rotated` (reported once per new file).
5. Handle length > baseline → `Grew`.
6. Otherwise `null`.

- [ ] **Step 1: Write the failing tests:**
  - append `"x"` → `Grew(10, 11)`; next `Poll()` → `null`.
  - `Truncate(4)` → `Shrunk(10, 4)`.
  - overwrite first byte in place (same length) → `Replaced`.
  - `File.Move(path, path + ".1")` then create new file at `path` with `"new"` → `Rotated`;
    second `Poll()` → `null`. (On Windows this works because `None` uses `FileShare.Delete`.)
  - `File.Delete(path)` → `Deleted`; again → `null`.
  - small file (100 bytes) grows to 5,000 bytes → `Grew`, not `Replaced`.
- [ ] **Step 2:** run → FAIL. **Step 3:** implement. **Step 4:** run → PASS.
- [ ] **Step 5: Commit** `feat(core): change detection`

---

### Task 9: LogDocument change handling and follow

**Files:**
- Modify: `src/MLogPad.Core/Documents/LogDocument.cs`
- Test: `tests/MLogPad.Core.Tests/LogDocumentChangeTests.cs`

**Interfaces:**
- Consumes: `FileChangeMonitor` (Task 8), `LogDocument` (Task 7).
- Produces: working `CheckForChangesAsync()`, `Follow`, `IsDeleted`; background monitoring
  when `MonitorChanges` (a `PeriodicTimer` at `PollInterval` calling `CheckForChangesAsync`;
  a `FileSystemWatcher` on the directory/file name triggers an extra check; watcher
  failures are ignored because polling is authoritative). Checks never overlap.

**Reactions:**

| Change | Action | Event |
|---|---|---|
| `Grew` | `cache.InvalidateFrom(oldLength)`; continue scanning to new length | `Appended` |
| `Shrunk` / `Replaced` | cancel indexing, clear cache, re-detect encoding (unless overridden), `Reset` scanner, rescan | `Reloaded` |
| `Deleted` | `IsDeleted = true`; keep serving from the handle | `Deleted` |
| `Rotated` and `Follow` | wait for the current scan, `FileSource.Open(path, LockMode)` on the new file, swap into cache/monitor, reset + rescan | `Rotated` |
| `Rotated`, not `Follow` | no switch | `Deleted` (path no longer this file) |
| any `Shrunk`/`Replaced` in `Detached` | document is bound to the path: reload from the file now at the path | `Reloaded` |

- [ ] **Step 1: Write the failing tests** (options `MonitorChanges = false`; drive with `CheckForChangesAsync`):
  - `Append_ExtendsIndex`: `"a\nb\n"` → append `"c\n"` → `Appended`, `LineCount == 3`, `GetLine(2).Text == "c"`.
  - `Append_ToUnterminatedLastLine_ExtendsIt`: `"a\nb"` → read `GetLine(1)` (caches block) →
    append `"cd"` → check → `LineCount == 2`, `GetLine(1).Text == "bcd"`.
  - `Truncate_Reloads`: 3 lines → truncate to first line → `Reloaded`, `LineCount == 1`.
  - `Rotation_WithFollow_SwitchesFile`: `Follow = true`, move + create new `"fresh\n"` → `Rotated`, `GetLine(0).Text == "fresh"`.
  - `Rotation_WithoutFollow_StaysOnOldFile`: same without follow → `IsDeleted`, old text still readable.
  - `Append_DuringIndexing_IndexStaysConsistent`: 50 MB file, `ScanBufferSize = 64 KiB`;
    a writer task appends 10,000 lines `"line {i}\n"` while indexing; then
    `CheckForChangesAsync` until no change, `WaitForIndexAsync` → every line `i` of the
    appended region has text `"line {i}"`, total `LineCount` equals the number of LFs in the file.
  - `Detached_ExternalExclusiveWriter_ThenReload`: `LockMode = Detached`; another stream opens the
    file with `FileShare.None`, rewrites it as `"new\n"`, closes → check → `Reloaded`, `GetLine(0).Text == "new"`.
  - `BackgroundMonitor_DetectsAppend`: `MonitorChanges = true`, `PollInterval = 50 ms`; append;
    `Appended` event within 2 s.
- [ ] **Step 2:** run → FAIL. **Step 3:** implement. **Step 4:** run → PASS (run the
  suite 3× to catch races: `for i in 1 2 3; do dotnet test || break; done`).
- [ ] **Step 5: Commit** `feat(core): follow, rotation and reload handling`

---

### Task 10: SearchEngine — literal, case-sensitive

**Files:**
- Create: `src/MLogPad.Core/Search/SearchQuery.cs`, `SearchHit.cs`,
  `InvalidSearchPatternException.cs`, `LineMatcher.cs`, `SearchEngine.cs`
- Test: `tests/MLogPad.Core.Tests/SearchEngineTests.cs`

**Interfaces:**
- Consumes: `ITextDocument`.
- Produces:

```csharp
public enum SearchMode { Literal, Regex }
public sealed record SearchQuery(string Pattern, SearchMode Mode = SearchMode.Literal,
    bool MatchCase = true, bool WholeWord = false, bool NonBacktracking = false)
{ public TimeSpan RegexTimeout { get; init; } = TimeSpan.FromSeconds(2); }

public readonly record struct SearchHit(long Line, int MatchStart, int MatchLength); // char positions in the full decoded line

public sealed class InvalidSearchPatternException(string message, Exception? inner = null) : ArgumentException(message, inner)

public sealed class SearchEngine(int maxParallelism = 0 /* 0 = ProcessorCount */, long chunkBytes = 8L * 1024 * 1024)
{
    public IAsyncEnumerable<SearchHit> FindAllAsync(ITextDocument doc, SearchQuery query,
        IProgress<double>? progress = null, CancellationToken ct = default);
    public Task<SearchHit?> FindNextAsync(ITextDocument doc, SearchQuery query,
        long fromLine, int fromChar, bool backward = false, CancellationToken ct = default);
    public Task<long> CountAsync(ITextDocument doc, SearchQuery query,
        IProgress<double>? progress = null, CancellationToken ct = default);
}
```

**Semantics:** searches await `doc.WaitForIndexAsync` first. Hits are non-overlapping,
left to right, in file order. `FindNextAsync` forward returns the first hit at position ≥
`(fromLine, fromChar)`; backward returns the last hit at position < `(fromLine, fromChar)`;
no wrap-around (caller restarts). Empty pattern or a literal containing `\r`/`\n` →
`InvalidSearchPatternException`. Matches never span lines.

**Chunking:** split `[0, ByteLength)` into ~`chunkBytes` ranges aligned to line starts (via
the index); process up to `maxParallelism` chunks concurrently; buffer each chunk's hits
and yield them strictly in chunk order (e.g. a bounded queue of `Task<List<SearchHit>>`).
**Fast path** (Literal + MatchCase): encode the pattern with the document encoding, find it
with `Span<byte>.IndexOf` on the raw bytes (UTF-16: only at even offsets relative to the
preamble), decode only lines that contain a hit to compute char positions.

- [ ] **Step 1: Write the failing tests:**
  - `FindAll_ReturnsHitsInOrder`: lines `["error x", "ok", "x error error"]`, `"error"` →
    `[(0,0,5), (2,2,5), (2,8,5)]`.
  - `FindAll_IsCaseSensitive`: `"Error"` on the above → none.
  - `FindAll_Utf16`: UTF-16LE doc `["aé", "éé"]`, `"é"` → `[(0,1,1),(1,0,1),(1,1,1)]`.
  - `FindAll_AcrossManyChunks_MatchesNaive` (`chunkBytes: 64`, `maxParallelism: 4`): 5,000 random
    lines (seed 7) from words incl. `"needle"` → hits equal a naive `IndexOf` loop over `File.ReadAllLines`.
  - `FindAll_LongLine`: a 200,000-char line with `"needle"` at char 150,000 → `(0,150000,6)`.
  - `FindNext_Forward_And_Backward`: on the first doc, `FindNext(fromLine:2, fromChar:3)` → `(2,8,5)`;
    backward from `(2,8)` → `(2,2,5)`; backward from `(0,0)` → `null`.
  - `InvalidPatterns_Throw`: `""` and `"a\nb"`.
  - `Cancellation_StopsEnumeration`: cancel after first hit → `OperationCanceledException`.
  - `Count_EqualsFindAll`.
- [ ] **Step 2:** run → FAIL. **Step 3:** implement. **Step 4:** run → PASS.
- [ ] **Step 5: Commit** `feat(core): parallel literal search`

---

### Task 11: SearchEngine — ignore case, whole word, regex

**Files:**
- Modify: `src/MLogPad.Core/Search/LineMatcher.cs`, `SearchEngine.cs`
- Test: `tests/MLogPad.Core.Tests/SearchEngineOptionsTests.cs`

**Interfaces:** unchanged from Task 10.

**Semantics:**
- Ignore case: `StringComparison.OrdinalIgnoreCase` on decoded lines.
- Regex: `RegexOptions.CultureInvariant`, plus `IgnoreCase` when `!MatchCase`, plus
  `NonBacktracking` if requested else `Compiled`; `RegexTimeout` as match timeout.
  Invalid regex → `InvalidSearchPatternException` (thrown before any I/O).
  `RegexMatchTimeoutException` during a search → propagated as `InvalidSearchPatternException("pattern too complex …")`.
  Zero-length matches are skipped.
- Whole word (both modes): a match qualifies if the rune before its start and the rune after
  its end are not word runes (`Rune.IsLetterOrDigit`, `_`, or a nonspacing mark). If a candidate
  fails, matching continues from `start + 1`.

- [ ] **Step 1: Write the failing tests:**
  - ignore case: `"ERROR"` with `MatchCase:false` on `["Error", "error!", "ok"]` → lines 0,1.
  - ignore case non-ASCII: `"ÉTÉ"` matches `"été"`.
  - whole word: `"foo"` on `"foobar foo _foo foo1 (foo)"` → starts `[7, 22]`.
  - whole word, non-Latin: `"日本"` in `"日本語 日本"` → only start 4.
  - regex: `@"\d{3}-\d{2}"` on `["id 123-45", "x"]` → `(0,3,6)`.
  - regex ignore case + whole word combined.
  - regex invalid `"("` → `InvalidSearchPatternException`.
  - regex timeout: `RegexTimeout = 10 ms`, pattern `"(a+)+$"`, line `new string('a', 40) + "!"` → `InvalidSearchPatternException`.
  - `NonBacktracking`: same pattern with `NonBacktracking:true` completes, no hits.
  - zero-length: `"^"` → no hits, no infinite loop.
- [ ] **Step 2:** run → FAIL. **Step 3:** implement. **Step 4:** run → PASS.
- [ ] **Step 5: Commit** `feat(core): case-insensitive, whole-word and regex search`

---

### Task 12: LogGen, benchmarks and performance verification

**Files:**
- Create: `tools/LogGen/LogGen.csproj`, `tools/LogGen/Program.cs`,
  `benchmarks/MLogPad.Benchmarks/MLogPad.Benchmarks.csproj`, `IndexingBenchmarks.cs`,
  `SearchBenchmarks.cs`, `OpenBenchmarks.cs`, `docs/perf/phase1.md`
- Test: `tests/MLogPad.Core.Tests/LargeFileTests.cs`

**Interfaces:**
- LogGen CLI: `dotnet run -c Release --project tools/LogGen -- --out <path> --size <e.g. 2GB>
  [--format plain|log4net|json] [--line-endings lf|crlf] [--encoding utf8|utf16le]
  [--seed N] [--long-lines]`. Deterministic for a given seed; writes with a 1 MiB buffered
  stream; log4net format: `2026-12-09 14:32:01,123 [12] ERROR Namespace.Class - message`,
  ~5 % ERROR lines with a 3–10 line .NET stack trace; `--long-lines` adds a 1 MB line every ~100 MB.
- Benchmarks (`[MemoryDiagnoser]`), each on a 1 GB LogGen file created in `[GlobalSetup]`
  under the temp dir and read once to warm the OS cache:
  `IndexingBenchmarks.IndexWholeFile`, `SearchBenchmarks.LiteralCaseSensitive`,
  `SearchBenchmarks.LiteralIgnoreCase`, `SearchBenchmarks.SimpleRegex` (`ERROR.*Timeout`),
  `OpenBenchmarks.OpenAndReadFirstLine`.
- `LargeFileTests` run only when env `MLOGPAD_LARGE_TESTS=1` (else `Assert.Skip`): a 5 GB
  LogGen file (> 4 GB, covers 64-bit offsets) → `LineCount` equals a counted LF total,
  `GetLine(LineCount - 1)` is the expected last line, a literal search finds the planted
  final marker line; managed heap after indexing (`GC.GetTotalMemory(true)`) < 64 MB + 4 B × lines.

- [ ] **Step 1:** implement LogGen; verify `--size 10MB --seed 1` twice yields identical SHA-256.
- [ ] **Step 2:** write `LargeFileTests`; run with `MLOGPAD_LARGE_TESTS=1 dotnet test --filter LargeFileTests` → PASS.
- [ ] **Step 3:** write benchmarks; run `dotnet run -c Release --project benchmarks/MLogPad.Benchmarks -- --filter '*'`.
- [ ] **Step 4:** record results and the machine description in `docs/perf/phase1.md`, computing
  GB/s = 1 GB / mean time. Expected: indexing ≥ 1 GB/s, literal ≥ 1 GB/s, regex ≥ 200 MB/s,
  open+first line ≤ 200 ms. **Any miss is a defect**: profile and fix in Core (Tasks 5/10/11)
  before closing the phase, re-run, and record before/after.
- [ ] **Step 5: Commit** `perf: LogGen, benchmarks and phase 1 results`

---

## Out of scope for this plan (later phase plans)

CLI commands (phase 2), GUI (3), TUI (4), profiles/records/highlighting (5), piece table
and save pipeline (6), packaging (7). Restart Manager "who holds the lock" lookup belongs
with the GUI lock UI (phase 3).
