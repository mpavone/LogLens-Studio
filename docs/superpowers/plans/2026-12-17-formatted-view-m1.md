# Formatted View — Milestone 1 (Core formatters + LogLens Studio) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** In LogLens Studio, a document recognised as JSON, JSON Lines or XML can be switched to a formatted, coloured, read-only view built progressively on files of any size; JSON Lines work per record; "Format line" shows a JSON/XML payload of one log line; the whole feature can be switched off.

**Architecture:** Core gains `LogLens.Core.Formatting`: format detection, streaming formatters that write UTF-8 formatted text through an `IFormatSink` into a temporary copy in the cache directory, plus a position map, a JSON Lines record map and a per-line depth file. A `FormattingSession` opens the growing copy as an ordinary `LogDocument`, so Studio shows it in a second `DocumentViewModel` swapped into the tab; every existing feature works on it. `LogTextView` gains optional gutter labels (source line numbers for records) and a syntax colorizer.

**Tech Stack:** .NET 10, System.Text.Json (`Utf8JsonReader`), own XML tokenizer, Avalonia 12.2.1, CommunityToolkit.Mvvm, xUnit (Microsoft.Testing.Platform).

**Spec:** `docs/superpowers/specs/2026-12-17-formatted-view-design.md` (milestone 1 = "Scope and order" step 1). Later milestones get their own plans: 2 CSV grid, 3 terminal viewer + `loglens format`, 4 YAML, 5 expand/collapse + benchmarks + docs.

## Global Constraints

- SDK: `export DOTNET_ROOT=$HOME/.dotnet PATH=$HOME/.dotnet:$PATH` before every `dotnet` command.
- `TreatWarningsAsErrors` is on; xUnit analyzers require `TestContext.Current.CancellationToken` for methods taking a token.
- The source file is never written or locked; formatters read through `ITextDocument` only.
- Formatted output: UTF-8, LF line endings; string and number tokens byte-exact (for UTF-8 sources) / character-exact (other encodings); member order and duplicates preserved; indentation `indent` spaces (2 default, 4 allowed).
- Temporary copies only under the cache directory: `%LOCALAPPDATA%\LogLens\formatted`, `$XDG_CACHE_HOME/loglens/formatted` or `~/.cache/loglens/formatted`, `~/Library/Caches/LogLens/formatted`; env `LOGLENS_CACHE_DIR` overrides (tests set it to a temp dir — tests never write to `$HOME`).
- Space check: refuse when free space − 3 × source size < 1 GiB, or 3 × source size > `maxTempGiB` (when > 0).
- XML: never process a DTD, never resolve or expand any entity.
- Error line text, exactly: `⚠ {FORMAT} error at line {line:N0}, byte {offset:N0}: {message}` (FORMAT = `JSON` or `XML`, invariant culture, `line` 1-based source line).
- First formatted screen ≤ 200 ms after the toggle on any size; formatting ≥ 150 MB/s of source (measured in milestone 5); UI never blocked.
- Feature switched off (`formattedView.enabled = false`): no detection, no new menu items, labels or panels.
- Commits end with `Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>`.

## Review Focus

1. A multi-GB JSON on a single line (or one huge string): progressive output, first lines within 200 ms, memory bounded — never buffering the document (Task 3, *RF 1*).
2. Invalid or truncated input in the middle of a big file: error line written, the rest copied unchanged, nothing lost, status shows the error count (Tasks 3–5, *RF 2*).
3. Hostile XML: external entity, billion-laughs DOCTYPE, 100,000-deep nesting — no expansion, no network/file access, no stack overflow (Task 5, *RF 3*).
4. Disk too small or full while writing, and copies left by a crash: refusal message with the numbers, partial copy stays readable, stale copies removed at start (Task 6, *RF 4*).
5. Toggling off, closing the tab or reloading the source while formatting still runs: formatting cancelled, copy and depth file deleted, no exception, source view intact (Task 9, *RF 5*).

---

### Task 1: Format detection

**Files:**
- Create: `src/LogLens.Core/Formatting/DocumentFormat.cs`, `src/LogLens.Core/Formatting/FormatDetector.cs`
- Test: `tests/LogLens.Core.Tests/Formatting/FormatDetectorTests.cs`

