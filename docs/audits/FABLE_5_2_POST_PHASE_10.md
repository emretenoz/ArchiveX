# Independent Engineering Audit #1 — after Phase 10

Auditor: Claude Fable 5.2 (independent of the Phase 0–10 implementation workflow). Date: 2026-11-17.
This is a quality checkpoint, **not** a development phase: no Phase 11+ feature was implemented.

## 1. Purpose
Examine the software delivered through Phase 10 as it actually is (not as earlier reports describe it), find genuine defects,
fix what is confirmed and safely fixable, add regression coverage, and state plainly what was and was not verified.

## 2. Scope
All production projects (`ArchiveX.Domain`, `.Application`, `.Infrastructure`, `.Storage`, `.Indexing`, `.Preview`, `.App`), the
test projects, release scripts, CI workflow, packaging manifest and the documentation under `docs/`. Out of scope: features of
Phases 11–21, real user data, the installed preview package, certificate stores, pushing or merging.

## 3. Git baseline
| | |
|---|---|
| Baseline | `af3b298` (`main` = `origin/main`, working tree clean) |
| Audit branch | `audit/fable-5.2-post-phase-10` (created from `af3b298`, local only) |
| Other worktree | `.claude/worktrees/gifted-knuth-629236` on `claude/gifted-knuth-629236` (`9107fde`, based on Phase 7) — not touched. Its fix (idempotent `JobScheduler` disposal) is already contained in `main` in equivalent form. |
| Schema | 5 (five embedded migrations), as reported |

The reported baseline matched the repository: 962 tests; locally 941 passed / 21 skipped / 0 failed (CI reported 943 / 19: the
runner can create symbolic links, this machine cannot, so two more tests skip here).

## 4. Environment and toolchain
Windows 11 Pro 10.0.26300 (Turkish UI), .NET SDK 10.0.400, Windows PowerShell 5.1, Debug and Release builds, xUnit v3 on
Microsoft.Testing.Platform. Developer Mode is off (file-symlink tests skip). All runtime checks used synthetic data under
`%TEMP%\ArchiveX.Tests` and `%TEMP%\ArchiveX.Audit` with `ARCHIVEX_DATA_DIR`; the real `%LOCALAPPDATA%\ArchiveX` was never opened.

## 5. Components reviewed (audit inventory)
"Read" = every line read by the audit owner. "Delegated" = read in full by a read-only review agent with a bounded scope; every
finding taken from an agent was re-checked against the code by the audit owner before it was acted on or recorded.

| Component | Files | Trust boundary / main failure modes | Depth | Result |
|---|---|---|---|---|
| Owned folders, path policy | `Security/OwnedDirectory`, `SafeFileSystem`, `PathPolicy`, `NativeMethods` | junction/symlink redirection, TOCTOU, traversal, device/ADS paths | Read | sound; no finding |
| Managed import | `ManagedImporter`, `ImportRecovery`, `ImportBatchJobHandler`, `VaultLayout` | source/destination aliasing, partial copy, DB vs. vault disagreement | Read | AUD-005 |
| External launch | `ExternalOpen`, `LaunchPolicy`, `PreviewService.PrepareExternalOpenAsync`, `TemporaryCopies`, `ZoneIdentifier` | launching code, MOTW loss | Read | AUD-014 |
| Backup / restore | `DatabaseRestorer`, `DatabaseBackup`, `BackupStore`, `DatabaseHealthService`, `DatabaseProbe`, `LibraryMarkers`, `LibraryDatabase` | empty catalog, lost records, mixed files, restore loops | Read | AUD-001, 002, 015 |
| Job engine | `JobScheduler`, `RetryPolicy`, `SqliteJobStore` (part) | duplicate execution, disposal, shutdown | Read | AUD-003, 013 |
| App lifecycle | `App.xaml.cs`, `MainWindow` | start-up order, shutdown, unhandled exceptions | Read | AUD-003, 006, 013 |
| Diagnostics / redaction | `DiagnosticRedactor`, `DiagnosticsService` | leaking names, paths, hashes | Read | AUD-004, 005 |
| Catalog SQL, search, migrations, scanner | `Infrastructure/Catalog/*`, `Persistence/Sqlite*`, `Migrations/*`, `Indexing/*` | injection, paging, FTS, index drift, false "missing" | Delegated | AUD-003 corroborated; open items AUD-021…023, 027 |
| Preview, thumbnails | `ArchiveX.Preview/*`, preview view models and overlay | hostile files, leaks, stale results | Delegated | AUD-007, 009, 011; open AUD-016…020 |
| UI, MVVM, localization, settings store | `ArchiveX.App` view models/pages, `.resw`, `JsonSettingsStore` | async void crashes, thread affinity, misleading recovery UI | Delegated | AUD-006, 008, 010, 012; open AUD-026 |
| Release scripts, CI, packaging, versioning | `scripts/release/*`, `build.yml`, manifests, csproj | ignored failures, wrong artifacts, secrets, network | Delegated | no blocking defect; open AUD-024 |
| Test suite | 97 files, ~30 read, rest searched | false confidence, isolation, flakiness | Delegated (sampled) | open AUD-025 |

