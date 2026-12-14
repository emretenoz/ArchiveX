# Check #2 — Independent final audit and V1 release readiness

Auditor: Claude Fable 5.2, independent of the Phase 0–20 and V1 UI Redesign work. Date: 2026-11-28.
This file and `check2-probes/` are **untracked**; nothing was committed, pushed, installed, signed or published, and no
production source was changed.

**Decision: NO-GO for a public V1 release.** Four High findings are open (CHECK2-001, 002, 003, 032), and several items the
milestone itself requires have no evidence yet (clean-machine install, two-PC LAN test, real removable storage, live
accessibility verification, production signing). The file-operation core held up well under adversarial reading and
testing, with one exception: a narrow but reproduced path where Roll back permanently deletes the only remaining copy of
a file (CHECK2-032). Details in §19–§23.

## 1. Verified baseline

| Claim | Result |
|---|---|
| `main` = `origin/main` = `d0f9c50`, clean tree | Verified (`git rev-parse`, `git status`) |
| V1 UI Redesign integrated | Verified (`8f2745c`, `bd222ee` in history) |
| 2,301 tests, 49 skipped | Verified: local Release pipeline, **2,301 total / 2,252 passed / 49 skipped / 0 failed** |
| Last local Release pipeline passed | Reproduced: clean build with `-warnaserror`, unsigned MSIX built and verified (64,978,444 bytes, 457 files), 185 s |
| App version `0.1.0-preview`, package `0.1.0.0` | Verified (release manifest, `AppxManifest.xml`) |
| Database schema 13 | Stated by the docs and by the schema-13 code paths I read; the migration chain itself is covered in §12 |
| No stable public release | Consistent with the repository; nothing found to the contrary |

Environment: Windows 11 Pro 10.0.26300 (Turkish UI), .NET SDK 10.0.404, one NTFS NVMe volume, not elevated, no removable
drive, no second PC, no 200 % display, no clean VM.

## 2. Scope
The 16 items of the Check #2 milestone (`docs/MILESTONES.md`), with priority on data loss, security boundaries and recovery:
file operations and undo (Phases 19–20), SQLite and migrations, media worker, plugins, device sync, multi-storage,
UI/accessibility/localization, packaging and dependencies, and every finding of the first audit
(`FABLE_5_2_POST_PHASE_10.md`). Milestone rule applied: *any open data-loss, security or data-integrity finding of high
severity means no-go.*

## 3. Methodology
1. Baseline: the official release pipeline, unchanged, output to a scratch folder.
2. I read the file-operation executor, Windows primitives, planner (copy/move/recycle, rename, undo), journal store and job
   handler in full, and wrote probes against the suspicions that survived reading.
3. Six read-only reviewers covered plugins, sync + multi-storage, media worker, SQLite/migrations + first-audit regression,
   UI/accessibility/localization, and general trust boundaries + packaging. I re-checked the main claims of each against
   the code before recording them; where I did not, the finding says "reviewer, not re-verified".
4. Probes ran in a copy of the tree outside the repository (`check2-probes/*.cs` are those files; drop them into the
   matching test project to re-run). Synthetic data under `%TEMP%\ArchiveX.Tests` only.

Evidence levels: **A** reproduced by a test or inspection of a built artifact; **B** confirmed by my own reading of the
code; **C** reported by a reviewer from reading, not re-verified by me; **D** hypothesis.

## 4. Tests executed
| What | Result |
|---|---|
| `scripts\release\Build-ArchiveXRelease.ps1` at `d0f9c50` | Passed (see §1) |
| `Integration…Check2AuditTests` (10 cases) | 6 failed = CHECK2-032, CHECK2-004, CHECK2-005; 4 passed (roll-back after a scan converges; undo never loses newer content) |
| `Plugins…Check2AuditTests` (13 cases) | Control valid; 12 executable export extensions accepted = CHECK2-002. My first run of this probe was a false pass (fixture lacked a required permission); the control case caught it |
| `Application…Check2AuditTests` (8 cases) | 7 failed = CHECK2-021, 022, 023 |
| `Bulk_rename_of_a_large_batch…` with `ARCHIVEX_STRESS=1` | Passed: 10,000 files planned in 1.04 s, renamed in 8.97 s (Debug) — matches PERFORMANCE §25 |
| `dotnet list package --vulnerable --include-transitive`, `--deprecated` | No vulnerable or deprecated package |
| MSIX content inspection | 4 executables, 0 `.pdb`, no test/sample content, capabilities `runFullTrust` + `unvirtualizedResources`; **no .NET runtime inside** (CHECK2-003) |
| NTFS vs. app comparison of Turkish `ı`/`İ` names | Consistent; no finding |

