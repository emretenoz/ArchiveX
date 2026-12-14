# Check #2 — Remediation ledger

Branch `check-2-remediation`, from `main` = `origin/main` = `d0f9c50` (verified: clean tree, one worktree). Round 1 and round 2
2026-11-28, round 3 2026-11-29. Local commits only: nothing was pushed, merged, installed, signed or published, and no CI run was started.

This ledger tracks what was changed in answer to the independent audit [CHECK_2_FABLE_5_2.md](CHECK_2_FABLE_5_2.md). It does **not**
amend that report. **The audit's NO-GO decision stands** until an independent re-audit says otherwise. "Locally verified" means verified
by the author of the fix on this PC; it never means independently re-verified. The *Re-audit* status of every finding is **pending**.

## 1. Evidence preserved
| File | How it is tracked |
|---|---|
| `CHECK_2_FABLE_5_2.md`, `check2-probes/*.cs` | Committed as received (`1ba984b`); never edited |
| `check2-probes/live-tab-walk-en-redacted.txt`, `live-tr-duplicates-1320px-redacted.png` | Committed copies, Windows account name replaced or painted over |
| `check2-probes/live-tab-walk-en.txt`, `live-tr-duplicates-1320px.png` (originals) | Kept in place, unaltered, untracked (`.git/info/exclude`): they contain the account name |
| `check2-remediation/walk-results-redacted.txt`, `walk-results-round2-redacted.txt` | Real-app walk results (§5), account name redacted |

## 2. Legend
*Code* = changed in code · *Test* = automated regression test; **R→G** = the test was run against the unfixed code and failed there ·
*Live* = checked in the running app (§5) · *Env* = needs hardware, a clean machine or Windows setting changes (CHECK_2_HANDOFF.md §10).