Not reviewed line by line by anyone: page XAML other than `MainWindow.xaml` and `RecoveryPage.xaml`, `Styles/Theme.xaml`,
`SyntaxTokenizer` internals beyond bounds, about 70 test files (searched, not read).

## 6. Methodology
1. Baseline: clean Debug build and the full suite on the untouched branch.
2. Read the highest-risk code first (file-system boundary, import, restore, start-up), tracing whole call chains.
3. For each suspicion: write a failing test or run a real-process experiment **before** changing code where practical; otherwise
   record it as inspection-level evidence.
4. Minimal fix, re-run the targeted tests, then the related classes, then the whole suite.
5. Evidence levels: **A** reproduced and regression-tested; **B** verified by targeted test/experiment; **C** supported by code
   inspection only; **D** hypothesis.

## 7–9. Findings

### 7.1 Register
| ID | Severity | Component | Summary | Evidence | Status | Commit | Test |
|---|---|---|---|---|---|---|---|
| AUD-001 | **High** | `DatabaseRestorer.Apply` | An I/O error after the restored copy is renamed into place runs the rollback: the old `-wal`/`-shm` are moved next to the *new* database and the restore is reported as "rolled back" | A | Confirmed — fixed | `88be422` | `RestoreFailureAfterRenameTests` (2 cases) |
| AUD-002 | Low | `DatabaseRestorer.Apply` | A restore that fails before the rename leaves `archivex.db.restoring` (database-sized) behind | A | Confirmed — fixed | `88be422` | same class (1) |
| AUD-003 | Medium | App start-up, job engine, import recovery | No single-instance guard: a second process on the same data folder "recovers" the live session | A (real processes) | Confirmed — fixed | `c72e234` | `DataFolderLockTests` (6) + real-app check |
| AUD-004 | Low | `DiagnosticRedactor` | A name containing an apostrophe followed by a space ends the redacted path early; the rest of the path is exported | A | Confirmed — fixed | `474f476` | `RedactionTests` (+9) |
| AUD-005 | Low | `ImportBatchJobHandler` | The job error text (part of redacted reports) names the imported file | C | Confirmed — fixed | `474f476` | — |
| AUD-006 | Medium | View models, `App.UnhandledException` | Since Phase 10, a catalog write on a full drive throws `DatabaseFullException` (`IOException`); ten view-model filters only caught `DbException`, so the error escaped `async void` handlers and ended the process | C | Confirmed — fixed | `4199511`, `c72e234` | — (no App test host) |
| AUD-007 | Medium | `PreviewOverlay.OnPlayClick` | "Play" on a file that disappeared since the preview opened ends the process | C | Confirmed — fixed | `4199511` | — |
| AUD-008 | Medium | `Dialogs`, Recovery/Tasks/Sources/Collections pages | A second `ContentDialog.ShowAsync` (double click on Restore during validation) throws inside an `async void` handler | C | Confirmed — fixed | `4199511` | — |
| AUD-009 | Low | `Preview/Guard.Map` | The Media Foundation HRESULT test can never be true (`int & uint` → `long`); unsupported media is reported as "corrupt" | A | Confirmed — fixed | `6519dc5` | `GuardTests` (+2) |
| AUD-010 | Medium | `IncrementalCollection`, `LibraryPage.NavigatePreviewAsync` | "Next" at the last loaded row while a page is loading spins on the UI thread forever | C | Confirmed — fixed | `4199511` | — |
| AUD-011 | Low | `PreviewViewModel` | Overlapping `OpenAsync` calls and late animation / "load more" results can put one item's content under another's title | C | Confirmed — partially mitigated | `4199511` | — |
| AUD-012 | Low | `RecoveryViewModel.CancelScheduledRestoreAsync` | "Restore cancelled" shown without checking that the marker was removed | C | Confirmed — fixed | `4199511` | — |
| AUD-013 | Low | `App.OnMainWindowClosed` | The session was marked cleanly closed even when jobs were still running after the stop timeout | C | Confirmed — fixed | `c72e234` | — |
| AUD-014 | Low (hardening) | `LaunchPolicy` | `.rdp`, `.wsb`, `.iqy/.dqy/.oqy/.rqy`, `.xla/.xlam/.ppa/.ppam` were refused neither by the list nor by `AssocIsDangerous` | B (probe on this machine) | Confirmed — fixed | `daa758c` | `ExternalOpenSecurityTests` (+6) |
| AUD-015 | Informational | `LibraryDatabase` comment, ADR-076 text | The start-up retry window is ≈ 6 s, documented as ≈ 3 s | C | Fixed (text) | `daa758c`, docs commit | — |
| AUD-016 | Low | `ThumbnailService` | Environment-dependent failures (codec missing → `NotSupported`, out of memory → `TooLarge`) are stored permanently in the negative cache; installing the codec later does not bring thumbnails back until the cache is cleared | C | Confirmed — open | — | — |
| AUD-017 | Medium (impact unverified) | `ImagePreviewProvider`, `PreviewImages` | Multi-frame images (≤ 32 MiB) are handed to XAML undecoded; the preview pixel limits are not applied on that path | C for the bypass, D for the effect | Unverified | — | — |
| AUD-018 | Low | `ThumbnailCache.TrimAsync/ClearAsync` | Run synchronously on the calling (UI) thread once the index is loaded | C | Confirmed — open | — | — |
| AUD-019 | Low | `TextPreviewProvider` | A session whose first load fails or is cancelled is not disposed (file handle until finalization) | C | Confirmed — open | — | — |
| AUD-020 | Low | `ThumbnailCache` | An entry that could not be deleted is still dropped from the index and the size total | C | Confirmed — open | — | — |
| AUD-021 | Low–Medium (duration unmeasured) | `SearchIndexWriter.RebuildAll` | The search-index rebuild is one uncancellable write transaction; other writers wait up to 30 s and then fail | C | Confirmed — open | — | — |
| AUD-022 | Low | `JobScheduler.EndFailedAsync` | A user cancel can be lost when the handler fails with a transient error while stopping | D | Unverified | — | — |
| AUD-023 | Low | `FolderScanner` | An empty mount point at a source root, or an exclusion added later, marks known files "Missing" (never deleted; heals on the next good scan) | D | Unverified | — | — |
| AUD-024 | Low | `Build-ArchiveXRelease.ps1` and related | `-Force` keeps stale files in the release manifest; the test summary is not validated; a trailing backslash inside a quoted argument breaks with spaces in `%TEMP%`; clean tree / timestamp are recorded, not enforced | C | Confirmed — open | — | — |
| AUD-025 | Low | Test suite | 14 classes capture `TestContext.Current.CancellationToken` once in a static field; some negative assertions rely on fixed sleeps; the WebP skip is derived from the code under test | C | Confirmed — open | — | — |
| AUD-026 | Low | `RecoveryViewModel`, list view models | Synchronous `File.Exists` per row and backup listing on the UI thread; several lists reload without a version check | C | Confirmed — open | — | — |
| AUD-027 | Informational | Catalog | Tag uniqueness and name sort use invariant casing (`ı`/`İ` are distinct from `I`/`i`); a scanned source can never be unregistered; resumes consume retry attempts; a file renamed on disk keeps its old display name | C | Accepted design tradeoff / record | — | — |
| AUD-028 | Informational | `DatabaseProbe`, `MigrationRunner` | A missing or zero-length database file is treated as a new library even when backups, a vault or a data-version marker show that a library existed | C | Design tradeoff — recommendation | — | — |
| AUD-029 | Informational | Versioning | The app version is still `0.1.0-preview` although the schema moved to 5 after the installed preview (already recorded as open in `PROGRESS.md`) | C | Deferred — recorded | — | — |