## 5. Tests not executed (and why)
- Installing the package, clean Windows 10/11 VM, upgrade from the distributed preview, uninstall — no VM; installing was not authorized.
- Two-PC LAN pairing and transfer — one PC.
- Removable drive, second physical disk, exFAT/FAT32, unplug during a move — no hardware; creating a VHD needs elevation.
- Real Recycle Bin, including the "too large" prompt and a drive with the Recycle Bin disabled — would change system settings.
- Narrator speech, high contrast, 200 % text and display scaling — need global settings changes, which were not authorized. A keyboard and UI Automation pass with Turkish screenshots was run later with the owner's permission (§25); everything it did not cover is unverified.
- The 1,000,000-item benchmarks and the Phase 8 benchmark script — not re-run; only the rename stress test was.
- GitHub Actions — not started (CLAUDE.md: only as agreed evidence).
- Power-loss durability — not testable here.

## 6–9. Findings

### Register (ranked)
| ID | Severity | Area | Summary | Evidence |
|---|---|---|---|---|
| CHECK2-001 | **High** | Catalog / UI | Items sent to "ArchiveX Trash" cannot be seen or restored; three dialogs promise they can | B |
| CHECK2-002 | **High** | Plugins | An exporter plugin may write a file with an executable extension and its own content into a user folder | A (manifest) + B (write path) |
| CHECK2-003 | **High** | Packaging | The package needs the .NET 10 runtime, does not contain it, and the install guide does not mention it | A (package) — not run on a clean machine |
| CHECK2-032 | **High** | File operations | Roll back of an interrupted **copy** permanently deletes the verified copy even when the original no longer exists | A |
| CHECK2-004 | Medium | File operations | A scan between a crash and Resume detaches the item (tags, collections) from the moved file | A |
| CHECK2-005 | Medium | File operations | Copy / cross-volume move of a file with Mark-of-the-Web resets its modified time; the catalog records the old one | A |
| CHECK2-006 | Medium | Security | Mark-of-the-Web is not applied when a vault item is copied out, nor to files received over LAN | C (vault path partly B) |
| CHECK2-007 | Medium | Sync | A metadata package can overwrite local names, tags, favourites without a conflict; the review shows counts only | B |
| CHECK2-008 | Medium | Sync | A paired device can end the ArchiveX process with one transfer offer (size overflow) | B |
| CHECK2-009 | Medium | Plugins | Disable / revoke while a session waits for a host slot is not seen; the plugin then runs with the old grants | B |
| CHECK2-010 | Medium | Plugins | An "update" from any author with the same id inherits enablement, grants and data; publisher change not shown | C (documented in part) |
| CHECK2-011 | Medium | Media worker | While the worker breaker is open (or the worker cannot start) every thumbnail is cached permanently as "not supported" | C |
| CHECK2-012 | Medium | Media worker | Low integrity silently falls back to the user's level; a compromised worker can read the profile and use the network | C (documented in part) |
| CHECK2-013 | Medium | UI | Enter confirms the destructive button in Delete tag, Delete collection, Apply sync import, Send files | B (`Dialogs.cs:121`), call sites C |
| CHECK2-014 | Medium | Localization | Turkish uses "Geri al" for both Roll back and Undo | B |
| CHECK2-015 | Medium | Localization | English internal error texts reach the Turkish UI in approve, sync-apply and plugin-update flows | C |
| CHECK2-016 | Medium | Accessibility | Fixed-width columns and a non-wrapping Duplicates header clip at large text sizes (static estimate) | C — needs live check |
| CHECK2-017 | Medium | UI / security | File names in file-operation previews are not neutralised (bidi override reorders a name in a confirmation) | C |
| CHECK2-018 | Medium | Release | Package version still `0.1.0.0` although the schema moved 4 → 13 since the distributed preview | B (known, open) |
| CHECK2-019 | Medium/Low | Sync | A received file is attached to whatever local item id the peer names, without a content check | C |
| CHECK2-020 | Medium/Low | Multi-storage | File-operation planning trusts the stored source state; a media swap that keeps the drive letter is unseen for up to minutes | C — hardware |
| CHECK2-021 | Low | Path policy | Device-namespace paths with mixed separators pass `PathPolicy.Check` | A |
| CHECK2-022 | Low | Path policy | A name ending in U+00A0 is trimmed and shares its neighbour's catalog key | A |
| CHECK2-023 | Low | Rename | A template can give an extensionless file an executable extension (`README` → `README.cmd`) | A |
| CHECK2-024 | Medium (unverified) | File operations | "Never deletes permanently" rests on shell behaviour never exercised: Recycle Bin disabled on a drive, oversized file prompt | D |
| CHECK2-025 | Low (unverified) | File operations | File ids are not stable on FAT/exFAT; identity checks may refuse valid resumes, undos and cross-volume moves there | D — hardware |
| CHECK2-026 | Low | Sync | Connection cap is racy; repeated `FileDone` reprocessed; revoke does not close outgoing sessions; 20 × 2 GiB inbox without a prompt | C |
| CHECK2-027 | Low | Accessibility | 22 unnamed progress indicators; row buttons without row context; two errors without live region; preview overlay takes arrow keys from sliders | C |
| CHECK2-028 | Low | Plugins / worker | Hardening calls fail open; reserved device names accepted as plugin ids; AppContainer profile folder outside the quota; worker start-up race can orphan a process | C |
| CHECK2-029 | Low | Release tooling | First-audit AUD-024 items all still present; Actions on floating tags; `cancel-in-progress` contradicts CLAUDE.md | C |
| CHECK2-030 | Low | Privacy | Redaction covers absolute paths only; `ARCHIVEX_FRAME_PROBE` honoured in Release and undocumented | C |
| CHECK2-031 | Informational | Docs | PRIVACY/PACKAGING/RELEASE still say "no network code"; PRIVACY is headed Phase 13; the About link points into a private repository | C |
| CHECK2-033 | Medium | Recovery | Restoring a catalog backup brings back old Pending jobs and file-operation journals; a Pending file operation then runs without a new approval | C |
| CHECK2-034 | Low/Medium | File operations | Approve → enqueue → set-job are three transactions; a failure between them leaves an operation that can be neither resumed nor discarded (and blocks any undo of its original) | C |
| CHECK2-035 | Low | Database | Missing database file still opens as a new empty library (AUD-028); `VerifyApplied` throws on a version ≤ 0 row; no `foreign_key_check` after migrating; failed migration writes a new full backup on every start; no WAL size limit | C |
| CHECK2-036 | Low | Jobs | A user cancel can be lost when the handler fails while stopping (AUD-022, now confirmed by reading) | C |