## 3. Finding matrix (all 37)
| ID | Sev. | Status | Root cause → correction | Tests | Live | Env still needed | Commits |
|---|---|---|---|---|---|---|---|
| **001** | High | Code ✓ · locally verified | Trash write-only; re-adding a folder did not restore → Trash page with reason/restore; re-adding the folder restores exactly the items its removal trashed | MultiStorageTests (+5), TrashViewModelTests | ✓ en/tr | F (Narrator) | `7814dc9` |
| **002** | High | Code ✓ · locally verified | Exporter could write any type → data-type allow-list in manifest **and** export service; MotW; real extension in picker | Plugins Check2RegressionTests | — | — | `0b67057` |
| **003** | High | Code ✓ · **clean machine pending** | Framework-dependent exes in MSIX → self-contained package builds; package check fails without runtime | Package verifier in every pipeline run; worker started from bundled runtime | — | **A** | `b56c5e9` |
| **032** | High | Code ✓ · locally verified | Roll-back deleted the copy without probing the original → delete only when original present and unchanged; move with changed original reports SourceKept | Check2RegressionTests, **R→G** | — | — | `0b74036`, `e1f3327` |
| 004 | Med | Code ✓ · locally verified | Scan catalogued in-flight files → scan leaves paths of started, unfinished rows to Resume/Roll back | audit probe (4) | — | — | `0b74036` |
| 005 | Med | Code ✓ · locally verified | Zone written after write time → zone first | audit probe (2) | — | — | `0b74036` |
| 006 | Med | Code ✓ · locally verified | No MotW on vault copy-out / LAN receive → recorded zone written; Internet zone on received files | vault + transfer tests | — | D | `d7591e6` |
| 007 | Med | Code ✓ · locally verified | Package base vouched for local value → export ledger, schema 14; base trusted for the local side only for the value this catalog last exported. Round 3: review lists every change with both values; apply makes only reviewed changes; stale review refused (schema 15, ADR-161) | ExportLedgerTests (**R→G**), ImportReviewTests (gate tests red with gate off), Schema14/15MigrationTests, DeviceSyncViewModelTests (en/tr) | review list not seen live | D | `b33fe7b`, `3822992`, `74651fc`, `dbb44d5` |
| 008 | Med | Code ✓ · locally verified | Offer sum overflow → sizes and total bounded in parser | TransferOfferLimitTests | — | D | `0f48f9b` |
| 009 | Med | Code ✓ · locally verified | Gate checked before host slot → re-check after registration | **R→G** | — | — | `cb7c514` |
| 010 | Med | Code ✓ · locally verified | Update by id only → other publisher inherits nothing, disabled, named in preview | Plugins Check2RegressionTests | — | — | `bcc91bb` |
| 011 | Med | Code ✓ · locally verified | Breaker/start failure cached as unsupported → transient | **R→G** | — | — | `ea5cc89` |
| 012 | Med | Code ✓ · locally verified (installed MSIX pending) | Low integrity fell back silently → worker not started without it (fail closed, ADR-160). Residual: low IL still allows network/low-readable files | WorkerContainmentTests (+2) | — | E | `14f1457` |
| 013 | Med | Code ✓ · locally verified, live in part | Confirm defaulted to action → Cancel default; focus restored; Tags/Collections focus after delete | DialogSafetyTests | ✓ focus on Cancel, return after Cancel (in ArchiveX's process); after-delete focus **blocked** (desktop in use) | F | `1cedf82` |
| 014 | Med | Code ✓ · locally verified | "Geri al" for both → Roll back = "Geri sar" | Check2WordingTests | ✓ tr | — | `aefabf8` |
| 015 | Med | Code ✓ · locally verified | English domain messages shown raw → DomainText map (38 messages, en/tr) + localized frame for unmapped | DomainTextTests (incl. drift guard) | — | — | `0593ba5` |
| 016 | Med | Code ✓ · locally verified; text scaling pending | Non-wrapping toolbar → wrapping grid; one Turkish term | static suites | ✓ captures en 1320/1000, tr 1320/1000/820 | F (200 % text) | `d6d9b8e` |
| 017 | Med | Code ✓ · locally verified | Raw names in previews → neutralised, never shortened | Check2WordingTests | — | — | `0ca084d` |
| 018 | Med | Code ✓ (development bump) · **public version = owner decision** | Version 0.1.0.0 after schema 4→14 → 0.2.0-preview / 0.2.0.0 | ReleaseScriptTests, ReleaseConfigurationTests | — | — | `421b977`, `536dc71` |
| 019 | Med/Low | Code ✓ · locally verified | Peer-named item id trusted → content must match | ReceivedFileAttachmentTests **R→G** | — | D | `cfbe3cf` |
| 020 | Med/Low | Code ✓ · **hardware pending** | Plans from stored state → touched folders probed at plan time; changed medium skips rows | MultiStorageTests (scripted device) **R→G** | — | **B** | `06865c7` |
| 021 | Low | Code ✓ · locally verified | Device prefix before normalisation → any separator mix, after UNC prefix too | Check2PathPolicyTests | — | — | `de88baf` |
| 022 | Low | Code ✓ · locally verified | Trim removed U+00A0 → ASCII-only trim | Check2PathPolicyTests | — | — | `de88baf` |
| 023 | Low | Code ✓ · locally verified | Rename could add `.cmd` → ExecutableExtension issue | rename tests | — | — | `de88baf` |
| 024 | Med (unverified) | Code ✓ (mitigation) · **environment pending** | Relied on the shell prompt → NoRecycleFiles / NukeOnDelete / MaxCapacity read first; row skipped, shell not asked | RecycleBinPolicyTests (fake registry; real fixed drive with refusing policy) | — | **C** | `5819457` |
| 025 | Low (unverified) | Code ✓ (mitigation) · **hardware pending** | FAT ids unstable → no ids reported on FAT family; copy recognized by verified SHA-256 instead | RecycleBinPolicyTests, NoFileIds tests **R→G** | — | **B** | `5819457`, `6f7c640` |
| 026 | Low | Code ✓ · locally verified | Racy cap; repeated FileDone; revoke vs outgoing; inbox size → counter at accept; protocol error; outgoing peer recorded; 4 GiB inbox cap | LanResourceLimitTests (cap + socket release); LanAdversarialTests (repeated FileDone, revoke during an outgoing transfer, inbox total; each red with its fix reverted) | — | D | `876c657`, `501dd5b`, `fb4c61b` |
| 027 | Low | Code ✓ · locally verified | Generic row names → row-specific names | Check2WordingTests | ✓ en/tr | F (Narrator) | `aefabf8` |
| 028 | Low | Code ✓ · locally verified | Fail-open hardening; device-name ids; profile quota; orphan worker → fail closed; ids refused; profile counted; lock-guarded start/dispose | WorkerContainmentTests, Plugins tests | — | E | `14f1457` |
| 029 | Low | Code ✓ · locally verified (CI not run) | AUD-024 items; floating Actions; cancel-in-progress → -Force refuses before deleting; test summary validated; quoting; clean tree enforced; SHAs pinned; no cancel | ReleaseScriptTests | — | CI run (owner) | `f8851fa`, `334b3d7`, `54eee38` |
| 030 | Low | Code ✓ · locally verified | Absolute paths only; probe in Release → relative paths/quoted names redacted; probe only with isolated data folder | RedactionTests (+8) | — | — | `1c61543` |
| 031 | Info | Docs ✓ · About link pending repository publication | "No network code" wording; PRIVACY Phase 13 → corrected; About link a release gate | — | — | owner | `a7b782b` |
| 033 | Med | Code ✓ · locally verified | Restored approvals ran → held as Interrupted | RestoreHoldsFileOperationsTests | — | — | `43294d2` |
| 034 | Low/Med | Code ✓ · locally verified | Three transactions → resume enqueues missing job; discard when nothing started | Check2RegressionTests | — | — | `1cae0dc` |
| 035 | Low | Code ✓ · locally verified | Missing DB → new library; version ≤ 0; no FK check; backup per start; no WAL limit → all five fixed | Check2DatabaseTests (10; 6 R→G; FK and fingerprint tests pass on old code too — guards, not discriminators) | — | — | `1605a73`, `54eee38` |
| 036 | Low | Code ✓ · locally verified | Cancel lost on failure while stopping → user's stop wins | JobSchedulerTests **R→G** | — | — | `341aee5` |
| **037** | Med | Code ✓ · locally verified | Truncated paths → full paths wrap; preview names copy that stays | DuplicateIdentificationTests | ✓ en 1000 px | F | `d6d9b8e` |

**Summary.** All 37 findings were investigated. Code or documentation changes exist for all 37. **No finding is independently re-verified.**
Remaining before any of them can be called closed locally:
- **Environment-dependent (cannot be done on this PC without hardware or authorization):** 003 (clean VM), 020 and 025 (removable/FAT
  media), 024 (Recycle Bin settings), 012/028 in an installed MSIX, and the Narrator/high-contrast/200 % parts of 013, 016, 027 and the
  Trash page; real two-PC runs of 006/007/008/019/026.
- **Owner decisions:** public version (018), About documentation link / repository publication (031), CI run of the pinned workflow (029).
- **Engineering left open:** none known. Round 3 closed the two items left in round 2 (field-by-field review for 007; hostile-peer
  tests for 026). The new review list has not been seen in the running app (tests only).

## 4. Behaviour changes worth knowing
- Trash restore never touches files; items of a removed folder come back by adding the folder again.
- Every confirmation starts on Cancel; Save/Move form dialogs keep Enter on Save.
- The MSIX carries .NET (643 files, ~101 MB). Version 0.2.0-preview.
- Library schema 15 (14 and 15 additive). A 0.1.0 build refuses it untouched; a schema-14 build refuses a schema-15 library untouched.
- The import review lists each change without a conflict; applying makes only those changes and refuses a review that was analysed
  again behind the screen.
- Migration scripts run statement by statement (a failing statement after `ALTER TABLE` was skipped before; ADR-162).
- A crashed decoder worker ends in under a second (queued Windows Error Reporting, no heap in the dump); plugin removal waits for the
  host to end and retries a held file for up to 1.5 s.
- A missing database file of an existing library is no longer replaced by an empty one (Recovery decides).
- Decoder worker and plugin host do not run unrestricted: without their hardening they do not run at all.
- Renames never add an executable extension; plugin exports are data files with MotW; LAN-received files and vault copy-outs have MotW.
- When Windows would delete instead of recycle, ArchiveX skips the row.
- Sync: a package can no longer overwrite an unexported local value silently; a received file joins an existing item only with matching
  content.

## 5. Real-app checks
Driven by `scripts\walk\Invoke-Check2RemediationWalk.ps1` (UI Automation patterns and window captures, **no keyboard or mouse input**,
no Windows setting changed, synthetic data under `%TEMP%\ArchiveX.Tests`).
- Round 1 (`ea5cc89`): 24 PASS, 2 FAIL — both FAILs were focus readings from other processes (script defect, fixed in round 2).
- Round 2 (`da8be68`, current code): **24 PASS, 0 FAIL, 2 BLOCKED**. Verified in ArchiveX's own process: delete dialog opens on Cancel,
  focus returns after Cancel. BLOCKED: focus after deleting the last tag and after Restore — another application had the focus (the owner
  was using the desktop) and no input was sent to take it.
- Axe.Windows (`scripts\accessibility\Invoke-ArchiveXAccessibilityScan.ps1`, fixed to run without explicit paths): **all 20 pages, Turkish
  and English: 0 errors**. One English run reported a null bounding rectangle on the Windows App SDK title-bar pane on Diagnostics; a
  re-run showed 0 errors (transient, not page content). Plus 10 scans of dialog states in the walk: 0 errors.
- Not verified: Narrator speech, high contrast, 200 % text and display scaling, light theme, rename/plugin/pairing/transfer/conflict
  dialogs live, folder re-add through the system picker (tests cover it).

## 6. Tests, performance, pipeline
- Full suite: **2451 total, 2402 passed, 0 failed, 49 skipped** (Release pipeline at `536dc71`; round-1 end 2392; baseline 2301).
- New regression tests in round 2 include: JobSchedulerTests (2), Check2RegressionTests (+6), Check2DatabaseTests (10),
  RedactionTests (+8), WorkerContainmentTests (+2), Plugins (+5), ReceivedFileAttachmentTests (2), LanResourceLimitTests (1),
  DomainTextTests (5), RecycleBinPolicyTests (10), MultiStorageTests (+1), ReleaseScriptTests (+1), ExportLedgerTests (3),
  Schema14MigrationTests (3).
- LAN suite stability (WSAENOBUFS investigation): 3 of 3 consecutive runs green (78 tests each); the recorded WSAENOBUFS was the test
  relay's own bind under load; no product socket leak found; harness leak fixed; session socket release now asserted per port.
- Benchmarks (Release, same PC, desktop in use — treat small differences as noise), recorded → now:
  export 10k 0.52 → 0.70 s, 100k 4.1 → 4.5 s (a per-row staging command first made it 1.59 / 5.9 s; fixed with one prepared statement);
  import analysis 100k 6.7 → 4.9 s; import apply 100k 72 → 64 s; re-import apply 9.5 → 4.6 s; conflict analysis 100k 5.9 → 3.0 s;
  validation 100k 0.37 → 0.35 s. Scan benchmark ran at its 20k-file default, not the recorded 100k, so it is not compared.
  FileOperationBenchmarks passed (36 s total); per-workload figures were not captured. 1M-item stress runs were not repeated.
- Local Release pipeline, round 1: **passed** at `2e0f857` (184 s; 2392 total, 0 failed; `ArchiveX_0.1.0.0_x64_unsigned.msix`,
  101,324,435 bytes, 643 files, SHA-256 `bac3fbba751e33c4d5069151c3bf7af2a56074a0e639e71d5fa1a0726e9e3f2e`). An earlier run at
  `023a694` failed two tests (persisted-enum pin, two orphaned x:Uid); fixed in `e1f3327`.
- Local Release pipeline, round 2, first run at `d40f063`: **failed, 6 tests**.
  - 4 × `ReleaseConfigurationTests`: real omissions of the version bump `421b977` (test still expected 0.1.0-preview; RELEASE,
    INSTALLATION and RELEASE_CHECKLIST named only 0.1.0). The Integration suite had last been run before that commit. Fixed in
    `536dc71`.
  - `WorkerContainmentTests.A_decoder_crash_during_analysis_…`: recorded TimedOut instead of Damaged after 44 s. The test host crashes
    with `Environment.FailFast`, which hands the process to Windows Error Reporting; the worker's pipe closes only when WER lets the
    process go, and under the pipeline's parallel load that took longer than the analysis deadline. Passed 3 of 3 runs alone (~8 s).
    Round 2 did not change crash detection (only start-up hardening). **Intermittent under load; not changed.**
  - `PluginsViewModelTests.Install_enable_run_disable_and_remove_…(en-US)`: removal reported *Incomplete* (a plugin folder could not
    be deleted at that moment; the product records the removal and retries it — the designed path, no data loss). Passed 3 of 3 runs
    alone. Round 2 changed only how the plugin quota is measured, not removal. **Root cause not established (most likely the exiting
    host or a scanner still holding a file under load); not changed.**
- Local Release pipeline, round 2, second run at `536dc71`: **passed** (4.5 min): clean Release build with `-warnaserror`; tests total=2451, failed=0, succeeded=2402, skipped=49;
  unsigned MSIX `ArchiveX_0.2.0.0_x64_unsigned.msix`, 101,346,922 bytes, 643 files, package verification passed (unpack, manifest
  0.2.0.0 x64, capabilities, bundled runtime, no forbidden content), SHA-256
  `63d382c81e783c8023f5a46e6191f0981bbcae07a636e370a6fb7f85fe1c0c4e`. Output kept outside the repository. Not installed, not signed.

### Round 3 (2026-11-29)
- **Found on the way, not an audit finding:** `MigrationRunner` ran a script as one command; once an `ALTER TABLE` had run, a later
  failing statement (missing table, CHECK violation) was skipped silently and the migration recorded as applied (probe: 2 of 3 variants
  "applied"). Fixed in `1265bd4` (per-statement execution; checksums unchanged); regression tests red→green.
- **Intermittent failures, root causes:**
  - `WorkerContainmentTests.A_decoder_crash_during_analysis_…` — Windows Error Reporting held the crashed worker: the Application
    event log shows 2.6–8.5 s per crash and **41.1 s at 21:48:58 on 2026-11-28, inside the failed pipeline run** (deadline 40 s).
    Fixed in the product (`e71597e`, queued reports without heap): crash → WER release 0.7–0.8 s, test alone 4.5–5.7 s (was 8.0–8.6 s).
  - `PluginsViewModelTests.Install_enable_run_disable_and_remove_…` — the host was ended with `TerminateProcess` and not waited for; its
    loaded DLLs were still in use when removal deleted the folder. Fixed (`e71597e`: bounded wait for exit, bounded deletion retry);
    test with a file held for 300 ms when removal starts (red without the retry).
  - `Check2DatabaseTests.A_failing_migration_does_not_write_a_new_full_backup_on_every_start` (seen once in round 3, under load) — the
    reuse fingerprint read the main file while committed pages could be in the WAL; another test's `ClearAllPools` checkpointed it
    between starts. Fixed (`1265bd4`: checkpoint before the decision); deterministic test red 3/3 without the fix.
  - `DeviceSyncViewModelTests.LAN_pairing_…` (seen once in a full-suite run) — test race: the responder stores the pairing after reading
    the initiator's confirmation, a moment after the initiator returns. Test waits for it (`571f622`); assertion unchanged.
  - `LanSecurityTests.An_unpaired_device_cannot_open_a_session_or_deliver_anything` — failed **once** in a run of the sync namespace;
    the failure detail was not captured; not reproduced in 6 isolated runs, 5 namespace runs, 3 full-suite runs and the pipeline.
    **Cause not established.**
- **A11y defect found by the full suite:** the new change filter shared the accessible name "Show" with the conflict filter; renamed
  (`dbb44d5`).
- **Full suite** (`dotnet test --solution ArchiveX.sln`, Debug, at `571f622`): **2471 total, 2422 passed, 0 failed, 49 skipped**. Two
  earlier full runs this round failed one test each (the a11y name and the pairing race above), both fixed.
- **Benchmarks** (Release, PC idle this time), round 2 → round 3, 100k items: import analysis on an empty catalog (now also writes ~99k
  reviewed-change rows) 4.9 → 3.3 s; apply 64 → 51 s; re-import analysis 2.6 s, apply 4.6 → 4.2 s; conflict analysis 3.0 → 2.8 s; export
  4.5 → 4.2 s; 10k: analysis 0.80 s, apply 3.4 s. No regression measured from the reviewed-change table.
- **Local Release pipeline at `b3c2d4b`:** **passed** (3.0 min): clean Release build with `-warnaserror`;
  tests total=2471, failed=0, succeeded=2422, skipped=49; unsigned MSIX `ArchiveX_0.2.0.0_x64_unsigned.msix`, 101,358,823 bytes, 643
  files; package verification passed (unpack and block map, manifest 0.2.0.0 x64, capabilities, bundled runtime, no forbidden content);
  SHA-256 `51f9fab0adfd694c698160d78647bf0170aeb4ea250989acd9c6e8d810ea6bb7` (recomputed independently: same). Output kept outside the
  repository. Not installed, not signed.
- Not run this round: the real-app walk and the Axe scan (the new review list was not exercised live), the 1M stress runs, the scan and
  file-operation benchmarks.

## 7. Independent review of round 2
A separate reviewer (read-only, not anchored on the author's reasoning) traced the round-2 diff for data-loss paths and found none in
`src`; it reported four issues, all fixed in `6f7c640`/`54eee38`: release `-Force` deleted before refusing; moves to FAT/exFAT always
Blocked after the id change; a resumed copy to FAT could accept a foreign file into the catalog; pre-migration backup reuse keyed on
time only.

## 8. Version decision (CHECK2-018)
Done: development bump to **0.2.0-preview / 0.2.0.0** — higher than the distributed 0.1.0.0 so Windows upgrades it; release notes say it
is not distributed. **Owner decision still open:** the public V1 identity. Recommendation: `1.0.0` / package `1.0.0.0` for the first
public release, built only after the re-audit, production signing and the §10 checks of the handoff; alternative: `0.9.0-rc.1` /
`0.9.0.0` for a signed release candidate to testers first (keeps 1.0.0 for the stable build). The MSIX fourth field stays 0 unless a
same-version rebuild ships. No update channel exists (ADR-059); either choice requires manual install.

## 9. Corrections to earlier statements
- The round-1 report said 22 commits; round 1 had **21** commits after `d0f9c50`. Round 2 added 23 (`341aee5` … `536dc71`).
- The round-1 ledger listed 16 findings as open; all 16 now have changes (§3), several only as mitigations that still need the
  environments named there.
- Round 2's final report described the two load-dependent failures as environmental; round 3 found product root causes for both
  (WER hold of a crashed worker; plugin host not waited for) and fixed them.

## 10. Re-audit readiness
**PARTIALLY READY — EXTERNAL VERIFICATION REQUIRED.** Every finding has a code or documentation change and local tests, and the four
High findings are fixed and locally verified; round 3 closed the last engineering items (CHECK2-007 review, CHECK2-026 tests). What
remains requires environments or decisions the author does not have: a clean
Windows VM (003), removable/FAT media (020, 025), Recycle Bin settings (024), an installed MSIX (012, 028), two PCs (sync), Narrator,
high contrast and 200 % scaling, plus the owner's public-version and publication decisions. The NO-GO decision is the auditor's.

## 11. Round 4 — answer to the final re-audit (2026-11-29)
Input: [CHECK_2_FINAL_REAUDIT.md](CHECK_2_FINAL_REAUDIT.md) (Fable, NO-GO), committed unchanged with its probes in `7656868`
(SHA-256 of the report `999c8bd4…a9abf`). `CHECK_2_FABLE_5_2.md` and the re-audit were not edited. **The NO-GO stands until an
independent re-audit.** Evidence for every "R→G" below is in `check2-final-remediation/` (Windows account name redacted).

| ID | Sev. | Root cause → correction | Tests (R→G = fails on the previous code) | Commit |
|---|---|---|---|---|
| **RA-02** | High | Roll-back, Resume and group commit deleted the verified staging copy without looking at the original (first statement of `CompensateTransferAsync`; Resume with a foreign file at the destination; a failed commit rename; a damaged staging copy; group conflicts and cancellation). **One rule now governs every deletion of a copy ArchiveX made:** the original is at its place, matches size, write time and file id, **and re-hashes to the verified SHA-256**. Otherwise the verified copy is committed (as `name (n).ext` if the name is taken) and recorded, or left in place with its path in the row detail. A cancelled group journals copies whose original vanished instead of discarding them | `RollbackDataSafetyTests` (27 tests, content checked by hash: crash at prepared/committed/finish × Copy/Move × original intact/gone/rewritten with the same stamp/edited; repeated roll-back and resume; a crash inside the roll-back; the Resume paths; the group paths): **18 R→G**. The other 9 are original-intact or already-fixed cases. Fable's probe file: 30/30, including both RA-02 cases that failed in the re-audit | `f468bc1` |
| **RA-01** | High | Restore was refused while the source was removed; removed sources could not be re-pointed; the overlap rule matched the removed folder by identity without adopting it. → Adding a folder whose **verified** identity (volume serial + folder file id) is a removed folder's adopts and re-points that folder (the scan rewrites paths; ids, tags and collections are kept). **Restore in Trash brings the folder back** in the state its path is in (available, missing or offline), with the items its removal trashed; Locate folder then points it at its new place. New Trash action **Locate folder…** (an unverified identity needs confirmation, default Cancel). Overlap messages name the way back; catalog-conflict messages are shown instead of the generic sentence; the Trash actions follow the list in Tab order | `MultiStorageTests.RemovedFolderRecovery` (Fable's probe verbatim; adopt after rename or move; restore while renamed, disconnected or untouched, then locate; reattach to a copy elsewhere with and without confirmation; overlap message): the probe and both adopt cases are **R→G** (the restore and reattach tests need the new API). `TrashViewModelTests` (+2, en/tr) | `4c31701` |
| **007 / RA-03** | Med | Bases and the export ledger were per item, not per device; the review left out fields, cut values at 500 characters and applied rows never shown; nothing compared against the old value before writing. → Per-peer agreements and ledger (**schema 16**, ADR-163, additive; checksums of 1–15 unchanged). The review shows every field Apply writes, in full (neutralised line by line); Apply makes only the changes that were shown; each record is written only if it is unchanged since planning | `PeerBoundSyncTests` (11): **8/8 R→G**. `Schema16MigrationTests` (3), `DeviceSyncViewModelTests` (+2). Existing round-trip tests were changed where they assumed the unsafe behaviour (justified in `ddefeee`) | `ddefeee`, `63842fb` |
| RA-04 | Med | The whole-database `foreign_key_check` failed every migration on a pre-existing orphan row → only violations that a migration **adds** roll it back; pre-existing ones are logged | `Check2DatabaseTests` (+2): the orphan case is **R→G**; a migration that adds a violation still rolls back | `3170c25` |
| RA-05 | Med | Analysis recorded every file as "not reachable" and moved its checkpoint while the decoder was unavailable; a worker that died at start-up was cached as "damaged" → the pool reports death before the handshake as "unavailable"; the job cuts the page at the first unavailable file and fails transiently (it is retried from there) | `WorkerContainmentTests` (+1), `MediaAnalysisJobTests` (+1): **2/2 R→G** | `d13ab82` |
| RA-06 / 024 | Med | HKCU only; unreadable settings meant "proceed"; no check after the shell call → HKLM and HKCU policy (NoRecycleFiles, NukeOnDelete, RecycleBinSize); unreadable settings are a refusal; a bin whose size was never set is measured against the 5 % default; after the shell call the `$I`/`$R` pair must be in `$Recycle.Bin\<SID>`, otherwise the result is `NotFoundInRecycleBin` and is reported as such | `RecycleBinPolicyTests` (+8, including synthetic `$I` v2 records). **Not proven R→G**: the old API could not take a machine-wide reader, so the old failure follows from the code. Real shell: Env C | `85b330c` |
| RA-07 / 010 | Low/Med | `xml` was allowed; a Mark-of-the-Web failure was ignored; the destination check was a `StartsWith` on the plugin root only; a failing re-read leaked a host slot; removal stopped sessions before saving its intent → all fixed. Removal order is now intent → stop sessions → delete, and a session still running defers the deletion | Plugins `Check2RegressionTests` (+4): xml, data folder and vault are **R→G**. The slot leak and the removal order are **fixed in code only, with no dedicated test** (PluginLab has no store seam) | `0ca001a` |
| 014 | Med | Three Turkish texts said "geri al" for roll back (and one English text said "undone") | `Check2WordingTests` keys extended: **R→G** in en and tr | `fa25022` |
| 022 | Low | `DropImportPlanner` trimmed U+00A0 | `DropImportPlannerTests` (+1): **R→G** | `fa25022` |
| 006 | Med | A failure to write the zone on a copy was ignored → now logged per row (FAT has no streams, so it is not made a failure) | — (log only) | `fa25022` |
| 033 | Med | Pending or interrupted imports, automation runs and reverts, and plugin classifications resumed after a restore → now paused (a plugin classification is cancelled) | `RestoreHoldsFileOperationsTests` (+1): **R→G** | `2388cc3` |
| — | — | Found under load: when a reload superseded media settings' `LoadAsync`, it returned stale state → it now awaits the newest load | `MediaPresentationTests` (failed once in a full run; root cause fixed; green in every run since) | `ff7c269` |

Not changed in this round: RA-08 (pairing can end one-sided; Low; fails closed), the RA-09 items, the CHECK2-015/016/017 residuals,
the CHECK2-026/027/028/030 Low residuals, and the behaviour of 012/003 in an installed package.

### 11.1 Behaviour changes
- Roll-back may now end a row as **Succeeded** or **copied, original kept** instead of **Rolled back** when the original is gone,
  offline, changed, or not provably the copied content. This includes an in-place rewrite that kept the size and write time. A kept copy
  may get the name `name (n).ext`. Nothing ArchiveX copied is deleted unless the original is proven.
- Restore in Trash brings a removed folder back (listed, possibly missing or offline) instead of refusing; the "add the folder again"
  text is removed.
- A sync file round trip now asks (a conflict) unless the package was exported for that device or sent to it. There is no recipient
  selector yet (ADR-163).
- A plugin export can no longer be `.xml`, and can no longer be saved inside ArchiveX data, the plugin folders or the vault. An export
  that cannot be given the Mark of the Web fails.
- Recycling is refused when the Recycle Bin settings cannot be read, or when a file exceeds 5 % of a drive whose Recycle Bin size was
  never set.
- Migrations tolerate pre-existing orphan rows. Media analysis defers while the decoder is unavailable.

### 11.2 Verification (this PC, synthetic data only)
- Full suite on this branch before the sync merge: 2525 total / 2476 passed / 0 failed / 49 skipped. Sync worktree: 2524 / 2475 / 0 / 49.
- **Official Release pipeline at `63842fb`: total 2541, failed 0, succeeded 2492, skipped 49.** `ArchiveX_0.2.0.0_x64_unsigned.msix`
  was built and verified (643 files, capabilities within policy), SHA-256 `81bbbcdd41f668c6c92607d9b8110c0b2aff19685cec835416de02239d690f3c`.
  The 49 skipped tests are the opt-in benchmarks and environment tests, skipped at baseline too.
- **Real app:** see §11.4 (run after this section was first written). The owner's permission to use the desktop was not obtained. Not exercised live: the Trash
  "Locate folder…" flow, the new Trash Tab order, the sync review dialog (Expander, full values) and the §8a items. Of the code behind
  the §8a results (delete confirmation, focus restoration, contextual names, Turkish roll-back, full duplicate paths, the 20-page Tab
  walk), only these changed: the Trash page layout, the three Turkish strings and the conflict messages.

### 11.3 Re-audit readiness
Unchanged in kind: **PARTIALLY READY — EXTERNAL VERIFICATION REQUIRED**. It now also needs an independent re-audit of file-operation
roll-back, Trash and sources, and sync (schema 16). Environments still needed: handoff §10 A–F and §11.

### 11.4 Real-app verification (owner's permission given in chat, 2026-11-29)
Debug build of `b220964`, isolated data below `%TEMP%\ArchiveX.Tests`, synthetic files only, no Windows setting changed; the app left no worker process.
- **UI Automation walk** (`Invoke-Check2RemediationWalk.ps1`, updated for RA-01): **34 PASS, 0 FAIL, 0 BLOCKED** — §8a items re-confirmed (delete dialog on Cancel, focus after Cancel and after delete, row names on Recovery/Operations, Turkish "Geri sar", full distinct duplicate paths, "Analiz et"); new: Trash list precedes Restore, Locate disabled/enabled correctly, Restore brings the removed folder back with all 9 items, no "add that folder again" text, focus stays in the page, and the re-audit's case live: folder removed, **renamed on disk**, Restore → back as missing with the Locate instruction. Axe on 9 dialog/page states: 0 errors. (`walk-round4-results-redacted.txt`)
- **Axe.Windows, all 20 pages, en and tr: 0 errors.** (`axe-round4-20-pages-en-tr-redacted.txt`)
- **Keyboard Tab walk** (new `Invoke-TabWalk.ps1`, real Tab/Space presses only while ArchiveX is in front): complete run **24 PASS, 0 FAIL, 0 BLOCKED** — all 20 pages (each cycle closes, 0 unnamed stops, focus never leaves the window) and the Trash keyboard flow fixed in this round: Space selects a row → **Tab reaches Restore (enabled)** → Tab reaches Locate folder. Two earlier attempts were BLOCKED by another window in front (no key sent) and one stopped on a script defect, since fixed. (`tab-walk-round4-complete.txt`, `tab-walk-round4.txt`)
- Still not live: the system folder picker in Locate folder, the sync review dialog (needs a package), Narrator, high contrast, 200 %.

## 12. Round 5 — answer to the safety re-audit (2026-11-29/30)
Input: [CHECK_2_SAFETY_REAUDIT.md](CHECK_2_SAFETY_REAUDIT.md) (Fable, **NO-GO**), committed unchanged with its probes in `3fcb02d`
(SHA-256 of the report `6ce92dd9…5c2ef66c`). No earlier report was edited. **The NO-GO stands until independent verification.**
Every defect was reproduced first with synthetic data under `%TEMP%\ArchiveX.Tests`; R→G evidence (account name redacted) is in
`check2-safety-remediation/`. The auditor's three probe files are now regression tests (`Hybrid/MultiStorageTests.SafetyReaudit.cs`,
`FileOperations/SafetyReauditProbes.cs`, `Sync/SafetyReauditSyncProbes.cs`); only the end of one probe is adapted (see SR-02).