Counts (29 entries) — confirmed and fixed: 1 High, 5 Medium, 8 Low (AUD-011 only partially; AUD-014 is a hardening),
1 Informational. Confirmed, open: 8 Low (AUD-016, 018, 019, 020, 021, 024, 025, 026; AUD-021 may be Medium once measured).
Unverified hypotheses: 3 (AUD-017, 022, 023). Informational records: 3 (AUD-027, 028, 029). No Critical finding.

### 7.2 The findings that matter most

**AUD-001 — a failed bookkeeping write turned a completed restore into silent catalog damage (High, Level A).**
- *Where:* `DatabaseRestorer.Apply`, the single `catch` around the whole sequence.
- *Preconditions:* a scheduled restore; a `-wal` next to the current database at start-up (the previous session was killed or
  crashed — the usual reason to restore); an `IOException`/`UnauthorizedAccessException` after the rename, i.e. while
  `restore-journal.json` or `restore-outcome.json` is written (drive full after copying a database-sized file, a marker file
  held by another program).
- *What happened:* the handler assumed nothing had been committed and "put everything back". The live name was already taken
  by the restored copy, so only the old `-wal` and `-shm` were moved back. SQLite opens a `-wal` it finds next to a database
  whatever the file header says and replays its frames.
- *Reproduction:* `RestoreFailureAfterRenameTests`, observed failing before the fix. A diagnostic run showed
  `succeeded=False … "rolled back"`, a 494 KB old WAL next to the restored file, and 42 tags in a catalog whose backup held 2:
  forty rows of the replaced catalog had been merged page-wise into the restored one. `integrity_check` still said `ok`, so
  nothing would have warned the user. The preserved copy, in turn, had lost the transactions that lived only in that WAL.