### High findings

**CHECK2-001 — Trash is write-only (High, level B).**
- *Code:* `trashed_utc` is set by folder removal with items (`SqliteSourceService.Storage.cs:445`), duplicate clean-up when
  the last location goes (`SqliteFileOperationStore.cs:578`) and sync deletions (`SqliteSyncCatalog.cs:1155`). It is cleared
  only by `ILibraryCatalog.RestoreFromTrashAsync`, which has **no caller** in `src`. None of the 19 destinations lists
  trashed items.
- *Violated:* `Sources_RemoveItemsText` ("…kept and can be restored… Adding the same folder again brings it back"),
  `FileOp_Preview_Recycle`, `Sync_ApplyDeletions`, FILE_OPERATIONS §1 "(restorable)". `Activity_source_restored` says the
  opposite of the dialog ("its items stay in Trash until restored").
- *Impact:* the items' tags, collections and descriptions become unreachable in three confirmed flows, with a dialog that
  told the user otherwise. Files on disk are untouched.
- *Reproduce:* tag files in a registered folder → Remove folder with items → add it again → look for the items and tags.
  (Not run in the live app; whether a rescan re-links trashed items is untested. Also untested: whether vault retention
  later removes blobs of trashed items — if it does, this becomes file loss.)
- *Fix:* a Trash view with Restore (the catalog method exists), or stop promising restore and un-trash on re-registration.
- *Regression test:* view-model test that a trashed item is listed and restored with its tags; text test tying the dialog
  wording to an existing command.

**CHECK2-002 — plugin export can produce an executable file (High, A + B).**
- *Code:* `PluginManifest.cs:182` `^[a-z0-9]{1,8}$` is the only rule for `fileExtension`; `PluginsPage.xaml.cs:198` shows the
  plugin's own `formatName` as the picker's type label; `PluginFeatures.cs:182–218` writes plugin-supplied text and moves
  it to the chosen path with `overwrite: true` and no Mark-of-the-Web.
- *Reproduced:* `Plugins.Check2AuditTests` — manifests declaring `cmd`, `bat`, `hta`, `ps1`, `vbs`, `js`, `lnk`, `url`,
  `reg`, `msi`, `scr`, `exe` are all valid.
- *Violated:* PLUGIN_SECURITY containment ("cannot write files outside its data folder"; export is the one sanctioned exit
  and it is not type-restricted).