| ID | Sev. | Root cause → correction | Tests (R→G = fails on the previous code) | Commit |
|---|---|---|---|---|
| **SR-02** | High | The batch rewrite selected rows by the old root's key range; with the new root inside the old one every rewritten key stayed in range (endless, nesting deeper), with the new root containing the old one `Old\Old\x` was stripped twice. → A relocation whose roots overlap is rewritten at once, in the root change's transaction, from a snapshot (each row exactly once; ordered by key length so a target key is free unless a genuinely different location holds it, which keeps its old path as before). Found on the way: a second relocation while a rewrite was pending stranded the already rewritten rows; the pending rewrite is now completed first. RegisterAsync's adoption uses the same path | Auditor's probe red → green; **its last assertion is adapted** (marked in the file): a single pass correctly maps `Fotoğraflar\tatil.jpg` to `<new>\Fotoğraflar\tatil.jpg`, so it now asserts no runaway nesting and, after the scan, no nested path and every id kept (the scanner re-associates by file id). `MultiStorageTests.SafetyRemediation` (5): **5/5 R→G** — into a new subfolder (Trash Locate), listed folder twice, into the parent, pending chain | `6a73751` |
| **SR-01** | High (where it applies) | `Compare` says Verified when the serial matches and a folder id is missing; adoption trusted that. → Adoption at another path needs both folder ids (`ProvesSameFolder`); Locate/Relocate without them is unverified: confirmation asked (default Cancel, new reason text en/tr), refused without it | Auditor's probe R→G; `SR01_…` R→G | `6a73751` |
| SR-03 | Low | Reattach revived before validating → validation and revival in one transaction (`ReattachRemovedAsync`) | Auditor's probe (3 cases) R→G | `6a73751` |
| **SR-04** | Med | The import took the peer from the manifest for files and LAN alike. → Trust comes only from how a package arrived: `OpenAsync` (file) is always unauthenticated — no bases, ledger, agreements or staleness checks used or moved; every differing field is a conflict. `OpenReceivedAsync(path, authenticatedPeer)` only from the LAN inbox while that device is paired; the receive path already refuses a package not written by the authenticated sender (ADR-164) | Auditor's probe R→G; `PackageTrustTests` R→G; ~30 existing tests that assumed a trusted file round trip now use the LAN receive path (each justified in `f53cd96`) | `f53cd96`, `0e1dcc2` |
| **SR-05** | Med | The reader parsed a description whatever the manifest declared; the review showed it only for a declared category. → Item records are cut to the declared categories before planning; review and Apply use that one value. Other categories checked: no further gap | Auditor's probe R→G; `PackageTrustTests` R→G | `f53cd96` |
| RA-03 residuals | Med/Low | "For every conflict shown" decided unloaded conflicts → only loaded ones, Apply waits for the rest; placeholder details replaced values without showing them → current value shown; invisible characters → shown as U+FFFD in review text | `DeviceSyncViewModelTests`, `PackageTrustTests`, `UntrustedTextTests`: each R→G | `f53cd96`, `63ce213` |
| SR-06 | Low/Med | The copy kept as `name (n).ext` was renamed before the journal write; re-entry did not look for it. → Re-entry finds it by file id (or size) **and** SHA-256; the row ends as without the crash, the detail names it, it is catalogued | Auditor's probe file 2/19 red → 19/19; `KeptCopyRecoveryTests` 4 of 5 R→G (the foreign-file guard passed before and after) | `2c5afc4` |
| RA-06 | Med | "Not in the Recycle Bin" ended `Succeeded/None` and the drive kept being recycled. → `NotInRecycleBin` issue on the row, per-volume latch (later moves `SourceKept`, later duplicates `Skipped`, rebuilt from the journal after an interruption), warning count. The bin is read once per record (was per file: 202 reads for 2 files); bin folder from the file's volume path (mount points) | `RecycleBinOutcomeTests` 3/3 R→G; re-read count R→G; mount-point folder choice tested directly (a real mount point needs administrator rights: **Env**) | `ed4a057`, `0620734` |
| RA-02 residual | Med | Destination drive offline after a crash was read as "no staging file". → Drive absent: the job stops transiently, nothing finished or deleted; drive present, folder gone: `Blocked/DestinationUnavailable` with the copy's path | `DestinationOfflineTests` 14/14 R→G (session-only `subst` letter, existing test helper) | `9a27176` |
| RA-04 | Med | Migration 16's `INSERT … SELECT FROM SyncItemState` failed on the orphan (FK enforcement) before the before/after comparison. → Only when the database already holds a dangling reference, the migration runs with enforcement off and the runner's check decides, by missing parent row (a copied orphan is not new; a new dangling reference still rolls back). Scripts 1–16 and their checksums unchanged | `Schema16MigrationTests` (+2), `Check2DatabaseTests` (+3): 3 R→G | `d833985` |
| RA-05 | Med | Backoff 2 s/4 s spent all attempts inside the 30 s cool-down. → `JobFailedException.RetryAfter`; the retry waits for the remaining cool-down (capped at 5 min); texts say when it continues, the last attempt says Retry | `MediaAnalysisJobTests` (+1, 1 changed): 2/2 R→G | `96ae0c6` |
| 033 | Med | A pending vault restore and folder removal in a restored backup started by themselves. → Removal paused (Resume finishes it; re-adding the folder keeps it, the removal then completes with nothing to do); vault restore Interrupted (Recovery decides) | `RestoreHoldsFileOperationsTests` (+2) R→G | `f1af5ad` |
| 010 / RA-07 | Med/Low | Kept data went to any publisher; a host still starting survived a removal. → Install over kept data of another publisher refused (the preview says why; same publisher unchanged); revoke cancels a start, stop waits (bounded) for it, a late host is ended and never attached | Plugins `Check2RegressionTests` (+2) R→G | `baed19d` |
| — | — | Found by this round's Release pipeline: `WaitForSettledAsync` could return between a job leaving the running set and its final event (`DialogAndPumpTests` failed once under load). → "settled" includes the final event | `JobSettleTests` R→G (deterministic store decorator) | `5dae395` |