- *Root cause:* one rollback path for failures on both sides of the commit point, written before the journal's "Committed"
  phase existed as a distinct step; the existing tests simulate *kills* at every step (a non-I/O exception that bypasses the
  handler), never an I/O error after the rename.
- *Fix:* the rename is the point of no return. Later failures are logged; the outcome is success; the previous files stay
  together in `library\preserved`. Outcome-file writes are best effort everywhere. A journal left at "Copying" is still
  resolved correctly at the next start by the existing evidence-based logic (covered by the new test).
- *Residual:* without a `-wal` the old behaviour "only" misreported an applied restore as rolled back; that is fixed too.

**AUD-003 — two processes on one library (Medium, Level A).**
- *Evidence:* two real `ArchiveX.exe` processes on one isolated data folder both ran; the second logged "The previous ArchiveX
  session did not close the library cleanly", ran import recovery and job reconciliation against the live session.
- *Impact (by reading, corroborated independently by the catalog review):* running jobs of the first process are marked
  interrupted and automatic ones re-queued and executed a second time; `ImportRecovery` closes the first process's unfinished
  imports and tries to delete its staging files; two concurrent scans of one folder can mark existing files "Missing"
  (`seen_scan` is written unconditionally). No path to deletion of user files or catalog rows was found.
- *Root cause:* every start-up step assumes exclusive ownership; nothing established it.
- *Fix:* `DataFolderLock` + `SingleInstance` (see `docs/ARCHITECTURE.md` §3). Verified with real processes: second launch exits
  with code 0 and creates neither a log file nor a database connection; another data folder is unaffected; the next start
  after a clean exit and after `Stop-Process -Force` owns the folder again.
- *Residual:* the window-activation signal is best effort; a data folder on a share that ignores share modes is not protected.

**AUD-006 — a full drive ended the process from most pages (Medium, Level C).**
Phase 10 classified `SQLITE_FULL` as `DatabaseFullException : IOException` in `SqliteExecutor.WriteAsync`. Before that change
the same condition surfaced as `SqliteException` (a `DbException`), which the view models caught. Ten filters were not updated,
so "Dismiss" on the Recovery page, creating a tag, queuing an import and similar actions threw into `async void` handlers; the
`UnhandledException` handler logged and let the process terminate — taking every running job with it. Fixed twice over: the
filters now include `IOException`, and the application-level handler keeps the process alive for operational error types.
*Not reproduced at runtime* (no test host for the App project; injecting `SQLITE_FULL` into the running app would need a test
seam in production code).