- *Impact:* a malicious or compromised plugin (publishers are unsigned, CHECK2-010) labels its format "CSV spreadsheet",
  the user exports and opens the result, and plugin-chosen script runs as the user outside the AppContainer. Needs two
  user actions; no SmartScreen prompt because the file carries no zone.
- *Fix:* allow-list of inert data extensions; show the real extension in the picker; write a zone identifier.
- *Regression test:* the probe, inverted.

**CHECK2-003 — the package cannot start without a separately installed .NET 10 runtime (High for release, level A).**
- *Evidence:* in the MSIX built by the pipeline, `ArchiveX.runtimeconfig.json`, `ArchiveX.MediaWorker.runtimeconfig.json`
  and `ArchiveX.PluginHost.runtimeconfig.json` each require `Microsoft.NETCore.App 10.0.0`; the package contains no
  `coreclr.dll`, `hostfxr.dll` or `System.Private.CoreLib.dll`. `ArchiveX.App.csproj` sets
  `WindowsAppSDKSelfContained` only; worker and plugin host set `SelfContained=false`. `docs/INSTALLATION.md` §1 lists
  no .NET requirement. MSIX has no way to declare this dependency.
- *Impact:* on a Windows PC without the .NET 10 runtime the app does not start. Every machine it has run on so far has the
  SDK. **Not confirmed on a clean machine** — that test is the missing evidence.
- *Fix:* publish self-contained (all three executables), or document and check the prerequisite. Then the clean-VM test.
- *Regression test:* package check that fails when the runtime is neither bundled nor declared in the install guide.

**CHECK2-032 — roll-back deletes the only copy (High, level A; likelihood low).**
- *Code:* `FileOperationExecutor.CompensateTransferAsync`: the "original no longer exists → keep the copy" branch
  (line 819) applies to `CopyThenRecycle` only. For a plain `Copy` row the destination is verified as ArchiveX's own
  (file id + SHA-256) and removed with `DeleteOwnFile` (delete-on-close, not the Recycle Bin) under the comment "with the
  original still in place" — which is never probed.
- *Reproduced:* `Roll_back_of_an_interrupted_copy_keeps_the_copy_when_the_original_is_gone`: crash after the copy has its
  final name and before the journal's final step (row at `Prepared`, both files present) → original deleted → Roll back →
  row `RolledBack`, **destination gone, source gone**.
- *Preconditions:* an unexpected end inside the commit window of a copy (group commit widens it: up to 64 files are renamed
  before one journal transaction), the original then removed by the user or another program, and the user choosing Roll
  back. The same code runs when the original's drive is merely disconnected (no loss then, but the verified copy is
  discarded while its original cannot be checked).
- *Violated:* the executor's own contract ("never touches the only copy"), FILE_OPERATIONS §3 invariant 11 in spirit, and
  "the only permanent delete is of a file ArchiveX created" does not make this safe once the original is gone.
- *Fix:* before deleting a committed copy during roll-back, require the source to exist and match its recorded
  size/time/id; otherwise keep the copy and finish the row as kept ("original no longer there").
- *Regression test:* the probe.

### Medium findings (those I reproduced or confirmed)

**CHECK2-004 — scan between crash and Resume (A).** After a crash at `committed` or `source-removed` (cross-volume) or
`source-removed` (same-volume move between two registered folders), a scan of the folders before Resume catalogues the
moved file as a **new item**; Resume then ends the row `Blocked / CatalogConflict` ("The new path is already catalogued
for another entry"). The original item keeps its metadata and points at the old path (Missing, or still "Available" for a
recycled original until the next scan). Nothing blocks such a scan: scheduler locks exist only while a job runs
(`JobScheduler.cs:456–464, 700`) and watcher/scheduled scans check only for other scan jobs (`AutomationMonitor.cs:362`).
No file is lost; the user's tags and collections are detached from the file. Roll back in the same situation converges
(probe passed). *Fix:* refuse or defer scans of sources named by an unfinished file operation, or let Resume adopt the
scanner's new location into the original item. *Test:* the probe.

**CHECK2-005 — modified time lost with Mark-of-the-Web (A).** `FileOperationExecutor.cs:995–998` sets the write time and
then writes the `Zone.Identifier` stream, which updates the file's write time. Probe: source 2019-05-04, destination
2026-11-28. For a copy into a registered folder the catalog stores the *source* time for the new location, so catalog and
disk disagree at once. Affects every downloaded file. *Fix:* write the zone first, set the time last, record the time
read back from the file. *Test:* the probe.

