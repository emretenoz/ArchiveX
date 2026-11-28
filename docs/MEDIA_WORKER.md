# Decoder worker (Phase 13.1)

ArchiveX decodes untrusted image, audio and video files in a separate, restricted process: `ArchiveX.MediaWorker.exe`.
A decoder bug triggered by a hostile or damaged file can crash, hang or exhaust that process; it cannot take ArchiveX, its
database or its open windows with it. This document describes what runs where, the protocol, the restrictions and what is
still decoded inside ArchiveX. Decisions: ADR-097 (updated), ADR-099 … ADR-103 in [DECISIONS.md](DECISIONS.md).

## 1. What runs in the worker

| Work | Where | Notes |
| --- | --- | --- |
| Image facts (size, orientation, frames) | worker | WIC |
| Image preview (≤ 4096 px, ≤ 16.7 MP) | worker | WIC; ArchiveX receives a BGRA pixel buffer |
| Image thumbnails (all sizes, library grid and details) | worker | WIC |
| Animated GIF frames | worker | composited in the worker (disposal, offsets, delays); ArchiveX re-encodes them as its own GIF |
| Audio/video facts (duration, codecs, tags) | worker | Media Foundation + shell property store |
| Audio covers (ID3 APIC, FLAC PICTURE, MP4 `covr`) | worker | bounded readers + WIC |
| Video poster frames and shell thumbnails | worker | referenced copies: shell (`StorageFile.GetThumbnailAsync`), see §4; vault copies and videos the shell has only an icon for: Media Foundation Source Reader over the passed handle (Phase 13.2, ADR-104) |
| Matroska, ASF and HEIF container metadata | worker | bounded managed walkers (Phase 13.2, ADR-106) |
| Media analysis (facts, EXIF/XMP/IPTC, fingerprints) | worker | `IMediaAnalyzer` → `IsolatedMediaAnalyzer` |
| PDF page count and page sizes | worker | `Windows.Data.Pdf`; the user's password crosses the pipe in memory only |
| PDF page renders (preview) and PDF thumbnails | worker | one request per page; ArchiveX keeps no parsed document and no file handle between pages |

All of these go through `MediaWorkerPool` (`src/ArchiveX.Preview/Isolation`). Registration: `AddArchiveXPreview()` uses
`MediaDecoding.Worker` by default and the app never selects anything else. `MediaDecoding.InProcess` exists for tests and the
before/after benchmark only. **There is no fallback:** when the worker cannot be used (missing executable, start failure,
breaker open) the request fails as "not available"; ArchiveX never decodes the file itself instead.

## 2. What still runs inside ArchiveX (honest list)

| Path | Why it stays | Mitigation |
| --- | --- | --- |
| Audio/video **playback** (`MediaPlayerElement`, Media Foundation) | The player needs the stream in the UI process; playback starts only when the user presses Play | Shared read-only stream opened by ArchiveX; no automatic playback |
| XAML decoding of thumbnails and animations | XAML decodes **ArchiveX-encoded** PNG/JPEG/GIF only (re-encoded from worker pixels), never the original file | The parent's own WIC encoder output |
| `FileTypeDetector` header sniffing | Reads at most the first bytes with managed code to pick a decoder; no native parsing | Bounded, managed, fuzz-tested since Phase 5 |
| Text, Markdown, JSON, CSV, log previews | Managed code with byte and line limits | ADR-037 |
| Content extraction for search (text formats) | Managed readers with limits | Phase 12 limits |

Playback is the only path where Windows parses an original media file inside ArchiveX; it starts only on an explicit Play (ADR-102).

## 3. Process start and restrictions

Started by `WorkerProcess.StartAsync` with `CreateProcessAsUser`/`CreateProcess`:

| Restriction | How | Verified by |
| --- | --- | --- |
| Low integrity | Duplicated user token with the Low mandatory label (`S-1-16-4096`); if Windows refuses, the worker runs at the user's level and `WorkerRestrictions.LowIntegrity` is false (logged) | `WorkerContainmentTests` reads the worker token's integrity RID with `GetTokenInformation` |
| Writes into user folders refused | Consequence of Low integrity (no write-up) | test: worker tries to write into a test folder → denied, file absent |
| Job object | Suspended start → `AssignProcessToJobObject` → resume. `KILL_ON_JOB_CLOSE`, `DIE_ON_UNHANDLED_EXCEPTION`, per-process commit limit (1.5 GiB), active-process limit, UI limits (clipboard read/write, system parameters, display settings, global atoms, log-off) | `IsProcessInJob` from outside; memory test allocates 4× the limit and dies |
| No child processes | `PROC_THREAD_ATTRIBUTE_CHILD_PROCESS_POLICY` = restricted | test: worker starts `whoami.exe` → refused; no children seen via `NtQueryInformationProcess` |
| Mitigations | Extension-point DLLs disabled, no image loads from remote locations | recorded in `WorkerRestrictions` |
| Inherited handles | Exactly three (pipe in, pipe out, NUL for errors) via `PROC_THREAD_ATTRIBUTE_HANDLE_LIST` | by construction |
| Environment | Minimal explicit block (system paths, TEMP, profile folders); no `ARCHIVEX_*`; `DOTNET_EnableDiagnostics=0` (no debugger/profiler/EventPipe endpoint) | test reads the worker's environment names |
| No console | `DETACHED_PROCESS` (a console host would be a child process, which the policy blocks) | test: `GetConsoleWindow()` is null |
| No network code, no database, no settings | The worker project references only `ArchiveX.Preview` (architecture test) | `ArchitectureTests` |