### 12.1 Not changed (with reason)
- **RA-02 residuals confirmed, not fixed:** unverified staging at Pending is discarded on size/time/id (it was never verified and is
  pre-allocated, so a partial copy cannot be told apart; the content lost is what the user overwrote in place); a kept staging copy that
  could not be committed stays as `.axop-*.tmp` with its path in the Blocked row (giving a failed copy a real name could pass damaged
  content as genuine); roll-back re-hash without cancellation (responsiveness only).
- **RA-03:** 1 MB review values: 5.7–7.9 s view-model build for 100 such rows (UI stall, no consent or data effect). File packages still
  record id mappings and folder mappings for the device they claim (not read for trust; mappings are chosen in the review). A process of
  the same Windows user that writes into the LAN inbox folder could plant a package naming a paired device (outside the LAN threat model).
- **RA-01:** a removed folder keeps its path reserved (Trash has no permanent delete, so its items can always come back); nested removed
  folders; conflict messages with raw paths in English (CHECK2-015 class).
- **033:** cancelling (instead of resuming) a held folder removal leaves the folder removed with untrashed items (as before); re-adding a
  folder while its removal job runs can fail that job (older race).
- **RA-07 Lows:** FAT/exFAT exports fail with a generic English message; the slot-release change still has no dedicated test.
- One `PluginsViewModelTests.Install_enable_run_disable_and_remove_…(en-US)` failure in a non-pipeline Presentation run; detail not
  captured; **not reproduced** in 6 targeted, 3 full-project and 3 under-parallel-load runs, nor in the pipeline. **Cause not established.**