**CHECK2-007 — metadata import (B).** `ThreeWay.cs:42`: a local value counts as "unchanged since an agreement" when it
equals `incomingBase`, a value read from the package. A package that names the current local value as its base therefore
gets `TakeIncoming` with no conflict; the review screen shows counts, not values. Applies to a paired device and to any
`.axmeta` file the user imports. Deletions stay opt-in. *Fix:* trust only bases this catalog recorded; show changed
values. *Test:* package with `base` = hash of the local description.

**CHECK2-008 — transfer offer overflow (B).** `LanSyncService.Receive.cs:43` accepts each `size` up to `long.MaxValue/4`;
`IncomingTransferRequest.TotalBytes` (`LanContracts.cs:198`) is a checked `Sum`. `OverflowException` is not among the
exceptions the app-level handler keeps alive (`App.xaml.cs:406`) nor in `HandleIncomingAsync`'s filter
(`LanSyncService.cs:374`). The reviewer traced first evaluation to the UI thread (`DeviceSyncPage.xaml.cs`), which I did
not re-trace; either way the offer is not refused as a protocol error. Needs a paired peer. *Fix:* cap the total in the
parser. *Test:* offer with five files of 2^61 bytes.

**CHECK2-009 — plugin revoke race (B).** `PluginService.cs:639–660`: the gate check precedes `_hosts.WaitAsync`;
`StopSessionsAsync` (721–729) sees only registered sessions. *Test:* hold both host slots, queue a third plugin, disable
it, release a slot; expect refusal.

**CHECK2-013, 014 (B).** `Dialogs.ConfirmAsync` defaults to the primary button; the safe variant exists
(`ConfirmConsequentialAsync`) and is not used for tag/collection deletion or sync apply. Turkish strings at
`tr-TR/Resources.resw:2213–2239, 2304–2307`.

The remaining Medium and Low rows are as stated in the register; each reviewer's file/line evidence is summarised in
§10–§17.

## 10. Security boundary assessment
- **Sound (read):** handle-based, reparse-aware file primitives; `OwnedDirectory`; launch policy (one shell-execute, decided
  on the final path, PE sniffing, block list); parameterised SQL and quoted FTS input; preset import (size cap, strict
  schema, re-validated destination); automation limited to tags/collections/favourites; no network code outside LAN sync;
  no user-supplied regular expressions.
- **Weak:** `PathPolicy.Check` (CHECK2-021, 022) — impact limited because the file-operation layer re-resolves paths, but
  the class does not keep its own contract; Mark-of-the-Web coverage (CHECK2-005, 006); plugin export (CHECK2-002);
  diagnostics redaction (CHECK2-030).

## 11. File-operation safety assessment
Read in full: executor, primitives, planners, store. What holds:
- No overwrite: every rename is `ReplaceIfExists = FALSE` through the file's own handle; staging is `CreateNew`.
- A source is recycled only after an independent re-read of the copy matched, and after re-checking destination identity
  and source size/time/id. Roll-back deletes only by recorded file id plus SHA-256.
- Journal steps are conditional on the step seen; the final step and the catalog change share one transaction.
- Undo plans only same-volume renames, re-checks id/size/time and that the old name is free; an in-place edit with a
  restored timestamp is renamed back with its **new** content intact (probe passed).
- Overlapping or aliased registered folders are refused at registration by path, resolved path and folder identity, so the
  duplicate clean-up cannot be pointed at one file through two paths by that route. (`VerifyDuplicateAsync` itself does
  not compare the file ids of the copy that goes and the copy that stays — worth adding as defence in depth.)

What does not hold or is unproven: CHECK2-032, 004, 005, 023, 024, 025, 033, 034; the documented residual time-of-check
windows (ADR-147) are real but small and end in the Recycle Bin, not in deletion. **One demonstrated path to permanent loss
of file content exists: CHECK2-032** (interrupted copy, original removed, Roll back). I found no other.
Irreversible operations are identified in the preview and, with power tools on, need an acknowledgement — enforced in the
dialog only, not in the view model (Low).