**Not done (evaluated):** an AppContainer or restricted token with deny-only SIDs would also stop the worker from *reading* the
user's other files. Media Foundation, the shell property store and WIC codecs installed from the Store need COM activation and
access that an AppContainer without broad capabilities does not have; the low-integrity process can still read files the user
can read. This is the main residual risk (SECURITY §9.1). The worker never opens paths itself (see §4), but code execution inside
it could.

## 4. File access

ArchiveX opens the file (`SafeFileSystem.OpenFileForReading`): `FILE_FLAG_OPEN_REPARSE_POINT`, refusing directories, reparse
points (links, junctions, cloud placeholders), offline and recall-on-open files unless the user allowed online-only downloads.
The handle is duplicated into the worker with `GENERIC_READ | SYNCHRONIZE | FILE_READ_ATTRIBUTES` only. The worker reads the
handle; it does not open the path. For the two shell operations that only take a path (video thumbnails, shell properties), the
worker first checks that the final path of its handle equals the requested path (`SafeFile.EnsurePathMatchesHandle`), so a file
swapped after ArchiveX opened it is refused. After every answer ArchiveX checks size and time again (`ChangedDuringRead`).

## 5. Protocol

Anonymous pipes created by ArchiveX (`CreatePipe`); no named endpoint exists, so no other process can connect or pretend to be
the worker. The worker first sends Hello (protocol version + its own process id, which must match the started process).

Frame: magic `AXMW`, version 1, operation (u16), request id (u32), length (u32), payload.

| Limit | Value |
| --- | --- |
| Request | 64 KiB |
| Response | 140 MiB |
| JSON part | 1 MiB, depth 8, fixed DTO types only |
| Pictures per response | 2,000; each ≤ requested edge and pixels; length = w × h × 4 exactly; ≤ 32 M pixels total |
| Operations | closed set (`WorkerOperation`); unknown operations are refused before the payload is read |

Any violation (bad magic or version, oversized or truncated frame, wrong request id, wrong answer operation, impossible picture,
trailing bytes, malformed JSON) ends the worker and fails the request as `Corrupt`. Text values from the worker are cleaned
again in ArchiveX (`WorkerResults.Clean`: lengths, ranges, control characters, enum values); the media category is ArchiveX's own.

## 6. Failure handling

| Event | Result |
| --- | --- |
| Worker crashes (any exit) | Request fails `Corrupt` ("the decoder stopped"); analysis records the file as **Damaged / decoder-crashed** so it is not retried on every start; next request starts a fresh worker |
| Worker hangs | Ended at the operation deadline + 5 s grace; request fails `TimedOut`; analysis records **TimedOut** |
| Caller cancels | Returns at once; the worker may finish within 1 s and is then reused, otherwise it is ended |
| 6 failures within 60 s | Breaker: decoding pauses 30 s; requests fail fast as "not available"; analysis skips files (not recorded) and retries later |
| Executable missing / start refused | "not available"; the breaker counts it |
| ArchiveX exits or crashes | The job handle closes; Windows ends every worker (`KILL_ON_JOB_CLOSE`) |
| Idle | Workers exit after 60 s idle |

Pool size: `clamp(logical CPUs / 4, 2, 4)` workers, one request each at a time. Logs carry no paths or names, only the event.

## 7. Packaging

`ArchiveX.App` references `ArchiveX.MediaWorker`; the worker exe, dll, `runtimeconfig.json` and `deps.json` sit next to
`ArchiveX.exe` in unpackaged builds and in the MSIX. `Test-ArchiveXPackage.ps1` requires them and forbids test executables
(`ArchiveX.MediaWorker.TestHost*`, `ArchiveX.CrashHelper*`, `*.Tests.dll`). The worker is framework-dependent like the app.

## 8. Tests

* `tests/Helpers/ArchiveX.MediaWorker.TestHost` — the real worker loop plus test-only operations (crash, hang, garbage, oversized,
  wrong id, wrong version, truncated, exit mid-answer, bad picture, too many pictures, huge JSON, memory hog, child process,
  file write, environment report). Referenced only by `ArchiveX.Preview.Tests`.
* `WorkerContainmentTests` — every failure above against real processes; restrictions read with Windows APIs from outside.
* `IsolatedProviderTests` — previews, thumbnails, GIF re-encoding, corrupt files, decompression bombs, audio analysis, links,
  offline placeholders, changed files, all through the production worker.
* Every existing preview, thumbnail and media-analysis test now runs through the worker (`AddArchiveXPreview()` default).

## 9. Performance

See [PERFORMANCE.md §17](PERFORMANCE.md).

## Check #2 remediation (2026-11-28)
The worker fails closed (ADR-160): no start without low integrity, child-process block, mitigation policy and job UI limits; a pool
disposed during a start ends that worker. "Decoder paused" or "could not start" is never cached as "not supported" (CHECK2-011).
See [CHECK_2_REMEDIATION.md](audits/CHECK_2_REMEDIATION.md).