**AUD-007, 008, 010 — three more ways to end or freeze the process from the UI (Medium, Level C).** Each is a few lines:
file open outside the `try` in "Play"; a second `ContentDialog` on double click; a loop that awaited an already-completed task
while the real page request needed the same thread. All three are confirmed by reading only; the fixes are small and local.

### 7.3 Areas examined and found sound (no change made)
- **`OwnedDirectory`** — every folder below the anchor is opened by handle without `FILE_SHARE_DELETE`, reparse points are
  refused, deletes and renames go through the file's own handle with a final-path parent check. The junction tests
  (`OwnedDirectoryTests`, `OwnedFolderSecurityTests`, `RecoverySecurityTests`) pass. Path-based calls that remain
  (`File.Exists`, hashing a blob by path, `File.SetAttributes`) run inside a pinned folder and at worst read through a
  file-level link an attacker with write access to the vault planted; such an attacker can delete blobs anyway.
- **Import pipeline** — source opened read-only, size/time re-checked after the copy, independent re-read before finalizing,
  staging and blobs pinned, dedupe only against a re-hashed existing blob, catalog + journal committed in one transaction.
  A crash between finalize and commit leaves a complete verified blob without a catalog row (reused by the next import).
- **Launch decision** — repeated on the exact path handed to Windows, with content detection (PE) and `AssocIsDangerous`.
- **Mark-of-the-Web** — only the zone number is read and written; `HostUrl`/`ReferrerUrl` never stored.
- **Corruption gate** — the probe opens without pooling, `query_only`, no checkpoint on close; a damaged file is never written.
- **Start-up retry (historical issue 4.8)** — bounded (5 retries, ≈ 6 s), cancellable, logged; codes 5/6/10/14 and Win32
  32/33 are retried; `SQLITE_CORRUPT`/`NOTADB` are never retried; a permanent failure ends as a *storage* failure with the
  library closed — it cannot lead to a new empty database. `SQLITE_IOERR` also covers permanent sub-codes, which costs those
  cases the 6 s wait and nothing else. Left as designed.
- **Shutdown (historical issue 4.1)** — `JobScheduler.StopAsync/DisposeAsync/Dispose` are idempotent; the DI container still
  tracks the instance twice, which is now harmless. Real-app start/stop: exit code 0, no error in the log.
- **Interrupted restore (4.6)** — every kill point resolves to "finished" or "rolled back", never to an empty library
  (`BackupRestoreTests`, `ProcessKillTests` with real process kills).
- **Backup scope** — manifests say `catalog`, `IncludesFileContent = false`; the UI states it in the page and in the restore
  confirmation; missing vault files after a restore are counted and reported, never removed from the catalog.
- **SQL** — all values bound; FTS terms quoted; keyset paging consistent; migrations transactional, checksummed, future
  versions refused before any write (delegated review).
- **Network** — no `HttpClient`, socket, WebView or telemetry in `src`; the only outbound action is opening a fixed GitHub URL
  in the browser on a click.
- **Packaging** — capabilities limited to `runFullTrust` and `unvirtualizedResources`; no secrets or certificates tracked.
- **Localization** — 902 keys in each of `en-US` and `tr-TR` after this audit, no missing keys or placeholder mismatches
  (script-checked by the UI review before the one new key was added to both files).

## 10–12. Root causes, fixes, regression tests
Root causes in one line each: a commit point without a distinct failure policy (001); an ownership assumption nobody enforced
(003); an exception type changed without its consumers (006); `async void` handlers with narrow filters and no safety net
(006–008); a heuristic for a closing quote that real folder names violate (004); mixed signed/unsigned arithmetic (009).

New or extended tests (26 cases): `RestoreFailureAfterRenameTests` 3, `DataFolderLockTests` 6, `RedactionTests` +9,
`GuardTests` +2, `ExternalOpenSecurityTests` +6. Observed red before the fix: AUD-001, 002, 004, 009. AUD-003 was reproduced
with real processes rather than a failing unit test (the defect was the absence of a guard).