### 12.2 Behaviour changes
- A folder pointed at its own subfolder or parent is re-pathed at once (one transaction); for a very large folder that write takes longer.
- Locate/Relocate on storage that reports no folder id always asks.
- Syncing by **file** asks for every changed field (conflicts); only LAN-received packages from a paired device use agreements. Imports
  still in review at upgrade are treated as files. Undeclared categories in a package are not stored. Invisible characters show as U+FFFD
  in the review. "For every conflict shown" means the loaded rows.
- A file not found in the Recycle Bin after recycling: the row warns, and the rest of that drive is not recycled in that operation.
- Reinstalling a plugin over kept data of another publisher is refused until that data is deleted.

### 12.3 Verification (this PC, synthetic data only)
- Full suite (`dotnet test --solution ArchiveX.sln`, Debug, at `0e1dcc2`): **2627 total, 2578 passed, 0 failed, 49 skipped**.
- RA-02 closed scenarios re-run on the merged branch: earlier probe file `check2-reaudit-probes/…Check2AuditTests.cs` (copied in
  temporarily) 30/30, `SafetyReauditProbes` 19/19, `RollbackDataSafetyTests` 27/27.
- **Official Release pipeline at `5dae395`: passed** (194 s): clean Release build with `-warnaserror`; tests total=2628, failed=0,
  succeeded=2579, skipped=49; `ArchiveX_0.2.0.0_x64_unsigned.msix`, 101,415,397 bytes, 643 files, package verification passed, SHA-256
  `c7182c7804df43a34cb80b08723d01310925ef29cbf58c613bd6ee1eac1522af`. Not installed, not signed. The first run at `0e1dcc2` failed one
  test (`DialogAndPumpTests`); its root cause is fixed in `5dae395` (above).