**Interfaces:**
- Produces:
  - `enum DocumentFormat { Text, Json, JsonLines, Yaml, Xml, Csv, Tsv }`
  - `sealed record FormatDetection(DocumentFormat Format, char Delimiter = '\0', bool HasHeader = false)`
  - `static class FormatDetector` — `const int SampleBytes = 65536`; `static FormatDetection Detect(ITextDocument doc, string path)` (reads at most `SampleBytes`, decodes with `doc.Encoding`, never waits for the index; rules exactly as the spec's "Format detection" section; JSON accepts comments and trailing commas; a truncated sample counts as JSON/XML when well-formed so far).

- [ ] **Step 1: Tests** (temp files via `TempLog`)
  - `Json_Object_And_Array`: `{"a":1}` → Json; `[1,2]` → Json; `  \n{"a":` (truncated) → Json.
  - `Json_WithCommentsAndTrailingComma`: `{ // c\n "a": 1, }` → Json.
  - `JsonLines`: `{"a":1}\n{"b":2}\n{"c":3}\n` → JsonLines; a single line `{"a":1}\n` → Json.
  - `LogLinesStartingWithBracket_AreText`: `[INFO] started\n[WARN] x\n` → Text.
  - `Xml`: `<?xml version="1.0"?><a/>` → Xml; `<root><b>` (truncated) → Xml; `<not xml` → Text.
  - `Yaml_ByExtension_And_Content`: `a: 1\nb:\n  - x\n` in `cfg.yaml` → Yaml; same text in `x.txt` → Yaml; `hello world\n` in `x.txt` → Text.
  - `Csv_Delimiters`: `a,b,c\n1,2,3\n4,5,6\n` → Csv `,` header true; `a;b\n1;2\n` → Csv `;`; tab-separated in `x.tsv` → Tsv `\t`; `"x,y",z\n"1\n2",3\n` (quoted comma and line break) → Csv `,`.
  - `Extension_WinsOverWeakGuess`: `x.json` containing `[INFO] a` → Text (content not parseable) ; `x.csv` with one column → Csv.
  - `Utf16Le_Json` (BOM + `{"a":1}`) → Json.
- [ ] **Step 2:** Run `dotnet test tests/LogLens.Core.Tests --filter-class "*FormatDetectorTests"`. Expected: FAIL (types missing).
- [ ] **Step 3:** Implement. JSON check: `Utf8JsonReader` with `JsonReaderOptions { CommentHandling = Allow, AllowTrailingCommas = true }`, `isFinalBlock: false` on the sample. XML check: the Task 5 tokenizer is not available yet — use a minimal start check (`<?xml` or `<` + name start char) plus balanced-tag scan of the sample; Task 5 may switch it to the tokenizer.
- [ ] **Step 4:** Run the class. Expected: PASS.
- [ ] **Step 5:** Commit `feat(core): detect JSON, JSON Lines, YAML, XML and CSV documents`.

### Task 2: Format sink, copy writer, position and record maps, cache directory

**Files:**
- Create: `src/LogLens.Core/Formatting/IFormatSink.cs`, `FormatError.cs`, `FormattedCopyWriter.cs`, `PositionMap.cs`, `RecordMap.cs`, `CacheDirectory.cs`
- Create: `src/LogLens.Core/Viewing/ILineLabels.cs`
- Test: `tests/LogLens.Core.Tests/Formatting/FormattedCopyWriterTests.cs`, `PositionMapTests.cs`, `RecordMapTests.cs`

**Interfaces:**
- Produces:
  - `sealed record FormatError(long SourceLine, long SourceOffset, string Message)` (`SourceLine` 0-based) with `string ToLineText(string formatName)` → the Global Constraints error-line text.
  - `interface IFormatSink` — `void WriteLine(ReadOnlySpan<byte> utf8, int depth, long sourceOffset)`; `void BeginRecord(long sourceLine)`; `void WriteError(FormatError error, string formatName)` (writes the error line at the current depth 0 and records it); `void CopyRaw(ReadOnlySpan<byte> utf8)` (appends raw source text, splitting at LF into lines, depth 0); `long LinesWritten { get; }`.
  - `sealed class PositionMap` — `const int CheckpointEvery = 1024`; `void Observe(long formattedLine, long sourceOffset)` (keeps one checkpoint per 1,024 lines); `long SourceOffsetOf(long formattedLine)` (nearest checkpoint ≤); `long FormattedLineOf(long sourceOffset)` (nearest checkpoint whose offset ≤); thread-safe readers while appending.
  - `sealed class RecordMap : ILineLabels` — `void Add(long sourceLine, long firstFormattedLine)`; `long Count`; `long SourceLineOf(long formattedLine)` (record containing the line, -1 if none); `(long First, long Count) RangeOf(long recordIndex)` (Count of the last record = lines written so far); `long FirstLineOfSourceLine(long sourceLine)` (-1 if absent); `string? Label(long documentLine)` → `(sourceLine + 1).ToString("N0")` on a record's first line, else null; append-only, lock-free readers.
  - `interface ILineLabels { string? Label(long documentLine); }` (Core.Viewing).
  - `sealed class FormattedCopyWriter : IFormatSink, IDisposable` — ctor `(string copyPath, bool trackRecords)`; writes `copyPath` and `copyPath + ".depth"` (1 byte per line, depth capped at 255); flushes when ≥ 64 KiB is buffered or 50 ms passed since the last flush; `PositionMap Positions`; `RecordMap? Records`; `IReadOnlyList<FormatError> Errors` (snapshot); `void Complete()` (final flush).
  - `static class CacheDirectory` — `string FormattedCopies()` (resolves per Global Constraints, creates it); `string NewCopyPath()` (unique `fmt-{pid}-{guid}.txt`); `int RemoveStale(TimeSpan olderThan)` (deletes copies and `.depth` files older than the age; returns count; never throws on locked files).
- [ ] **Step 1: Tests**
  - `WriteLine_WritesUtf8Lf_AndDepthBytes`: three lines at depths 0,1,0 → file `a\n  b\nc\n` (the writer does not indent: formatters pass indented bytes), depth file `[0,1,0]`.
  - `Flush_ByTime`: one short line, then wait ≤ 1 s polling the file length → line visible without `Complete()`.
  - `WriteError_ExactText`: `new FormatError(0, 5321004, "unexpected '}'")` with `"JSON"` → line `⚠ JSON error at line 1, byte 5,321,004: unexpected '}'`; `Errors.Count == 1`.
  - `CopyRaw_SplitsLines`: `x\ny` → lines `x`, `y`.
  - `PositionMap_NearestCheckpoint`: observe lines 0..5000 with offset = line×10 → `SourceOffsetOf(3000) == 2048×10`, `FormattedLineOf(25_000) == 2048`.
  - `RecordMap_Labels_And_Ranges`: records at formatted lines 0,4,9 for source lines 0,1,2, 12 lines written → `Label(0)=="1"`, `Label(1)==null`, `Label(4)=="2"`, `SourceLineOf(6)==1`, `RangeOf(1)==(4,5)`, `FirstLineOfSourceLine(2)==9`.
  - `CacheDirectory_EnvOverride_And_RemoveStale`: `LOGLENS_CACHE_DIR` = temp dir; a copy with mtime 2 days old is removed, a fresh one kept.
- [ ] **Step 2:** Run the three classes. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run. Expected: PASS.
- [ ] **Step 5:** Commit `feat(core): formatted copy writer, position and record maps, cache directory`.

### Task 3: Streaming JSON formatter

**Files:**
- Create: `src/LogLens.Core/Formatting/IStreamFormatter.cs`, `FormatOptions.cs`, `SourceText.cs`, `JsonFormatter.cs`
- Test: `tests/LogLens.Core.Tests/Formatting/JsonFormatterTests.cs` (+ expected-output files under `tests/LogLens.Core.Tests/Formatting/Data/`)

**Interfaces:**
- Consumes: Task 2 `IFormatSink`, `FormatError`.
- Produces:
  - `sealed record FormatOptions(int Indent = 2)` (`Indent` ∈ {2, 4}, else `ArgumentOutOfRangeException`).
  - `interface IStreamFormatter { string FormatName { get; } Task FormatAsync(ITextDocument source, IFormatSink sink, FormatOptions options, IProgress<double>? progress, CancellationToken ct); }`
  - `sealed class SourceText` — reads `ITextDocument` from byte `start` in 1 MiB windows as UTF-8 (pass-through for UTF-8, transcoded per window otherwise); exposes the source offset of each window start (for non-UTF-8 sources a token's `sourceOffset` is its window start — the spec allows nearest-checkpoint mapping). Used by Tasks 3–5.
  - `sealed class JsonFormatter : IStreamFormatter` (`FormatName = "JSON"`).
- Behaviour: `Utf8JsonReader` over the sliding window (`JsonReaderState` carried across windows, comments allowed and kept, trailing commas dropped, `MaxDepth = 0` replaced by an explicit cap of 100,000 with an error beyond it); layout: `{`/`[` opens a line, members one per line with `"key": value`, `}`/`]` on their own line at the parent depth, empty containers `{}` / `[]` on one line, a comment on its own line at the current depth; token bytes copied from the source span unchanged (`ValueSpan`/`ValueSequence` with quotes re-added from the raw input — copy the raw token, never re-escape); on a reader error: `WriteError` then `CopyRaw` of the rest of the source from the error byte; progress = bytes read / `ByteLength`; reads while the source is still indexing.
- [ ] **Step 1: Tests**
  - `Formats_Canonical`: `{"a":1,"b":[true,null],"c":{}}` → exactly
    ```
    {
      "a": 1,
      "b": [
        true,
        null
      ],
      "c": {}
    }
    ```
    and with `Indent = 4` the same with 4 spaces.
  - `Tokens_AreByteExact`: `{"n":1.0e+10,"s":"é\"x","d":"a","d":"b"}` → lines contain `"n": 1.0e+10`, `"s": "é\"x"`, both `"d"` members in order.
  - `Comments_Kept_TrailingCommas_Dropped`: `{ /* c */ "a": 1, // t\n }` → lines `{`, `  /* c */`, `  "a": 1`, `  // t`, `}`.
  - `Invalid_ErrorLine_ThenRestCopied` (*RF 2*): `{"a":1,}x{"b"` → error line with `line 1` and the byte of the failure, then the remaining source text copied; `sink.Errors.Count == 1`.
  - `DeepNesting_NoStackOverflow` (*RF 3* for JSON): 100,000 nested `[` → completes with one error line "maximum depth 100,000 exceeded", no exception.
  - `HugeSingleLine_FirstLinesFast_BoundedMemory` (*RF 1*): a generated 200 MB single-line JSON array of objects; the first 100 formatted lines are written within 200 ms of start; `GC.GetTotalMemory` growth during formatting < 64 MB.
  - `Utf16Source`: UTF-16 LE `{"é":1}` → UTF-8 output `"é": 1`.
- [ ] **Step 2:** Run the class. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run. Expected: PASS.
- [ ] **Step 5:** Commit `feat(core): streaming JSON formatter`.

### Task 4: JSON Lines formatter

**Files:**
- Create: `src/LogLens.Core/Formatting/JsonLinesFormatter.cs`
- Test: `tests/LogLens.Core.Tests/Formatting/JsonLinesFormatterTests.cs`

**Interfaces:**
- Consumes: Task 3 `JsonFormatter` layout (share the per-value writer, do not duplicate it), Task 2 `RecordMap` via `sink.BeginRecord`.
- Produces: `sealed class JsonLinesFormatter : IStreamFormatter` (`FormatName = "JSON"`) with an extra `Task FollowAsync(ITextDocument source, IFormatSink sink, FormatOptions options, CancellationToken ct)` that formats newly completed source lines (append-only) until cancelled, and stops with a `Reset` signal (`event EventHandler? SourceReset`) on reload/rotation.
- Behaviour: one record per complete source line (`doc.GetLine`, whole line); `BeginRecord(sourceLine)` before each; one blank line **between** records; an empty source line is skipped (no record); a line that does not parse → `WriteError` (source line number) then the line copied unchanged as one line, and formatting continues.
- [ ] **Step 1: Tests**
  - `Records_SeparatedByBlankLine`: `{"a":1}\n{"b":2}\n` → `{`,`  "a": 1`,`}`,``,`{`,`  "b": 2`,`}`; record map labels `"1"` at line 0 and `"2"` at line 4.
  - `BadLine_MarkedAndCopied_ContinuesWithNext` (*RF 2*): `{"a":1}\nnot json\n{"c":3}\n` → error line `⚠ JSON error at line 2, …`, `not json`, then the third record; `Records.Count == 3`.
  - `Follow_AppendsNewRecords`: format a 2-line file, start `FollowAsync`, append `{"z":9}\n` → within 5 s a third record labelled `"3"` appears.
  - `Follow_Rotation_RaisesSourceReset`.
- [ ] **Step 2:** Run. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run. Expected: PASS.
- [ ] **Step 5:** Commit `feat(core): JSON Lines formatter with record map and follow`.

### Task 5: XML tokenizer and formatter

**Files:**
- Create: `src/LogLens.Core/Formatting/XmlTokenizer.cs`, `XmlFormatter.cs`
- Modify: `src/LogLens.Core/Formatting/FormatDetector.cs` (XML check uses the tokenizer)
- Test: `tests/LogLens.Core.Tests/Formatting/XmlTokenizerTests.cs`, `XmlFormatterTests.cs`

**Interfaces:**
- Produces:
  - `enum XmlTokenKind { Declaration, ProcessingInstruction, Comment, CData, DocType, StartTag, EmptyTag, EndTag, Text }`
  - `ref struct XmlTokenizer` — over a UTF-8 window with carried state; `bool TryRead(out XmlTokenKind kind, out ReadOnlySpan<byte> raw, out ReadOnlySpan<byte> name)`; reports the byte offset of each token; well-formedness errors for unbalanced/mismatched tags and unterminated markup; DOCTYPE returned as one raw token (internal subset included), never parsed.
  - `sealed class XmlFormatter : IStreamFormatter` (`FormatName = "XML"`).
- Behaviour: one element per line at its depth; attributes stay on the element's line exactly as written; an element whose only child is text stays on one line (`<b>t&amp;u</b>`); **mixed content** (text with non-whitespace plus child elements) and any element with `xml:space="preserve"` are copied byte-exact as they are, inner line breaks included; whitespace-only text between elements dropped; comments, CDATA, PIs, DOCTYPE on their own lines, raw; entities and character references never expanded; error → error line + rest copied.
- [ ] **Step 1: Tests**
  - `Formats_Canonical`: `<?xml version="1.0"?><a x='1'><b>t&amp;u</b><c/><!--n--></a>` → `<?xml version="1.0"?>`, `<a x='1'>`, `  <b>t&amp;u</b>`, `  <c/>`, `  <!--n-->`, `</a>`.
  - `MixedContent_Preserved`: `<r><p>Hello <b>you</b> there</p></r>` → `<r>`, `  <p>Hello <b>you</b> there</p>`, `</r>`.
  - `XmlSpacePreserve_Preserved`: `<r><t xml:space="preserve">  a\n   b </t></r>` → the `<t …>…</t>` text unchanged including its line break.
  - `ExternalEntity_NotResolved` (*RF 3*): DOCTYPE with `<!ENTITY x SYSTEM "file:///etc/passwd">` and `&x;` in text → output contains `&x;` literally; no file access (the formatter only reads the source document).
  - `BillionLaughs_NotExpanded` (*RF 3*): the classic 10-level entity DOCTYPE → output size < 2 × input size, completes < 1 s.
  - `DeepNesting_NoStackOverflow` (*RF 3*): 100,000 nested `<a>` → completes (error beyond the 100,000 cap or success), no exception.
  - `Mismatched_ErrorLine_ThenRest` (*RF 2*): `<a><b></a>` → error line naming `b`, rest copied.
- [ ] **Step 2:** Run. Expected: FAIL.
- [ ] **Step 3:** Implement (iterative, no recursion).
- [ ] **Step 4:** Run, plus `FormatDetectorTests`. Expected: PASS.
- [ ] **Step 5:** Commit `feat(core): XML tokenizer and byte-exact XML formatter`.

### Task 6: Formatting session

**Files:**
- Create: `src/LogLens.Core/Formatting/FormattingSession.cs`, `FormattingLimits.cs`, `InsufficientSpaceException.cs`
- Test: `tests/LogLens.Core.Tests/Formatting/FormattingSessionTests.cs`

**Interfaces:**
- Consumes: Tasks 1–5.
- Produces:
  - `sealed record FormattingLimits(long MaxTempBytes = 0, long MarginBytes = 1L << 30, int EstimateFactor = 3)`
  - `sealed class InsufficientSpaceException(long neededBytes, long availableBytes) : IOException` (message: `Not enough disk space for the formatted view: needs about {needed}, {available} free` with `SizeText` formatting).
  - `sealed class FormattingSession : IAsyncDisposable` — `static FormattingSession Start(LogDocument source, FormatDetection format, FormatOptions options, FormattingLimits limits)` (throws `InsufficientSpaceException` before writing; picks the formatter by format: Json/JsonLines/Xml, else `NotSupportedException`); `LogDocument Copy` (opened on the copy with `MonitorChanges = true`, `PollInterval = 50 ms`); `PositionMap Positions`; `RecordMap? Records` (JsonLines only); `IReadOnlyList<FormatError> Errors`; `double Progress`; `bool IsComplete`; `string? StopReason` (`"disk full"` on `IOException` with ENOSPC/`HResult` 0x70 — writing stops, copy kept); `bool IsStale` (source changed for Json/Xml); `Task Completion`; `event EventHandler? Changed` (any thread; progress throttled to ≥ 100 ms); `DisposeAsync` cancels, disposes `Copy`, deletes copy and depth file.
  - JsonLines: after the first pass completes, follows the source (`JsonLinesFormatter.FollowAsync`) while the session lives; `SourceReset` → session restarts formatting into a new copy and raises `Changed` with `Copy` replaced (callers re-read `Copy`).
  - `static void RemoveStaleCopies()` → `CacheDirectory.RemoveStale(TimeSpan.FromHours(24))`.
  - `bool HasComments` (JSON: at least one comment seen; drives the "JSON (with comments)" label).
  - Reuse: `ValueTask DisposeAsync(bool keepForReuse)` on a **complete** session keeps the copy, the depth file and the maps in a process-wide `FormattedCopyCache` keyed by (source path, length, last write time, format, indent); `Start` returns a session over the cached copy when the key matches (no formatting), and drops the entry (deleting its files) on mismatch. The cache deletes all its files on process exit (`AppDomain.ProcessExit`).
- [ ] **Step 1: Tests** (`LOGLENS_CACHE_DIR` = temp dir)
  - `Start_FirstScreenFast`: 200 MB single-line JSON → `Copy.LineCount ≥ 50` within 200 ms of `Start` (poll).
  - `Completes_And_CopyMatchesFormatter`: small JSON → after `Completion`, copy text equals Task 3's canonical output.
  - `InsufficientSpace_Refused` (*RF 4*): `MaxTempBytes = 1` → `InsufficientSpaceException`, no copy file created.
  - `DiskFull_StopsKeepsCopy` (*RF 4*): a test sink stream throwing ENOSPC-like `IOException` after 1 MB → `StopReason == "disk full"`, `Copy` readable, `Completion` completes without throwing.
  - `Dispose_WhileRunning_DeletesFiles` (*RF 5*): dispose mid-format → copy and depth file gone, no exception.
  - `JsonSourceChanged_MarkedStale`: append to a formatted JSON source → `IsStale` true.
  - `JsonLines_Rotation_RestartsCopy`.
  - `RemoveStaleCopies_RemovesOld` (*RF 4*).
  - `Reuse_SameSource_NoReformat`: complete, dispose with `keepForReuse: true`, `Start` again → `IsComplete` immediately, same copy path.
  - `Reuse_SourceChanged_Reformats`: append to the source between the two starts → a new copy; the old one deleted.
- [ ] **Step 2:** Run. Expected: FAIL.
- [ ] **Step 3:** Implement (a test seam for the copy stream factory is allowed as `internal`).
- [ ] **Step 4:** Run the class and the whole Core test project. Expected: PASS.
- [ ] **Step 5:** Commit `feat(core): formatting session with temp copy, limits and cleanup`.

### Task 7: Payload formatter ("Format line") and syntax colorizers

**Files:**
- Create: `src/LogLens.Core/Formatting/PayloadFormatter.cs`, `src/LogLens.Core/Formatting/Syntax/TokenClass.cs`, `ISyntaxColorizer.cs`, `JsonColorizer.cs`, `XmlColorizer.cs`
- Test: `tests/LogLens.Core.Tests/Formatting/PayloadFormatterTests.cs`, `Syntax/ColorizerTests.cs`

**Interfaces:**
- Consumes: Tasks 3, 5 (format in memory through an in-memory `ITextDocument`, e.g. `ByteArraySource`-backed, and a list sink).
- Produces:
  - `sealed record FormattedPayload(DocumentFormat Format, int Start, int Length, IReadOnlyList<string> Lines, IReadOnlyList<FormatError> Errors)`
  - `static class PayloadFormatter` — `const int MaxScanChars = 16 * 1024 * 1024`; `static FormattedPayload? TryFormat(string line, FormatOptions options)`: tries each `{`, `[`, `<` from the left (within `MaxScanChars`) and keeps the **longest** complete JSON value / XML element; null when none.
  - `enum TokenClass { Key, String, Number, Literal, Punctuation, ElementName, AttributeName, AttributeValue, Comment, Error }`
  - `readonly record struct ColorSpan(int Start, int Length, TokenClass Class)`
  - `interface ISyntaxColorizer { IReadOnlyList<ColorSpan> Colorize(ITextDocument doc, long line, string text); }` — `const int MaxBackLines = 1000`; multi-line constructs (JSON block comments, XML comments/CDATA/preserved text) take their state from the nearest earlier line starting outside them, at most `MaxBackLines` back, else the line is returned uncoloured; error lines (start `⚠ `) → one `Error` span.
  - `JsonColorizer`, `XmlColorizer` (implement for the formatter's output, not arbitrary text).
- [ ] **Step 1: Tests**
  - `Payload_InLogLine`: `2026-12-17 INFO req {"id":5,"tags":["a"]} done` → Json, `Start == 20`, lines `{`, `  "id": 5`, `  "tags": [`, `    "a"`, `  ]`, `}`.
  - `Payload_PrefersLongest`: `[x] {"a":{"b":1}}` → the object (not `[x]`, which is not JSON).
  - `Payload_Xml`: `msg=<a><b>1</b></a> end` → Xml, lines `<a>`, `  <b>1</b>`, `</a>`.
  - `Payload_None`: `plain text only` → null.
  - `JsonColorizer_Classes`: `  "id": 5,` → Key `"id"`, Punctuation `:`, Number `5`, Punctuation `,`; `  "s": "x"` → String for `"x"`; `  true` → Literal.
  - `XmlColorizer_Classes`: `  <b a="1">t</b>` → Punctuation `<`, ElementName `b`, AttributeName `a`, AttributeValue `"1"`.
  - `Colorizer_MultiLineComment_FromState` and `Colorizer_BeyondMaxBackLines_Uncoloured`.
  - `ErrorLine_IsErrorSpan`.
- [ ] **Step 2:** Run. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run. Expected: PASS.
- [ ] **Step 5:** Commit `feat(core): payload formatter and JSON/XML syntax colorizers`.

### Task 8: Studio — settings, detection label, View menu items

**Files:**
- Modify: `src/LogLens.Gui/Settings/AppSettings.cs` (+ `FormattedViewSettings`), settings dialog view/view model (the one that edits `AppSettings`), `src/LogLens.Gui/ViewModels/DocumentViewModel.cs` (detection on open), `StatusBarViewModel.cs`, `src/LogLens.Gui/Views/StatusBar.axaml`, `src/LogLens.Gui/Views/MainWindow.axaml`, `MainWindowViewModel.cs`
- Test: `tests/LogLens.Gui.Tests/FormattedViewSettingsTests.cs`, add to the status bar / main window tests

**Interfaces:**
- Produces:
  - `sealed record FormattedViewSettings { bool Enabled = true; int Indent = 2; double MaxTempGiB = 0; }`; `AppSettings.FormattedView` (JSON `formattedView`), `AppSettings.FormatOverrides : IReadOnlyDictionary<string, string>` (path → `DocumentFormat` name; JSON `formatOverrides`).
  - `DocumentViewModel.Format : FormatDetection?` (null when the feature is off; detected in the background after open, override applied); `StatusBarViewModel.FormatLabel : string?` (`"JSON"`, `"JSON Lines"`, `"XML"`, `"YAML"`, `"CSV ;"`, `"TSV"`, null for Text).
  - Menu **View**: *Formatted View* (`Ctrl+Shift+B`, checkable, enabled when `Format` is Json/JsonLines/Xml), *View As ▸* Text/JSON/JSON Lines/YAML/XML/CSV/TSV, *Format Line* (`Ctrl+Shift+J`); **Go**: *Next Format Error* (`F8`); **File**: *Save Formatted As…*; all hidden when `FormattedView.Enabled` is false. Commands on `MainWindowViewModel`: `ToggleFormattedViewCommand`, `ViewAsCommand(DocumentFormat)`, `FormatLineCommand`, `NextFormatErrorCommand`, `ReformatCommand` (`F5`), `SaveFormattedAsCommand` (Task 9 implements their bodies; here they exist and are disabled/hidden correctly).
- [ ] **Step 1: Tests**
  - `Settings_RoundTrip`: `formattedView: {enabled:false, indent:4, maxTempGiB:2}` loads and saves; missing section → defaults (true, 2, 0).
  - `FeatureOff_NoDetection_NoMenuItems`: enabled false → `Format == null`, `FormatLabel == null`, the four menu items not visible.
  - `JsonFile_LabelJson_ToggleEnabled`; `TextFile_NoLabel_ToggleDisabled`.
  - `ViewAs_OverrideRemembered`: View As CSV on a `.txt` → label `CSV ,`, `FormatOverrides[path] == "Csv"` saved.
- [ ] **Step 2:** Run. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run the Gui test project. Expected: PASS.
- [ ] **Step 5:** Commit `feat(gui): formatted view settings, format label and menu items`.

### Task 9: Studio — formatted view toggle

**Files:**
- Modify: `src/LogLens.Gui/ViewModels/MainWindowViewModel.cs` (+ new partial `MainWindowViewModel.Formatted.cs`), `DocumentViewModel.cs` (+ partial `DocumentViewModel.Formatted.cs`), `src/LogLens.Gui/App.axaml.cs` or startup (stale cleanup)
- Test: `tests/LogLens.Gui.Tests/FormattedViewToggleTests.cs`

**Interfaces:**
- Consumes: Task 6 `FormattingSession`, Task 2 `PositionMap`, Task 8 commands/settings.
- Produces:
  - `DocumentViewModel.FormattedFrom : DocumentViewModel?` (the source tab VM when this VM shows a formatted copy) and `FormattingSession? Session`; `Title` = source title + `" · formatted"`.
  - Toggle on: `FormattingSession.Start(source.Document, Format, new FormatOptions(settings.Indent), limits)`; a new `DocumentViewModel` over `session.Copy` replaces the source VM **at the same index in `Tabs`** (the source VM stays alive, not disposed); scrolls so the formatted line `Positions.FormattedLineOf(source top line's start offset)` is on top. Toggle off: the source VM is put back, scrolled to `source.Document.LineAtOffset(Positions.SourceOffsetOf(formatted top line))`; the formatted VM is disposed and the session with `keepForReuse: true` (Task 6 keeps it only when complete). Closing the tab disposes both with `keepForReuse: false` (copy deleted).
  - Status format label becomes `"JSON (with comments)"` when `session.HasComments`.
  - `InsufficientSpaceException` → message dialog with its text; nothing changes.
  - Status: `Formatting P%` while running, `Formatted with errors (N)`, `Formatted view incomplete: disk full`, `Source changed — reformat (F5)` when `IsStale`.
  - `NextFormatErrorCommand`: next line starting `⚠ ` after the caret (wraps). `ReformatCommand`: rebuild the session, keep the position. `SaveFormattedAsCommand`: save dialog, copies the (complete) copy file to the chosen path; refused while formatting runs ("Wait until formatting completes").
  - Startup: `FormattingSession.RemoveStaleCopies()` once, in the background.
- [ ] **Step 1: Tests** (headless Avalonia as phase 3)
  - `Toggle_On_ShowsFormatted_TitleSuffix`: JSON file → tab title `x.json · formatted`, first rows `{`, `  "a": 1`.
  - `Toggle_KeepsPosition`: 10,000-record JSON array, scrolled to record 5,000 in the source (single line per record) → after toggle the top formatted line belongs to record 5,000 (±1 checkpoint scan, then exact).
  - `Toggle_Off_RestoresSource`; `Toggle_OffOn_ReusesCopy`; `CloseTab_DeletesCopy`.
  - `JsonWithComments_Label`.
  - `Toggle_DuringFormatting_Cancels` (*RF 5*): 200 MB JSON, toggle on then off within 100 ms → no exception, copy deleted, source VM intact.
  - `CloseTab_WhileFormatting_DeletesCopy` (*RF 5*).
  - `SourceReload_JsonMarkedStale_F5Rebuilds` (*RF 5*).
  - `InsufficientSpace_ShowsMessage` (*RF 4*).
  - `Search_FindAll_Filter_Work_OnFormatted`: search `"a"` finds the formatted line; filter shows matching formatted lines (non-JSON-Lines).
  - `NextFormatError_JumpsToErrorLine`; `SaveFormattedAs_WritesCopy`.
- [ ] **Step 2:** Run. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run the Gui test project. Expected: PASS.
- [ ] **Step 5:** Commit `feat(gui): formatted view toggle with position mapping`.

### Task 10: Studio — JSON Lines records (gutter, go to line, filter, find all, bookmarks)

**Files:**
- Create: `src/LogLens.Core/Viewing/RecordRowSource.cs`
- Modify: `src/LogLens.Gui/TextView/LogTextView.cs` (gutter labels), `DocumentViewModel.FindAll.cs`, `DocumentViewModel.Navigation.cs`, `FindAllViewModel.cs`, bookmark code (`LogTextView.Bookmarks.cs` / view model)
- Test: `tests/LogLens.Core.Tests/Viewing/RecordRowSourceTests.cs`, `tests/LogLens.Gui.Tests/JsonLinesRecordsTests.cs`

**Interfaces:**
- Consumes: Task 2 `RecordMap`, `ILineLabels`; Task 9 formatted VM.
- Produces:
  - `sealed class RecordRowSource : IRowSource, IDisposable` — ctor `(IRowSource matchingLines, RecordMap records)`; rows = every formatted line of each record that contains at least one matching line, records in order, the blank separator line after a kept record included except after the last; grows with `matchingLines` (live filter); `Version` follows `matchingLines.Version`.
  - `LogTextView.LineLabels : ILineLabels?` (styled property): when set the gutter draws `Label(documentLine)` (blank when null) instead of the 1-based line number; gutter width from the widest label seen.
  - Formatted JSON Lines VM: `LineLabels = session.Records`; status `record N / M` (N = source line + 1 of the top line's record); **Go to Line N** → `Records.FirstLineOfSourceLine(N − 1)` (message "Line N is not a record" when -1); filter → `RecordRowSource(FindAll.Results, Records)`; Find All items one per record (label = source line number, preview = first matching line); bookmarks stored by source line and shown on the record's first line.
- [ ] **Step 1: Tests**
  - `RecordRowSource_ExpandsMatchesToRecords`: records at 0(3 lines),4(3),8(3) with separators; matching lines {1, 9} → rows map to lines 0,1,2,3,8,9,10.
  - `RecordRowSource_GrowsLive`: append a match in a new record → rows grow, version unchanged.
  - `Gutter_ShowsSourceLineNumbers`: formatted JSONL of 3 records → gutter text at rows 0/1/4 = `1`/blank/`2`.
  - `GoToLine_UsesSourceLines`: Go to Line 3 → top row is the third record's first line.
  - `Filter_ShowsWholeRecords`: filter `error` on records where only record 2 has `"level": "error"` → the visible rows are record 2's full lines.
  - `FindAll_OneItemPerRecord`: two matches in one record → one item labelled with its source line.
  - `Bookmark_SurvivesToggle`: bookmark record 2 in formatted view, toggle off/on → bookmark on record 2's first line.
- [ ] **Step 2:** Run. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run Core + Gui test projects. Expected: PASS.
- [ ] **Step 5:** Commit `feat(gui): JSON Lines formatted view works per record`.

### Task 11: Studio — syntax colouring

**Files:**
- Modify: `src/LogLens.Gui/TextView/LogTextView.cs` and its shaping code (`ShapedLineCache.cs`), theme resources (`App.axaml`)
- Test: `tests/LogLens.Gui.Tests/SyntaxColouringTests.cs`

**Interfaces:**
- Consumes: Task 7 `ISyntaxColorizer`, `ColorSpan`, `TokenClass`.
- Produces: `LogTextView.Colorizer : ISyntaxColorizer?` (styled property); spans applied as foreground runs when a row is shaped (cached with the shaped line; invalidated when the colorizer changes); brushes per `TokenClass` from theme resources `LogLens.Syntax.<TokenClass>` with light and dark values; search highlights still drawn over colours; the formatted VM sets `JsonColorizer` / `XmlColorizer` by format; plain views keep `Colorizer = null`.
- [ ] **Step 1: Tests**
  - `Formatted_Json_KeysAndNumbersColoured`: the run for `"id"` uses the `Key` brush, `5` the `Number` brush (inspect the shaped line's runs).
  - `PlainView_NoColouring`.
  - `ErrorLine_ErrorBrush`.
  - `Colouring_DoesNotSlowScrolling`: 100 page jumps on a formatted 50 MB JSON, p95 draw ≤ the phase 3 budget (use the existing GUI benchmark helper's timing pattern, `TimeBudget` scale as phase 4).
- [ ] **Step 2:** Run. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run. Expected: PASS.
- [ ] **Step 5:** Commit `feat(gui): syntax colouring in the formatted view`.

### Task 12: Studio — Format Line panel

**Files:**
- Create: `src/LogLens.Gui/Views/FormatLinePanel.axaml(.cs)`, `src/LogLens.Gui/ViewModels/FormatLineViewModel.cs`
- Modify: `DocumentView.axaml` (dock the panel like Find All), `MainWindowViewModel.Formatted.cs` (`FormatLineCommand`), context menu (add *Format Line*)
- Test: `tests/LogLens.Gui.Tests/FormatLinePanelTests.cs`

**Interfaces:**
- Consumes: Task 7 `PayloadFormatter`, colorizers.
- Produces: `FormatLineViewModel` — `bool IsOpen`; `IReadOnlyList<string> Lines`; `string? Message` (`"No JSON or XML found on this line"`); follows the caret line while open (re-format on caret line change, off the UI thread, latest wins); read at most 16 MiB of the line; Copy copies all lines; available in any view (plain or formatted) when the feature is on.
- [ ] **Step 1: Tests**
  - `FormatLine_ShowsPayload`: caret on `… {"id":5} …` → panel lines `{`, `  "id": 5`, `}` coloured.
  - `FormatLine_NoPayload_Message`.
  - `FormatLine_FollowsCaret`.
  - `FormatLine_FeatureOff_Hidden`.
- [ ] **Step 2:** Run. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run. Expected: PASS.
- [ ] **Step 5:** Commit `feat(gui): Format Line panel`.

### Task 13: LogGen document modes, user guide, milestone check

**Files:**
- Modify: `tools/LogGen/LogGenOptions.cs`, `LogGenerator.cs`, `Program.cs` (`--format json-doc|jsonl|xml-doc`, `--single-line` for JSON)
- Modify: `docs/gui.md` (section "Formatted view": switching on/off, View As, records, Format Line, temp copies, limits), `README.md` (feature line under LogLens Studio)
- Test: `tests/LogLens.Core.Tests/LogGeneratorTests.cs` (add)

- [ ] **Step 1: Tests** — `JsonDoc_IsValidJson` (1 MB, parses with `JsonDocument`), `JsonDocSingleLine_HasOneLine`, `Jsonl_EachLineParses`, `XmlDoc_IsWellFormed` (`XmlReader` with DTD prohibited reads to the end).
- [ ] **Step 2:** Run. Expected: FAIL.
- [ ] **Step 3:** Implement and write the docs.
- [ ] **Step 4:** Run `dotnet test` (whole solution) three times. Expected: all pass each time.
- [ ] **Step 5:** Manual check: `loglens-studio` on a 2 GB single-line JSON from LogGen — toggle shows the first lines at once; record the time and the copy size in the commit message body.
- [ ] **Step 6:** Commit `feat(loggen): JSON, JSON Lines and XML document modes; docs: formatted view guide`.