## 13. Performance effects
No hot path was changed. Start-up gains one file open and one named event. The redaction pattern gained one lookahead (diagnostic
export only; the pathological-input test still passes). `IncrementalCollection` returns an existing task instead of a new
completed one. The Phase 8 benchmarks were **not** re-run: none of the measured code changed. The ≈ 9.6 s → 0.13 s dashboard
figure and the other Phase 8 numbers were not independently re-measured in this audit.

## 14. Security implications
Improved: second-process interference removed; redacted exports no longer leak names after an apostrophe; ten more
author-controlled file types refused by "Open with". Unchanged and still true: in-process decoders are not sandboxed; the launch
list is a block list; logs contain full paths; no encryption at rest (`docs/SECURITY.md` §9).

## 15. Reliability implications
Improved: restore cannot mix database generations after a late I/O error; a failed restore frees its temporary copy; a full
drive, a vanished media file or a double click no longer end the process; the clean-shutdown marker is truthful.
Process-kill resilience is tested; **power-loss durability is not** (it depends on the drive honouring flushes).

## 16. Remaining risks

### 16.0 Priority for Phase 11: the UI layer has no automated tests
This is the audit's most important structural finding and is carried into the Phase 11 plan as its first task and as an
acceptance criterion (`docs/MILESTONES.md`, Phase 11). `ArchiveX.App` — every view model, page, `IncrementalCollection` and the
dialog helper — is exercised by no test project. Consequences already seen: AUD-006 (a Phase 10 change of an exception type
broke ten error filters without any test noticing), and the fact that seven of this audit's fixes (AUD-006, 007, 008, 010, 011,
012, 013) are verified by reading and by build only. Phase 11 rewrites this layer; doing so without a test host would repeat
the pattern at larger scale. Minimum before the redesign starts: a CI-run test project for the view models and regression tests
for AUD-006…008 and AUD-010…012.

### 16.1 Open and unverified register entries
The open (AUD-016, 018, 019, 020, 021, 024, 025, 026), unverified (AUD-017, 022, 023) and informational (AUD-027, 028, 029)
rows of §7.1 are **kept as records**. Approving, pushing or merging this branch does not close them; each stays until it is
fixed, disproved by a test, or explicitly accepted. In order of suggested priority:
1. AUD-017 — verify what XAML does with a huge multi-frame image; apply the pixel limits or drop animation above them.
2. AUD-021 — measure the search-index rebuild on a large catalog; batch it or take the scan/import locks.
3. AUD-016 — do not persist `NotSupported`/`TooLarge` in the thumbnail negative cache (or key it by codec state).
4. AUD-024 — make `-Force` clean the output folder and fail when the test summary is empty.
5. AUD-028 — when the database is missing but backups or a vault exist, ask instead of silently creating an empty library.
6. AUD-011 (rest), 018, 019, 020, 022, 023, 025, 026 — small, local.

## 17. Unreviewed or incompletely reviewed
- Runtime behaviour of WIC / Windows.Data.Pdf / Media Foundation with hostile input beyond the existing corpus tests.
- MSIX install, upgrade and uninstall were not executed (the installed preview package was deliberately left alone).
- GitHub Actions had not run when the audit work ended; after the owner's approval the branch was pushed and merged and CI passed (§20.3).
- Page XAML and about 70 test files were searched, not read.
- AUD-006…008, 010…013 are verified by reading and by build only.
- Catalog/SQL conclusions rest on a delegated full read plus spot checks by the audit owner.

## 18. Overall engineering assessment
The core data paths are careful: content-addressed import with independent verification, handle-pinned owned folders, a
never-write-to-damage gate, evidence-based restore recovery with real process-kill tests, bound SQL everywhere. The defects
found cluster at the edges of that core: the one place where a commit point lacked its own failure policy, the unstated
assumption of exclusive ownership, and the UI layer, where `async void` handlers with narrow exception filters turn ordinary
operational errors into process termination. The UI layer has no automated tests at all, which is why a Phase 10 change in an
exception type went unnoticed there.

## 19. Recommendations
- Give the App project a test host (or move view models into a testable assembly) before Phase 11 reshapes the UI.
- Treat every "point of no return" as a place that needs its own test with an *I/O error*, not only a kill.
- Keep the application-level exception net, but prefer catching in the view model so the user sees a message.
- Resolve the open rows of §16 in the order given; none blocks Phase 11.

