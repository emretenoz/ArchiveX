# Check #2 — Final independent re-audit

Auditor: Claude Fable 5.2 (independent of the remediation work). Date: 2026-11-29.
Subject: branch `check-2-remediation` at `d4d601b`, 53 local commits after `main` = `origin/main` = `d0f9c50`.
This file and `check2-reaudit-probes/` are untracked. Nothing was committed, pushed, merged, installed, signed or published;
no CI run was started; no production source in the repository was changed. `CHECK_2_FABLE_5_2.md` and
`CHECK_2_REMEDIATION.md` were not edited (the original report is byte-identical to the preserved commit `1ba984b`).

## 1. Decision

**NO-GO for a public V1 release.**

The remediation is real and large: of the four original High findings, two are closed at source level and two are closed
for the case I reported but still reproduce in a sibling case. Two release-blocking defects remain, both reproduced:

1. **RA-01 (High, CHECK2-001 residual):** items of a removed folder are stranded in Trash for good if that folder was
   renamed, moved or its drive is gone — and the folder can then never be registered under its new path.
2. **RA-02 (High, CHECK2-032 residual):** Roll back still permanently deletes the verified copy when it is still a staging
   file (journal step *Prepared*) and the original no longer exists.

Independently of those, none of the external verifications the milestone requires has been performed (clean-machine
install, removable/FAT media, real Recycle Bin, two PCs, installed-MSIX isolation, Narrator / high contrast / 200 %).
§9 lists exactly what would turn this into a CONDITIONAL GO.

## 2. Verified baseline

| Developer claim | Independent result |
|---|---|
| Branch state, no push/merge | Verified: `check-2-remediation` @ `d4d601b`, clean tree, no `origin/check-2-remediation`, `main` and `origin/main` unchanged at `d0f9c50` |
| 2,471 tests: 2,422 passed, 0 failed, 49 skipped | **Reproduced** with the official pipeline at `d4d601b` (224 s) |
| Local Release pipeline passed; unsigned MSIX verified | **Reproduced**: `ArchiveX_0.2.0.0_x64_unsigned.msix`, 101,359,433 bytes, 644 entries, package verification passed |
| Version `0.2.0-preview` / `0.2.0.0` | Verified in the release manifest and `AppxManifest.xml` |
| Schema 15 | Verified: a library opened by the new build reports `user_version` 15 with 15 migration rows |
| All 37 findings addressed | Changes exist for all 37. **Not all are fixed** — see §4 |

Environment: same PC as the first audit (Windows 11 Pro 10.0.26300, .NET SDK 10.0.404, one NTFS volume, not elevated).

## 3. Methodology and evidence levels
- Official pipeline first, unchanged, output outside the repository.
- My original probes (`check2-probes/*.cs`) re-run unchanged against the fixed code in a scratch copy of the branch, plus
  new probes for sibling paths (`check2-reaudit-probes/`).
- Five read-only reviewers traced the fix diffs by area (file operations; plugins and worker; sync; database, release and
  packaging; UI, Trash, accessibility, localization). I re-checked their release-relevant claims in the code or by
  experiment before recording them.
- One cross-build migration experiment and one fault-injection experiment (delay inserted in the scratch copy only).

**A** = reproduced by a test/experiment or by inspecting a built artifact · **B** = confirmed by my own reading ·
**C** = reviewer's reading, not re-verified by me · **Env** = needs hardware, a clean machine or settings changes.