- Not run this round: real-app walk, Axe, keyboard walk (no desktop permission), CI, benchmarks, 1M stress.

### 12.4 Re-audit readiness
**PARTIALLY READY — EXTERNAL VERIFICATION REQUIRED.** The three blocking items of the re-audit's §8 (SR-02, SR-01, SR-04/SR-05) and the
"should precede release" items (SR-06, SR-03, RA-04, RA-06, RA-05, 033) have code fixes and R→G tests; none is independently verified.
Still needed: a focused independent re-check of folder relocation/registration and sync import, and the environments of handoff §10–§12.

## 13. Round 6 — answer to the targeted verification (2026-12-01)
Input: [CHECK_2_TARGETED_VERIFICATION.md](CHECK_2_TARGETED_VERIFICATION.md) (Fable, **CONDITIONAL GO**), committed unchanged with its
probes in `a0e596f`. No earlier report was edited. **The CONDITIONAL GO stands until independent verification.** R→G evidence (account
name redacted) is in `check2-tv01-remediation/`.

| ID | Sev. | Root cause → correction | Tests (R→G = fails on the previous code) | Commit |
|---|---|---|---|---|
| **TV-01** | Med | Apply wrote `SyncIdMap` rows for every import, a file included; later imports follow a stored mapping without asking, so a file could decide where a later genuine LAN package lands. The same held for tag mappings (a file's tag matched by name). → The planner remembers an id mapping only for an authenticated package (`ImportPlanner.Remember`, ADR-165) | Auditor's probe file is now a regression test (`Sync/TargetedVerificationSyncProbes.cs`, unchanged): `A_file_cannot_plant_an_id_mapping_…` R→G, the other 6 green before and after. New `PackageTrustTests.A_file_cannot_plant_a_tag_mapping_…` R→G (on the old code A's item ended up with A's own tag "Özel") | this round |

**Correction to §12.1:** "File packages still record id mappings … (not read for trust)" was wrong: a stored mapping is read by every
later import (TV-01). Folder mappings (`SyncSourceMap`) are still recorded for a file's claimed device; each is chosen by the user in
the review.

### 13.1 Verification (this PC, synthetic data only)
- Sync integration namespace: 113/113.
- Full suite (`dotnet test --solution ArchiveX.sln`, Debug): **2636 total, 2587 passed, 0 failed, 49 skipped**. A first run had one failure in an unrelated Presentation test (`AdvancedSearchViewModelTests.Content_indexing_settings_show_the_choice_and_leftover_text`, `HasError` true after toggling content indexing); it passed alone (9/9) and in the second full run. Cause not established.
- Not run this round: release pipeline, real-app walk, CI.