**Recommendation: ready to continue Phase 11 with documented limitations.**

## 20. Verification record and commit summary
| Layer | What ran | Result |
|---|---|---|
| 1 Targeted | new and related test classes during each fix | green after each fix |
| 2 Component | `BackupRestoreTests`, `ProcessKillTests` (real kills), `RecoverySecurityTests`, `StartupIntegrityTests`, diagnostics, redaction | 48 + 183 + 8 passed |
| 3 Full suite (Debug) | `dotnet test --solution ArchiveX.sln` twice | **988 total, 967 passed, 0 failed, 21 skipped** (baseline 962 / 941 / 0 / 21) |
| 4 Opt-in | `RecoveryEnduranceTests` with `ARCHIVEX_STRESS=1` | 6 of 6 passed |
| 5 Release pipeline | `Build-ArchiveXRelease.ps1` into a scratch folder | passed: 0 warnings / 0 errors, 988 / 967 / 0 / 21, MSIX and artifacts verified |
| CI (GitHub Actions) | run 44085828937 on `5f5d40c` after push and fast-forward merge | success: 988 total, 969 passed, 0 failed, 19 skipped; package and artifacts verified |
| Real app | two instances, restart after clean exit and after a forced kill, isolated data folders | exit code 0 each time; no error in the logs |

Skips (21, unchanged): 15 opt-in benchmark/stress/endurance tests, 3 installed-upgrade fixture steps, 3 file-symlink tests
(Developer Mode off). One further machine-dependent skip exists on some CI images (WebP codec).

### 20.1 Release pipeline and opt-in runs
- **Release pipeline** (`scripts\release\Build-ArchiveXRelease.ps1 -OutputDirectory <scratch>`, on commit `daa758c`, clean tree):
  clean Release build with `-warnaserror` succeeded (0 warnings, 0 errors); full suite in Release
  `total=988, failed=0, succeeded=967, skipped=21`; unsigned MSIX `ArchiveX_0.1.0.0_x64_unsigned.msix` (63.3 MB) built; package
  verification passed (unpacks, manifest `ArchiveX 0.1.0.0 x64`, capabilities within policy, write virtualization disabled,
  446 files, no forbidden content); `SHA256SUMS.txt` and `release-manifest.json` generated and re-verified by
  `Test-ArchiveXReleaseArtifacts.ps1`. Output was written outside the repository and nothing was signed, installed or published.
- **Opt-in endurance** (`ARCHIVEX_STRESS=1`, `RecoveryEnduranceTests`, Debug, run because the restore path changed):
  6 of 6 passed (backup → validate → restore cycles, interrupted imports, real kills during commits, backups during scans).
- **Not run:** the 1,000,000-item stress and the Phase 8 benchmarks (no measured code changed), the installed-upgrade fixture
  (would touch the installed preview package), GitHub Actions (nothing was pushed).

### 20.2 Commits on `audit/fable-5.2-post-phase-10`
| Commit | Subject |
|---|---|
| `88be422` | Audit AUD-001/002: a failure after the restored database is in place no longer runs the rollback |
| `474f476` | Audit AUD-004/005: redacted reports no longer leak names after an apostrophe |
| `c72e234` | Audit AUD-003/006/013: one process per data folder; operational UI errors no longer end the process |
| `6519dc5` | Audit AUD-009: Media Foundation failures are reported as "not supported", not "corrupt" |
| `4199511` | Audit AUD-006..012: UI paths that ended the process or misreported an outcome |
| `daa758c` | Audit AUD-014: refuse connection, query, sandbox and add-in files in "Open with"; retry window comment |
| `7b8dd21` | docs: independent audit #1 after Phase 10 (report, findings register, documentation updates) |
| `5f5d40c` | docs: carry audit #1 into the Phase 11 plan (UI test infrastructure first); keep open findings as records |
| (later) | docs: record of the push, merge and CI result (§20.3) |

When the audit work ended, `main` and `origin/main` were unchanged at `af3b298` and nothing had been pushed or merged.