"Code fixed" (a change exists), "tested locally" (the developers' tests pass) and "independently verified" (A or B here)
are kept apart in the matrix.

## 4. Finding matrix (all 37)

| ID | Orig. sev. | Result | Independent evidence | What remains |
|---|---|---|---|---|
| 001 | High | **PARTIALLY FIXED** | Trash page, restore and re-add logic exist (C); dialog texts now true in en/tr (C); no purge/empty-trash code exists, so no file-loss path (C). **Dead end reproduced (A): RA-01** | RA-01; Narrator on the page (Env) |
| 002 | High | **PARTIALLY FIXED** | 12 executable extensions refused by the manifest parser (A, original probe); service re-checks the chosen path, MotW written before the rename (B/C) | `xml` is on the allow-list (active content in browsers/Office); MotW failure ignored; destination check still a bare `StartsWith` (RA-07) |
| 003 | High | **UNVERIFIED (clean machine)** | Package now self-contained: `includedFrameworks 10.0.15` in all three runtimeconfigs, `coreclr.dll`, `hostfxr.dll` present (A) | Never started on a PC without .NET; the test suite runs worker and host framework-dependent, so the shipped layout is exercised by nothing but the build |
| 032 | High | **PARTIALLY FIXED** | Committed copy is kept when the original is gone/changed/offline (A, original probe; B). **Staging copy still deleted (A): RA-02** | RA-02 |
| 004 | Med | VERIFIED FIXED | 4 crash points: item stays attached after scan + Resume (A, original probe) | Paths of a never-resumed operation stay invisible to scans with no UI hint (Low) |
| 005 | Med | VERIFIED FIXED | Destination write time equals the source's (A, original probe) | Catalog stores the source time for copies; differs on FAT (Low) |
| 006 | Med | PARTIALLY FIXED | Zone written on the staging part before the final name (C) | Write failure ignored and not logged; no independent test run |
| 007 | Med | **PARTIALLY FIXED** | Original one-package attack closed: local value trusted against a package base only if this catalog exported it (B, `ThreeWay.cs:48`). Review lists changes; Apply intersects with reviewed rows (C) | **RA-03**: base not bound to a device; two packages bypass the ledger (B); review omits fields of created items (C); peer text not neutralised (C) |
| 008 | Med | VERIFIED FIXED | Per-file and total bounds in the parser (C) | Connection/app exception filters not widened (Low) |
| 009 | Med | VERIFIED FIXED | Registry re-loaded and gate re-checked after registration (C) | Host slot leaks if the re-load throws (Low, RA-07) |
| 010 | Med | PARTIALLY FIXED | Different publisher string → no grants, disabled, named in preview (C) | Publisher is an unsigned string anyone can copy; same data folder is handed over; reinstall over "removed, data kept" gives no warning |
| 011 | Med | **PARTIALLY FIXED** | Thumbnails treat an unavailable decoder as transient (C) | Media-analysis job untouched (0 commits on the handler, B): **RA-05** |
| 012 | Med | VERIFIED FIXED in source · **UNVERIFIED in MSIX** | No fallback to an unrestricted worker (C) | Installed-package behaviour (Env). Residual by design: a compromised decoder can read everything the user can and use the network |
| 013 | Med | VERIFIED FIXED by reading | `ConfirmAsync` defaults to Cancel; all bespoke destructive dialogs default to Close (C). Developers' walk: delete dialog opens on Cancel | Focus after deletion never seen live (their walk: blocked); no live pass by me this round |
| 014 | Med | PARTIALLY FIXED | Roll back = "Geri sar" on button/title/confirm/status (C) | Three texts still say "geri al" for roll back (`FileOp_Preview_NeverOverwrite`, `Operations_CancelText`, `Operations_Explanation`) |
| 015 | Med | PARTIALLY FIXED | 38 messages mapped, audit's examples covered (C) | ~150 user-reachable messages show as English inside a Turkish frame; interpolated messages can never match |
| 016 | Med | PARTIALLY FIXED | Duplicates toolbar wraps (C) | Library/Sources fixed widths unchanged; 200 % text unverified (Env) |
| 017 | Med | PARTIALLY FIXED | File-operation rows, Operations, Trash neutralised (C) | Comparison dialog, rename example, import review not |
| 018 | Med | VERIFIED FIXED | Package `0.2.0.0` (A) | Public version is the owner's decision; release notes still say "schema 5 → 14" |
| 019 | Med/Low | VERIFIED FIXED | Hash must match (C) | Unhashed-item branch accepts by size only (Low) |
| 020 | Med/Low | UNVERIFIED (hardware) | Folders probed at plan time (C) | Real media swap (Env) |
| 021 | Low | VERIFIED FIXED | 5 device-path forms refused (A, original probe) | — |
| 022 | Low | PARTIALLY FIXED | `PathPolicy`/`PathKey` keep U+00A0 (A) | `DropImportPlanner.cs:58` still `Trim()` (B); stored keys of existing libraries not migrated |
| 023 | Low | VERIFIED FIXED | 18 cases incl. case, double extension and find/replace bypass all skipped as `ExecutableExtension` (A, new probe) | — |
| 024 | Med (unv.) | **PARTIALLY FIXED · UNVERIFIED** | Per-user Recycle Bin settings read before the shell call (B) | **RA-06**: machine policy (HKLM) not read, missing key = proceed, no post-check; real shell behaviour untested (Env) |
| 025 | Low (unv.) | UNVERIFIED (hardware) | No ids on FAT family; SHA-256 recognition forward-only; roll-back never deletes without an id (C) | Real FAT/exFAT (Env) |
| 026 | Low | PARTIALLY FIXED | Connection slot reserved at accept, released in `finally` (C); sync namespace 12/12 green (A) | Repeated `FileDone` on a *resumed* transfer; revoke during connect; `.partial` files not counted in the inbox cap (all Low) |
| 027 | Low | PARTIALLY FIXED | Row buttons carry the row name (C; developers' walk) | Progress indicators unnamed, no new live regions, preview-overlay arrow keys unchanged |
| 028 | Low | PARTIALLY FIXED | Hardening results enforced; reserved ids refused (C) | Orphan suspended worker still possible on dispose-during-start; its test asserts a counter, not OS processes |
| 029 | Low | VERIFIED FIXED | Pipeline enforced clean tree and a real test summary in my run (A); `-Force` guard, pinned SHAs, no cancel (C) | CI not run with the pinned workflow; stale header comment |
| 030 | Low | PARTIALLY FIXED | Regex timeouts, relative paths redacted (C) | Over-redaction of type names; frame probe still writes anywhere when both variables are set |
| 031 | Info | PARTIALLY FIXED | "No network" statements corrected (C) | About link still targets the private repository (owner gate) |
| 033 | Med | PARTIALLY FIXED | Pending file operations in a restored backup are held (B, `DatabaseRestorer.cs:149–152`) | Pending import / vault-restore / automation jobs still start by themselves after a restore |
| 034 | Low/Med | VERIFIED FIXED | Resume enqueues a missing job; discard when nothing started (C) | — |
| 035 | Low | VERIFIED FIXED | Missing database no longer becomes an empty library; history guard; backup reuse (C) | Backup-reuse fingerprint covers the first 64 KiB only (Low); RA-04 |
| 036 | Low | VERIFIED FIXED | User stop wins (C) | — |
| 037 | Med | VERIFIED FIXED by reading | Full wrapping paths; preview names the copy that stays (C) | Not seen live by me after the fix |

Totals: **14 verified fixed** (004, 005, 008, 009, 013, 018, 019, 021, 023, 029, 034, 035, 036, 037), **19 partially
fixed** (024 among them, also unverified), **3 unverified pending environment** (003, 020, 025) and **1 verified in source
but unverified in the installed package** (012). No finding is *still broken* in its originally reported form.

## 5. New findings

### RA-01 — A removed folder that changed its path strands its items in Trash (High, A)
- *Reproduction* (`check2-reaudit-probes/MultiStorageTests.TrashDeadEnd.snippet.cs`): scan a folder → remove it with its
  items → rename the folder on disk → then:
  - add the renamed folder: `CatalogConflictException: The folder overlaps the removed folder '…\Arşiv' (same folder on the same volume under another path). Add '…\Arşiv' again to bring it back.`
  - add the old path: `ArgumentException: The folder '…\Arşiv' does not exist.`
  - Restore from Trash: `restored 0`, "folders to add again: …\Arşiv".
  - Result: 4 items trashed, 0 active, 0 listed sources. No further action exists.
- *Why it matters:* reorganising is the ordinary reason to remove a folder. The same dead end follows a replaced or
  reformatted drive. Tags, collections and descriptions of every item in that folder become unreachable, and the folder's
  files can never be catalogued again under the new path. The UI reviewer adds (C) that the specific guidance in the
  exception is flattened to the generic "This conflicts with something that already exists."
- *Root cause:* restore is refused while the source row is "removed", removed sources are hidden with no way to forget or
  re-point them, and the overlap rule matches the removed source by folder identity.
- *Required:* let a removed source be re-pointed (the relocation logic exists for listed sources) or adopted when the new
  folder has the same identity; allow restoring items of a removed folder as Missing/Offline; show the real message.
- *Regression test:* the probe, asserting the items are active after adding the renamed folder.

### RA-02 — Roll back deletes the verified staging copy when the original is gone (High, A; likelihood low)
- *Code:* `FileOperationExecutor.cs:800`, first statement of `CompensateTransferAsync`:
  `_fs.DeleteOwnFile(staging, row.DestinationFileId); // an uncommitted staging copy is always ArchiveX's alone` —
  unconditional. The CHECK2-032 guard added below it (lines 853–870) covers only a copy that already has its final name.
- *Reproduction* (`Roll_back_at_prepared_keeps_the_verified_staging_copy_when_the_original_is_gone`, Copy and Move): crash
  at the `prepared` hook (1 staging file, journal step Prepared) → original deleted → Roll back → row `RolledBack`,
  **0 files with the content remain**.
- *Related, by reading (C):* on Resume at Prepared, a foreign file at the destination name (lines 437–441) or any I/O error
  on the commit rename (lines 371–374) also deletes the verified staging copy without looking at the source.
- *Assessment:* narrower than the original (the user cannot see the staging file, so the original must vanish for an
  unrelated reason), but it is the same broken invariant — "never touches the only copy" — in the function that was just
  fixed, and the deletion is permanent. Group commit widens the window to 64 files.
- *Required:* before deleting a verified staging file, require the source present and unchanged; otherwise commit it to
  its final name (or keep it and finish the row as kept). Apply the same rule to the two Resume paths.

### RA-03 — Sync: a stored base is not bound to the device it came from (Medium, B + C)
- `ThreeWay.cs:49`: `localKnown = Eq(local, localBase) || …`; `ImportPlanner.Resolve` returns `SetBase = true` for
  `FieldOutcome.Same`. A first package from any device that merely repeats current (or default) values moves the base;
  a second package from any device is then `TakeIncoming` with no conflict. Any item once exported and unchanged since can
  likewise be overwritten by any package that names the exported value (the ledger is per item, not per device).
- What changed since the first audit: the change is now **listed** with both values and applied only if reviewed. The
  review is therefore the only barrier, and it is weaker than it looks (C): a created item shows only its name; a
  smart-collection filter change shows identical text on both sides; values are cut at 500 characters; Apply covers all
  rows behind a "more" button; item names from a package are not bidi-neutralised; a local edit between analysis and a
  batch write is overwritten although the UI says such a record "is left alone".
- *Required for a sync-enabled release:* bind bases and the ledger to the peer device; neutralise package text; show every
  field Apply will write; write with a compare-on-old-value. Otherwise ship V1 with LAN sync and package import off.

### RA-04 — Whole-database foreign-key check inside every migration can lock a library out (Medium, C — not reproduced)
`MigrationRunner` now runs `foreign_key_check` over the whole database in each migration's transaction. A library that
already contains one orphan row fails every pending migration and stays closed; every backup carries the same row, and
the repair tools need an open library. Unlikely (foreign keys are on for every app connection) but unrecoverable in-app.
*Required:* limit the check to tables the migration touched, or report and continue; test with a seeded orphan.

### RA-05 — Media analysis burns through the library while the decoder is unavailable (Medium, B/C)
`MediaAnalysisJobHandler.cs` has no commit on this branch. While the breaker is open or the worker cannot start, every
item is recorded as "unreadable" and the checkpoint advances. A worker that dies before its handshake is classified as
`Corrupt` and cached permanently. This is the scenario CHECK2-012's fail-closed change makes more likely inside an MSIX.
*Required:* pause or defer the job on decoder unavailability; classify start-up death as unavailable.

### RA-06 — Recycle Bin policy check misses the machine policy and fails open (Medium, B; real behaviour Env)
`RecycleBinPolicy.cs:59` reads `Registry.CurrentUser` only. A machine-wide `NoRecycleFiles` policy is not seen; a missing or
unreadable per-volume key means "proceed"; after the shell call only "file is gone" is checked. "Never deletes
permanently" therefore still rests on untested shell behaviour.

### RA-07 — Plugins (Low/Medium, C; allow-list B)
`xml` on the export allow-list; Mark-of-the-Web failure ignored; destination check `StartsWith(_plugins.Layout.Root)`
without separator or resolution and without excluding the data folder and vault; a throwing registry re-load leaks a host
slot; a session opened between "stop sessions" and the removal state can keep running during removal.

### RA-08 — Pairing can end one-sided (Low, A)
Experiment: with the responder delayed 1.5 s before storing the pairing (scratch copy only),
`LanSecurityTests.An_unpaired_device_cannot_open_a_session_or_deliver_anything` fails every time at line 180: the initiator
returns as paired, the responder is stopped before it stores the pairing, and it then refuses the initiator's legitimate
send (`IOException … certificate chain … untrusted`). **This is the recorded intermittent failure's mechanism. It fails
closed and is not a way in for an unpaired device** — I found no state in which an unpinned key gets a session (C). It is a
test race plus a product robustness gap. Without the delay: 12 of 12 runs of the sync namespace green.

### RA-09 — Smaller items (Low/Informational, C)
Connection PRAGMAs are sent as one multi-statement command, the pattern the migration fix removed; `SyncImportChanges`
rows are never pruned; release notes say schema 14 and "verified backup"; workflow header still says "TODO pin";
package size comments say 63 MB; pre-migration backup reuse fingerprints the first 64 KiB only.

## 6. Priority areas

| Area | Result |
|---|---|
| CHECK2-007 schema-15 review | Original attack closed; RA-03 remains. Review list **not seen in the running app by anyone** |
| CHECK2-026 adversarial LAN | Cap fixed; three Low residuals; the adversarial tests use a switch inside product code, not an independent hostile peer |
| Intermittent LAN security failure | Explained and reproduced on demand (RA-08): test instability with a fail-closed product race, not a security defect |
| Worker crash / Windows Error Reporting | One per-process `WerSetFlags(QUEUE \| NOHEAP)` call inside the worker (B). No registry, no machine or user setting, crash detection and breaker unchanged (C). Isolation not weakened |
| Plugin removal | Removal intent persisted before deletion, so a half-deleted package cannot start; retry then "incomplete", retried at next start (C). Ordering gap in RA-07 |
| Migrations 13 → 14 → 15 | **Verified by experiment (A):** a schema-13 library created by the `main` build (7 items, one interrupted file operation) opened by the new build: pre-migration backup written (schema 13, same rows), `user_version` 15, **all 129 schema objects identical to a freshly created schema-15 library**, integrity ok, 0 foreign-key violations, rows intact, checksums 1–13 unchanged. Splitter uses `sqlite3_complete` (C). Gaps: tiny data set; no fixture written by the distributed 0.1.0.0 binary (schema 4); a schema-14 library was not tested by me; RA-04 |
| Installed-package security | **Source-level only.** Nothing in this audit or the remediation ran inside an installed MSIX |
| Decoder residual | Unchanged by design: low integrity protects against writes, not reads or network. Must be stated to users or replaced by an AppContainer before the decoder is called a sandbox |

## 7. Tests executed in this re-audit
| Test | Result |
|---|---|
| `Build-ArchiveXRelease.ps1` at `d4d601b` | Passed: 2,471 / 2,422 / 0 / 49; MSIX built and verified |
| Original Integration probes (10 cases) | 10 passed (032 original, 004 ×6, 005 ×2, undo) |
| New: roll back at *Prepared* (2 cases) | **2 failed** → RA-02 |
| New: rename executable names through the planner (18 cases) | 18 passed |
| Original Plugins probe (13 cases) | 13 passed (control valid) |
| Original Application probes (8 cases) | 6 passed; 2 "failed" because that probe calls the template engine directly while the fix is in the planner — superseded by the 18-case probe |
| New: Trash after folder rename | **Failed** → RA-01 |
| Sync namespace × 12 | 12 × 87 passed |
| LAN test with delayed responder | Fails deterministically at line 180 → RA-08 |
| Cross-build migration 13 → 15 with schema comparison | Passed (§6) |
| MSIX inspection | Runtime bundled, 0 pdb, no test/sample content, capabilities unchanged |

## 8. Not executed, blocked, or requiring other environments
Not performed by me in this round, and **not passed by anyone**:
- **Running application:** a live pass was run after the owner gave permission; see §8a for what it covered. The import
  review UI and the dialogs listed there remain verified by reading only.
- **Clean Windows VM:** install, first start without .NET, upgrade from 0.1.0.0, uninstall (CHECK2-003).
- **Physical USB / FAT / exFAT / second disk:** CHECK2-020, 025; cross-volume move; unplug during a move.
- **Real Recycle Bin:** disabled bin, machine policy, oversized file (CHECK2-024, RA-06).
- **Two-PC LAN:** pairing, transfer, revoke, firewall (CHECK2-006, 007, 008, 019, 026).
- **Installed MSIX:** decoder worker integrity level and start-up, plugin AppContainer (CHECK2-012, 028).
- **Narrator, high contrast, 200 % text and display scaling.**
- GitHub Actions with the pinned workflow; 1,000,000-item benchmarks; power-loss durability.

### 8a. Live pass added after the owner's permission (2026-11-29)
Release build of `d4d601b`, isolated `ARCHIVEX_DATA_DIR` under `%TEMP%\ArchiveX.Tests`, synthetic library, 1320 × 860,
dark theme, UI Automation plus real key presses sent only while ArchiveX was the foreground window. No Windows setting
changed. The app closed cleanly, left no worker process and logged no error. This supersedes the first bullet of §8 for
the items below; everything not listed stays unverified.

| Check | Result (A) |
|---|---|
| 20 destinations, en and tr (Trash is new) | Pass |
| Tab walk of all 20 pages (`check2-reaudit-probes/live-tab-walk-en-redacted.txt`) | Pass: every page cycles, 0 unnamed stops, focus never leaves the window |
| CHECK2-013: Delete key on a tag | **Verified fixed:** dialog opens with focus on Cancel; Enter cancels and focus returns to the row; after a confirmed delete focus moves to the remaining row, and to "New tag" when the list is empty |
| CHECK2-027: row buttons | **Verified for Operations and Recovery:** "Resume: File operation — B", "Roll back: Move of 1 file(s) to …" |
| CHECK2-001: remove folder with 7 items | Dialog defaults to Cancel. Trash page lists all 7 with reason, path, time, tag/collection counts. Ctrl+A selects all; Restore answers "Items of the removed folder … were not restored: add that folder again…" and focus stays on the page. Re-adding through the system folder picker was not driven; RA-01 stands on its service-level reproduction |
| CHECK2-014 (tr) | **Verified on Operations:** button "Geri sar: …", dialog "Yarıda kalan bu işlem geri sarılsın mı?", buttons "Geri sar" / "İptal", focus on İptal. (The three leftover texts in §4 were not looked at live) |
| CHECK2-016 / 037 (tr, 1320 px) | **Verified fixed on Duplicates:** both copies show their full path and are distinguishable; the switch text fits and says "Analiz et" |
| New, Low | On the Trash page the Restore button precedes the list in Tab order, so after selecting rows the user must Shift+Tab back to it |

Not exercised live: the import review list (needs a package and the system file pickers), plugin, pairing, transfer and
conflict dialogs, rename dialog, light theme, narrow windows, and everything that needs Windows settings (Narrator
speech, high contrast, 200 % text and display scaling).

## 9. Required before public release
**Blocking (code):**
1. RA-01 — a way back for items of a removed folder whose path changed or is gone, and registration of that folder.
2. RA-02 — never delete a verified staging copy unless the original is present and unchanged (roll-back and both Resume
   paths), with the probe as regression test.

**Blocking (decide or fix):**
3. Sync (RA-03): fix, or ship V1 with LAN sync and package import disabled.
4. Plugins (RA-07, CHECK2-010): remove `xml`, fix the destination check and the slot leak; state plainly that publishers
   are unverified — or ship with third-party plugins disabled.
5. RA-04, RA-05, RA-06 — each is small; RA-06 also needs the real-shell test.

**Blocking (evidence):** every item of §8 that belongs to a feature shipping enabled; production signing and timestamping;
the public version decision; the About link.

**Then:** repeat this re-audit for the changed areas (file-operation roll-back, Trash/sources, sync if enabled).

## 10. Recommendation
**NO-GO.** Two reproduced High defects remain in exactly the two areas the first audit ranked highest — Trash recovery
and roll-back — and the release evidence that only other environments can provide does not exist yet. The gap to a
**CONDITIONAL GO** is now small and concrete: items 1–2 fixed and re-verified, items 3–5 fixed or the features shipped off,
and the §8 verifications done for what ships enabled.

What is solid and independently verified: the build and its 2,471 tests, the self-contained package, the 13 → 15 migration
on a real cross-build library, scan-versus-resume consistency, modified-time preservation, path policy, rename safety, and
the committed-copy case of roll-back.