## 12. Database and migration assessment
By reading only (reviewer; I did not run controlled migrations on disposable databases, so "real historical records
survive" rests on the project's own `Schema6…13MigrationTests`, which passed in the baseline run):
- Schema 13 from 13 contiguous, checksummed scripts. Each migration is one IMMEDIATE transaction with its bookkeeping row;
  a checksum mismatch, gap or newer schema is refused before any write; a pre-migration backup is taken.
- Migrations 6–12 add tables, columns with satisfied defaults, indexes and triggers. Migration 13 rebuilds the two
  file-operation tables (create new, copy, drop child before parent, rename, recreate indexes). It cannot fail on real
  schema-12 rows: every such row has kind 1–3 and a NULL `reverses_operation_id`, so the new CHECKs pass and the partial
  unique index starts empty.
- `foreign_keys=ON`, `busy_timeout`, `synchronous=FULL` are set on every connection open, pooled reuse included.
- Restore: the first audit's High finding (AUD-001) is still fixed; no newer code moves `-wal`/`-shm` files.
- Weaknesses: CHECK2-033, 034, 035. Migration tests build "old" databases from the current scripts with 1–5 hand-inserted
  rows; there are **no checked-in fixtures from real historical builds** and no populated-every-table upgrade.
- Backups contain the catalog only — not `settings.json`, `workflows.json`, device keys or the plugin registry (by design;
  worth stating in the restore dialog).

## 13. Worker and plugin isolation assessment
- **Media worker:** no in-process fallback; explicit handle list; job with kill-on-close, memory and process limits;
  response validation with exact size arithmetic. Gaps: CHECK2-011 (failure caching), CHECK2-012 (integrity level is the
  only barrier and it degrades silently; read access and network remain), shell thumbnail handlers may run outside the job
  (hypothesis), behaviour inside an installed MSIX never observed.
- **ADR-149** (PDF test-host `TerminateProcess`): a **test-infrastructure** concern. The main app never loads
  `Windows.Data.Pdf`; the production *worker* performs the same teardown when an idle worker exits after a PDF, at no data
  cost, but exit codes are never read, so "no such event recorded" is not evidence. The workaround can hide exit-time
  crashes, deadlocks and undisposed pools in the Preview test assembly.
- **ADR-150** (large-PDF timing): a wall-clock assertion (`< 10 s`, 0.7–1.0 s alone, 8–15 s under load). Test reliability
  only; it says nothing about real PDFs.
- **Plugins:** AppContainer with no capabilities, no unsandboxed fallback, strict ZIP and manifest handling, per-call
  answer validation — all sound by reading, and the containment tests launch a real container. Gaps: CHECK2-002, 009, 010,
  028. Installed-MSIX behaviour and publisher authenticity remain unverified, as documented.

## 14. Device sync and multi-storage assessment
- **Sound:** P-256 identity under DPAPI; commit–reveal pairing bound to both keys with mutual confirmation; pinned mutual
  TLS; bounded frames; receive path with safe names, owned staging, offset checks, SHA-256 before a no-replace rename;
  every offer needs approval; scanner re-probes identity and treats unreachable storage as Offline.
- **Findings:** CHECK2-007, 008, 019, 026.
- **WSAENOBUFS:** thrown at the *test relay's* own bind (`LanTestKit.cs:159`). No product socket leak found by reading
  (one listener per session, all paths dispose). Classified as test-environment contention; the racy connection cap
  (CHECK2-026) is a separate, real product cause of the load-sensitive timeout test.
- **Multi-storage:** CHECK2-020, 025; everything involving real removable media is simulated only (`subst`, loopback
  share, scripted probes).

## 15. UI and accessibility assessment
Counts confirmed statically: 19 destinations, 18 bespoke dialogs, 49 helper-dialog call sites, 5 menu flyouts.
Sound by reading: focus visuals never disabled, high-contrast dictionaries for all custom brushes, context menu and
drag-and-drop have keyboard equivalents, reduced motion honoured, no state by colour alone, computed text contrast ≥ 4.5:1
except preview line numbers (3.28:1). Findings: CHECK2-001, 013, 016, 017, 027.
**Not verified at all:** Narrator speech, real keyboard walk, high contrast, 200 % text, 200 % display, focus restoration
in the running app. The Axe.Windows scan after the redesign covered idle pages in English, dark theme; not dialogs in
Turkish, progress or error states. Redesign quality: no overlap or clipping defect is provable from XAML beyond
CHECK2-016; the rest would be opinion without screenshots.

## 16. Localization assessment
2,213 keys in each language, no missing keys, no placeholder mismatch. Findings: CHECK2-014, 015; Low: mixed terms
("kütüphane"/"kitaplık", "Çözümle"/"Analiz et", "Kaydet" for Register), invariant casing for sort and tag keys (Ç/Ö/Ş/Ü/İ
sort after Z; "istanbul" does not find "İstanbul" — reviewer, medium confidence), 129 English "(s)" plurals. Turkish
layout was not looked at on screen.

## 17. Performance assessment
Only the rename stress figure was re-measured (§4) and it matches. All other PERFORMANCE.md numbers are unverified by this
audit. Timing tests: ADR-150 and the LAN close-within-5 s test are load-sensitive by construction. Product-side risks
noted by reading: the isolated PDF path reopens the file per page; a thumbnail request can make the host allocate 140 MiB
per worker; a file that hangs a codec costs a worker for ~16 s on every view and is never remembered.

## 18. Packaging and dependencies
No vulnerable or deprecated packages; minor updates available (WindowsAppSDK 2.7.0, xunit.v3 4.0.3). No lock files, no
`nuget.config`. Package content clean. Blockers: CHECK2-003, CHECK2-018, production signing and timestamping (not done, by
design so far). `MaxVersionTested` is 10.0.19041. Release scripts: CHECK2-029.

## 19. Historical audit regression
First-audit fixes I touched while reading are still in place (single-instance lock, `DialogGate`, app-level exception
net — the last one is exactly what CHECK2-008 slips past, the same pattern as AUD-006: a new exception type the net does
not list). AUD-024 is unchanged (CHECK2-029). The full AUD-001…029 table is in §24.

## 20. Remaining hardware and environmental gaps
| Gap | Classification |
|---|---|
| Clean Windows 10/11 install, upgrade, uninstall | **Release blocker** (and CHECK2-003 predicts it fails today) |
| Two-PC LAN test (Phase 16) | **Release blocker** if sync ships enabled; acceptable limitation if sync ships hidden/off |
| Removable drive / second disk / exFAT (Phase 15, 19) | **Release blocker** for cross-volume move; CHECK2-025 depends on it |
| Real Recycle Bin edge cases | **Release blocker** for the "never deletes permanently" claim (CHECK2-024) |
| Installed-MSIX plugin host and worker (Phase 17, 13) | **Release blocker** if plugins ship; worker check needed regardless |
| Plugin publisher authenticity | Important post-release limitation — must be stated in the UI, and CHECK2-002 fixed first |
| 200 % display scale, Narrator, keyboard, high contrast, 200 % text, Turkish visuals | **Release blocker** as missing evidence (milestone item "Accessibility verification") |
| Phase 16 timeout sensitivity, WSAENOBUFS | Test-environment restriction (plus Low product fix, CHECK2-026) |
| ADR-149, ADR-150 | Test-environment restriction; one cheap production check recommended (worker exit codes) |
| Customizable workspaces, cross-collection operations, multi-step workflows (Phase 20) | Deferred features — not blocking |
| Copy/move presets stored but not offered | Acceptable documented limitation |
| Preview version bump | **Release blocker** (CHECK2-018) |
| Production signing, timestamping, Actions pinned to SHAs, distribution/update decision | **Release blockers** (public-release prerequisites) |
| Power-loss durability | Acceptable documented limitation |

## 21. Public release prerequisites
Fix CHECK2-001, 002, 003; version bump; production certificate and timestamp; clean-VM install/upgrade/uninstall on
Windows 10 and 11; live accessibility pass; decide per feature (sync, plugins) whether it ships enabled and complete the
matching hardware test; correct PRIVACY/PACKAGING/RELEASE/INSTALLATION texts (CHECK2-031).

## 22. Required remediation order
0. CHECK2-032 (roll-back of a copy) — the one reproduced content-loss path; a few lines plus the probe as its test.
1. CHECK2-001 (Trash restore) — user data reachability and truthful wording.
2. CHECK2-003 (runtime) then the clean-VM test — nothing else can be validated by users until this works.
3. CHECK2-002, 009, 010 (plugins) — or ship V1 with plugins disabled.
4. CHECK2-004, 005 (file operations) with the two probes as regression tests.
5. CHECK2-007, 008, 019 (sync) — or ship V1 with LAN sync disabled.
6. CHECK2-013, 014, 017 (confirmations and wording), then the live accessibility pass (covers 016, 027).
7. CHECK2-006, 011, 012, 021–023, then the Low rows.
8. Hardware validations of §20, CHECK2-018, signing, and a repeat of Check #2 for the changed areas.

## 23. V1 release recommendation
**NO-GO.** By the milestone's own rule one open High finding is enough; there are four, each confirmed in the code, by a
probe or in the built package. Independently of them, the evidence the milestone asks for is missing for installation,
accessibility and the hardware-dependent features. The 2,301 passing tests are real and the core file-operation design is
careful, but: Roll back can delete the last copy of a file in one reproduced sequence; a user installing today's package
on an ordinary PC would most likely not get a window; and a user who removes a folder with its items loses access to
their tags despite being told otherwise.

A **CONDITIONAL GO** becomes defensible after items 1–4 and 6 of §22, the clean-VM and accessibility passes, the version
bump and signing, with LAN sync and third-party plugins either fixed and hardware-tested or shipped off.

## 25. Addendum — live interaction pass (owner-approved, 2026-11-28)
Release build `d0f9c50`, isolated `ARCHIVEX_DATA_DIR` under `%TEMP%\ArchiveX.Tests`, synthetic library from
`ArchiveX.CrashHelper fileops-walk seed`, window 1320 × 860 at this PC's normal scaling, dark theme. Driven through UI
Automation plus real key presses sent only while ArchiveX was the foreground window. No Windows setting was changed.
The app closed cleanly both times, left no worker process, and logged no error.

| Check | Result |
|---|---|
| 19 destinations present (en and tr) | Pass |
| Tab walk of all 19 pages (en), `check2-probes/live-tab-walk-en.txt` | Pass: every page cycles, 0 unnamed focus stops, focus never leaves the window |
| CHECK2-013: Tags → select tag → **Delete** key → dialog | **Confirmed (A):** focus lands on "Delete" (`PrimaryButton`); **Enter** deleted the tag. After the dialog closed no element had keyboard focus |
| CHECK2-001: Referenced Folders → Unregister folder A with its 7 items | **Confirmed (A):** dialog says "…can be restored… Adding the same folder again brings it back" (Cancel is the default here). Afterwards: Activity "7 item(s) moved to Trash", All Files 0 items, Dashboard "Active items, trash excluded: 0", database `7 items / 7 trashed`. No page, filter, search condition or command reaches them. Re-adding the folder was not exercised (system folder picker) |
| Roll back dialog (tr) | Pass: default is "İptal", Esc closes, focus returns to the invoking button. Wording confirms CHECK2-014 (button, title and confirm all "Geri al") |
| Duplicate clean-up preview (tr) | Pass: accurate text, counts shown, focus starts on the list, not on the destructive button |
| Turkish Dashboard and Library at 1320 px | Pass: no clipping or overlap seen |
| Turkish Duplicates at 1320 px, `check2-probes/live-tr-duplicates-1320px.png` | **Fail:** the background-switch text is cut at the window edge ("Kapalı: yalnızca Çözümle'ye bastığı…") — CHECK2-016 confirmed at default size; it also says "Çözümle" while the button is "Analiz et". **New (CHECK2-037, Medium):** both copies of a duplicate pair show the same truncated path ("…\work\A\ArchiveX-…"), so the two "Geri Dönüşüm Kutusu" checkboxes cannot be told apart by sight; the full path is only in the accessible name |
| Recovery job rows | CHECK2-027 confirmed in part: the row buttons are announced as plain "Resume" / "Cancel" with no task name |

Still **not verified**: Narrator's actual speech, high contrast, 200 % text size, 200 % display scaling, light theme, narrow
windows, the remaining dialogs (rename, plugin install/permissions, pairing, transfer offer, sync conflicts), and Turkish
layout of pages other than Dashboard, Library, Duplicates and Operations. Those need Windows settings changes or a second
device.

## 24. Addendum — AUD-001…029 status at `d0f9c50`
Reviewer's table; rows 001, 002, 012, 021, 028 were read by the reviewer directly, the rest by a delegated read. I
re-verified none of them individually except where a CHECK2 finding cites the same code.

| AUD | Status | Note |
|---|---|---|
| 001, 002 | Fixed, effective | `DatabaseRestorer.cs:228–257`; `RestoreFailureAfterRenameTests` |
| 003 | Fixed, with gaps | Lock taken before the database; worker and plugin host never open it. Only `UnsafePathException` is caught around the lock; SMB data folders rely on server share modes |
| 004, 005 | Fixed | Newer job handlers not checked for file names in error text |
| 006 | Fixed for the original defect | No uniform helper; power-tools view models catch only IO/UnauthorizedAccess. Same class of defect recurs as CHECK2-008 |
| 007, 008, 009 | Fixed | All 18 dialogs go through `DialogGate`; side effect: a pairing prompt arriving while a dialog is open is declined silently |
| 010, 011 | Not re-verified | Test classes exist and pass |
| 012–015, 017–019 | Fixed | |
| 016 | Open | Worse in effect through CHECK2-011 |
| 020 | Open | |
| 021 | Fixed (changed) | Rebuild is batched; one `DELETE FROM IndexDocuments` remains |
| 022 | Open, confirmed by reading | CHECK2-036 |
| 023 | Changed | Identity check blocks the empty-mount-point case once an identity is recorded; a later-added exclusion still marks files Missing |
| 024 | Open, all four parts | CHECK2-029 |
| 025 | Open, grown | 19 classes capture a static cancellation token (was 14) |
| 026 | Not re-verified in depth | |
| 027 | Design record | |
| 028 | Open | CHECK2-035 |
| 029 | Open | CHECK2-018 |