### 20.3 Push, merge and CI (after the owner's approval, 2026-11-17)
- `audit/fable-5.2-post-phase-10` pushed; `main` fast-forwarded `af3b298..5f5d40c` and pushed. No force-push, no merge commit.
- GitHub Actions run 44085828937 on `5f5d40c`: **success**. Clean Release build with warnings as errors (0 warnings, 0 errors);
  **988 tests: 969 passed, 0 failed, 19 skipped**; unsigned MSIX built; package verification (446 files, capabilities within
  policy, no forbidden content) and the separate artifact-verification job passed.
- The 19 skips are the 18 opt-in tests plus the WebP codec test (codec not installed on the runner). The three file-symlink
  tests that skip on the audit machine ran and passed on the runner.
- CI does not change the evidence level of the UI fixes: `ArchiveX.App` has no tests, on the runner or anywhere else (§16.0).

## 21. Follow-up in Phase 11 (2026-11-17, branch `phase-11-ui-ux-overhaul`)
Recorded by the Phase 11 work, not by the auditor. Statuses refer to the register in §7.1; entries not listed are unchanged.

| ID | Phase 11 status | Evidence |
|---|---|---|
| §16.0 (no UI tests) | **Addressed**: view models moved to `ArchiveX.Presentation` and tested on real libraries and services (ADR-081) | `tests/ArchiveX.Presentation.Tests` |
| AUD-006 | Fix kept; now **regression-tested** (disk full during favorite, tag creation, backup; list read failure) | `LibraryViewModelTests`, `RecoveryViewModelTests`, `ErrorTextTests` |
| AUD-007 | Fix moved into the view model (`TryOpenPlaybackStream`); **regression-tested** | `PlaybackTests` (3) |
| AUD-008 | Fix generalised (`DialogGate`); **regression-tested** | `DialogAndPumpTests` |
| AUD-010 | Fix kept (`IncrementalCollection` core rewritten without WinUI); **regression-tested**, including "Next" while a page is in flight | `IncrementalCollectionTests` (8) |
| AUD-011 | **Fixed** (rest): a late failure of an obsolete request replaced the newer preview or reopened a closed one — reproduced by a failing test before the fix | `PreviewRequestTests` (6) |
| AUD-012 | Fix kept; **regression-tested** with a real scheduled restore | `RecoveryViewModelTests` |
| AUD-013 | Unchanged (app lifecycle; verified by reading and by real-app exit codes only) | — |
| AUD-016 | Open — out of scope (thumbnail negative-cache semantics belong to Phase 13) | — |
| AUD-017 | Unverified — deferred to Phase 13 (media) | — |
| AUD-018 | **Fixed**: `ThumbnailCache.TrimAsync/ClearAsync` run on the thread pool | code; existing cache tests |
| AUD-019 | **Fixed**: a text session whose first load fails or is cancelled is disposed before the error propagates | code (failure path by reading; normal path by the existing text tests) |
| AUD-020, 021, 022, 023, 024, 025 | Open — out of scope for a UI phase | — |
| AUD-026 | **Fixed**: Recovery reads backups, restore markers, retention and file presence off the UI thread; overlapping loads keep the newest result; Dashboard reads backups off the UI thread | `RecoveryViewModelTests`, `UiThreadDisciplineTests` |
| AUD-027, 028, 029 | Records — unchanged | — |

## 22. Follow-up in Phase 13 (2026-11-18, branch `phase-13-media-intelligence`)
Recorded by the Phase 13 work, not by the auditor.

| ID | Phase 13 status | Evidence |
|---|---|---|
| AUD-017 | **Bypass confirmed by reading and fixed** (ADR-096): the pre-Phase-13 code checked only "more than one frame" and "≤ 32 MiB" before handing the original bytes to XAML; now every frame's declared size, the GIF logical screen and the frame count are checked, and a frame WIC cannot describe disables animation (found while writing the test: a 60,000² frame makes WIC throw an arithmetic overflow). **Effect inside XAML not reproduced** (no real-app run with the old code), so the original severity stays unverified | `AnimationLimitTests` (3) |
| AUD-016 | **Partly addressed**: thumbnail generator version 2 retires all earlier negative entries once (so a codec installed since then is picked up); the rule that environment-dependent failures are cached permanently is unchanged — open | `ThumbnailService.GeneratorVersion` |
| Others | Unchanged by Phase 13 | — |
