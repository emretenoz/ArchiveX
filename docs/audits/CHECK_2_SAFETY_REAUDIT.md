# Check #2 — Safety re-audit (round 4)

Auditor: Claude Fable 5.2, independent of the remediation work. Date: 2026-11-29.
Subject: branch `check-2-remediation` at `806deac` (15 commits after `d4d601b`, the commit of `CHECK_2_FINAL_REAUDIT.md`).
This file and `check2-safety-reaudit-probes/` are untracked and uncommitted. No production code in the repository was
changed; nothing was committed, pushed, merged, installed, signed or published; no CI run was started; no keyboard or
mouse input was sent and the application was not launched in this round. Earlier reports and their evidence were not
edited.

## 1. Decision

**NO-GO**, on a much narrower basis than before.

- **The file-content loss class is closed.** RA-02 is verified fixed by 47 independent probe cases with SHA-256 checks on
  disk; I found no remaining path that deletes the last recoverable copy of a file.
- **The original Trash dead end (RA-01) is closed**, but the code that closes it introduces or exposes two catalog-integrity
  defects that I reproduced:
  - **SR-02 (High):** pointing a removed (or any) folder at one of its own subfolders starts a path rewrite that never
    ends and nests every catalogued path deeper on each pass.
  - **SR-01 (High where it applies):** on a volume that reports no folder id, adding an unrelated folder silently adopts
    the removed folder's registration; the removed folder's items — with the user's tags — are re-attached to unrelated
    files of the same name.
- **Sync import (RA-03) is still only partially fixed:** a `.axmeta` *file* is trusted as whichever device id it claims
  (SR-04), and one field can be written without being shown in the review (SR-05). Both reproduced.

None of these loses file content. SR-01/02 corrupt the catalog (paths, item-to-file association); SR-04/05 change metadata
without informed consent. §8 states what is needed for a CONDITIONAL GO.

## 2. Verified baseline

| Developer claim | Result |
|---|---|
| Latest commit `806deac`; all changes local and unpushed | **Verified**: HEAD `806deac`, clean tree, no remote branch contains it, `main` = `origin/main` = `d0f9c50` |
| Release pipeline: 2,541 tests, 2,492 passed, 0 failed, 49 skipped | **Reproduced** at `806deac` (229 s); `ArchiveX_0.2.0.0_x64_unsigned.msix`, 101,394,182 bytes, built and verified |
| Schema 16 | **Verified**: a schema-15 library opened by the new build reports `user_version` 16; all 134 schema objects identical to a freshly created schema-16 library; integrity ok; rows intact |
| Original RA-02 probe: 30/30 | **Reproduced**: my earlier probe file, unchanged, 30/30 |
| Real-app walk 34/34; Axe.Windows 0 errors on 20 pages en/tr; keyboard walk 24/24 | **Developer evidence only** (`check2-final-remediation/*.txt`). Not re-run: this round gave no permission for desktop interaction |

## 3. Method
Official pipeline first; then the round-4 diff (`d4d601b..806deac`, 34 source files, +2,104/−254) read by four read-only
reviewers by area, whose release-relevant claims I re-checked by experiment; then my own adversarial probes in a scratch
copy of the branch (`check2-safety-reaudit-probes/`), and two cross-build migration experiments (a schema-15 library
created by the `d4d601b` build, opened by the `806deac` build).

**A** = reproduced by test, experiment or artifact · **B** = confirmed by my own reading · **C** = reviewer's reading,
not re-verified · **Env** = needs hardware, a clean machine or settings changes.

## 4. Status of RA-01 … RA-07

| ID | Status | Independent evidence | What remains |
|---|---|---|---|
| **RA-02** roll-back deletes the last copy | **VERIFIED FIXED** (content) | A: 47/47 probes (§5.1). B: one rule, `ProveOriginalAsync` (size, time, id **and** re-hash), guards every deletion of a journaled copy. C: full call-site table, no unguarded deletion of a verified, journaled copy | SR-06 (truthfulness after a crash, A); Low residuals in §6 |
| **RA-01** Trash dead end | **Original defect VERIFIED FIXED; new defects** | A: my original probe now passes (renamed folder adopted, same id, 4 items back); wrong-folder reattach loses nothing and is reversible; 3 remove/restore cycles keep ids, tag, collection; a copy elsewhere is not silently adopted on NTFS | **SR-01, SR-02** (A); SR-03 (A); a removed folder can never be forgotten and reserves its path (C) |
| **RA-03** sync import | **PARTIALLY FIXED** | A: schema 16 migrates cleanly. C: cross-device base/ledger separation is real for honest devices; LAN packages are checked against the authenticated sender; stale-review protection and compare-before-write are in the write transaction | **SR-04, SR-05** (A); Lows in §6 |
| **RA-04** migration lock-out | **PARTIALLY FIXED** | A: a schema-15 library with one orphan row in `SyncItemState` **stays at schema 15** when opened by the new build (§5.4) | The fix compares violations *after* a migration; a migration that copies the affected table fails first. Low likelihood, total lock-out |
| **RA-05** decoder unavailable | **PARTIALLY FIXED** | C: start-up death is "unavailable", the job stops at the first unavailable file, a crashing file is still recorded and passed | Three attempts in ~6 s against a 30 s breaker cool-down: the job ends Failed, not deferred; the text says it continues later. Bounded, no data effect |
| **RA-06** Recycle Bin | **PARTIALLY FIXED · real shell Env** | B: machine and user settings read; unreadable = refuse; post-check for the `$I`/`$R` pair. B (`FileOperationExecutor.cs:562–567`): "not in the Recycle Bin" is detected and worded truthfully in the row detail | Detection without containment: the operation keeps recycling the remaining rows on that drive and each row ends Succeeded (C). Bin scanned in full per recycled file (C). Real shell behaviour never exercised |
| **RA-07** plugins | **VERIFIED FIXED by reading** | C: `xml` removed; export fails without Mark-of-the-Web; destination check covers data, plugin folders and vault with resolved paths; slot release cannot double | Low: a host that is still starting when removal/disable lands attaches and runs briefly; exports to FAT/exFAT/stream-less shares now always fail with a generic English message; no tests for the slot and removal-order changes (as the developers state) |

### Original Check #2 residuals touched in round 4
| ID | Status | Note |
|---|---|---|
| 014 Turkish roll-back wording | VERIFIED FIXED (C) | Three texts now "geri sar" |
| 022 no-break space | PARTIALLY FIXED (C) | Drop planner fixed; stored keys of existing libraries still not migrated |
| 006 Mark-of-the-Web on copies | PARTIALLY FIXED (C) | A failed zone write is now logged; the user is not told |
| 033 jobs after a restore | PARTIALLY FIXED (C) | Imports, automation and plugin jobs held; a pending vault-restore job and a pending folder removal still start by themselves |
| 010 plugin publisher | STILL OPEN (C) | Reinstall over "removed, data kept" gives the kept data to any publisher without a warning; publisher is an unsigned string |
| 007 | see RA-03 | |
| 024 | see RA-06 | |

Not addressed by the developers in this round, as their ledger states: RA-08, RA-09, and the Low residuals of
015/016/017/026/027/028/030; installed-package behaviour of 003/012.

## 5. Reproduction steps and results

### 5.1 RA-02 — 47/47 (`FileOperations.SafetyReauditProbes.cs` + the earlier probe file)
Invariant checked on disk after every sequence: the SHA-256 of every file given to the operation still exists in the
source or destination folder; no foreign file is changed.

| Sequence | Cases | Result |
|---|---|---|
| Earlier probes (032 original, staging at Prepared ×2, scan/resume ×6, MotW ×2, undo, rename ×18) | 30 | Pass |
| Original deleted **and** a foreign file at the destination name; crash at prepared / committed / finish; Copy and Move; Roll back and Resume; then both actions repeated | 8 | Pass — copy kept as `belge (2).pdf`, foreign file byte-identical, repeats change nothing |
| Original rewritten in place with the same size and the same write time, then Roll back | 4 | Pass — newer original untouched, earlier content kept in ArchiveX's copy |
| Crash inside the roll-back right after the copy was kept, then Roll back again | 2 | Pass — exactly one copy, no staging litter |
| Group copy cancelled after one file's original vanished, then Roll back | 1 | Pass — the vanished file's verified copy is journaled, later committed as `g0.bin` |
| Complete staging file the journal does not know (row Pending), original gone; Roll back and Resume | 2 | Pass — staging kept, its full path in the row detail |

### 5.2 RA-01 (`Hybrid.MultiStorageTests.SafetyReaudit.cs`; paste into the test project, it uses the private `Rig`)
| Probe | Result |
|---|---|
| Re-audit probe: folder removed, renamed, added again | **Pass** — "registered, id same as old: True", 0 trashed, 4 active |
| Reattach (confirmed) to a wrong folder: same names, other content, one file absent | **Pass** — both folders' files untouched; sizes updated by the scan, absent file Missing, tag kept; pointing back restores everything under the same ids |
| Register a copy elsewhere (NTFS) without confirmation | **Pass** — a separate folder; the removed one is not adopted |
| Three remove → restore → restore-again cycles | **Pass** |
| **Unrelated folder on a volume without folder ids** | **FAIL → SR-01** |
| **Reattach into the folder's own subfolder** | **FAIL → SR-02** |
| Reattach onto ArchiveX data / another registered folder / inside one | Refused with a clear message, **but** the folder is already un-removed → SR-03 |

### 5.3 RA-03 (`Sync.SafetyReauditSyncProbes.cs`)
| Probe | Result |
|---|---|
| A and B in sync; a file exported by a third catalog, edited to claim B's device id, with another description | **FAIL → SR-04**: "claimed origin accepted as: <B's id>; conflicts 0, listed changes 1" |
| Package whose manifest omits the `descriptions` category while its item records carry a description | **FAIL → SR-05**: no review row shows the text; all three created items store "GİZLİ AÇIKLAMA" |

### 5.4 Migrations (cross-build, disposable libraries under `%TEMP%\ArchiveX.Tests`)
| Experiment | Result |
|---|---|
| Schema-15 library (7 items, one interrupted file operation) → new build | `user_version` 16, 134/134 schema objects identical to a fresh library, integrity ok, 0 foreign-key rows, 7 items |
| Same, with one orphan row inserted into `SyncItemState` (foreign keys off, external tool) → new build | **Stays at `user_version` 15**; items intact; the migration did not apply |

## 6. New findings

### SR-01 — Unrelated folder silently adopted as a removed folder when the volume reports no folder id (High where it applies; A scripted, prevalence Env)
- *Code:* `StorageIdentity.cs:144–147` returns `Verified` when the serial matches and either side has no folder id;
  `SqliteSourceService.cs:116–117` adopts on `Verified`, before the overlap check, with no confirmation.
- *Reproduction:* storage probe scripted to report no folder id (as the code anticipates for some shares and FAT-family
  media). Register folder, tag `rapor.pdf`, remove folder with items, then add an **unrelated** folder containing a
  different `rapor.pdf`. Output: "added unrelated folder: same id as removed = True", Trash empty; after the scan the item
  that carries the user's tag is at the unrelated `rapor.pdf` (same item id), three other items Missing.
- *Impact:* tags, collections and descriptions are attached to other content without any question. No file is touched.
  Whether real exFAT sticks, SD cards or NAS shares report no folder id is **not known** — that is a hardware test.
- *Required:* treat a missing id as *unverified* (ask, default Cancel), exactly as the Locate dialog does for a copy.

### SR-02 — Re-pointing a folder into its own subfolder never terminates and corrupts catalogued paths (High, A)
- *Code:* `BeginRelocationAsync` checks overlap against other folders only; `RelocateBatchAsync` selects rows by the old
  root's key range, in which every rewritten row still lies.
- *Reproduction:* remove folder with items; `ReattachRemovedFolderAsync(id, <root>\Fotoğraflar, confirmed)` → accepted.
  Twelve rewrite rounds each rewrote 4 rows (48 in total) and did not reach 0; paths became
  `…\Arşiv\Fotoğraflar\Fotoğraflar\…(13×)…\rapor.pdf`, still growing.
- *Reach:* Trash → Locate folder… (one confirmation), and, by the reviewer's reading, the existing "point the selected
  folder at its new location" action under Referenced Folders. A user whose files now live in a subfolder is the
  ordinary case.
- *Impact:* an endless scan job, unbounded path growth and search re-indexing, and every location of that folder pointing
  nowhere. Item ids and metadata survive; the paths do not.
- *Required:* refuse a new root inside (or containing) the folder's own current root, or make the rewrite single-pass.

### SR-03 — A refused reattach still un-removes the folder (Low, A)
The removed folder is revived before the new location is validated; a refusal leaves it listed at its old path with its
items out of Trash, while the user sees only an error.

### SR-04 — A metadata file is trusted as the device it claims to be (Medium, A)
- *Code:* `MetadataImportService` takes the peer from the package (`manifest.OriginDeviceId`) for files and for LAN alike;
  only the LAN path checks it against the authenticated sender.
- *Effect:* per-peer agreements — the round-4 fix — are available to anyone who can hand the user a file and knows a
  synced device's id (ids are in every package). The change is listed in the review and applied without a per-field
  decision. With an invented id the earlier two-file sequence still works (reviewer, C).
- *Required:* give per-peer trust only to packages received over the authenticated LAN session; for files, ignore bases
  and the ledger and never move a base.

### SR-05 — A field Apply writes is not shown: description of a created item (Medium, A)
The review lists the description only when the manifest names the category; the reader parses it and the insert writes
it regardless. Contradicts "the review shows every field Apply writes".

### SR-06 — After a crash right behind "copy kept under another name", the row reads "Rolled back" (Low/Medium, A)
Move crashed at *Prepared*, foreign file at the planned name, original gone; roll-back keeps the copy as
`belge (2).pdf` and crashes before the journal write. Next run: `RolledBack/None`, empty detail; the kept copy is not
catalogued and the catalog still shows the vanished original as available. Content is safe; the record is wrong and
gives no pointer. *Required:* journal the chosen name before the rename, or look for it on re-entry.

### Reviewer findings not re-verified by me (C)
- RA-02 residuals: with the **destination** drive offline, "no staging file" is assumed (row may end Rolled back while the
  copy is on the unplugged drive); leftover *unverified* staging at Pending is discarded on size/time/id without a hash;
  a kept staging file that could not be committed stays as a hidden `.axop-*.tmp` with only the row detail pointing at it;
  roll-back re-hashes large originals with no cancellation.
- RA-06: no latch after the first "not in the Recycle Bin"; such rows end Succeeded with issue None; every recycled file
  re-reads the whole bin; files under a volume mount point may be reported as not in the bin.
- RA-03: "resolve all → accept incoming" applies conflicts never loaded; "shown" means loaded (pages of 100), with no
  count confirmation; a huge manifest sequence can make later genuine packages from that device look stale; placeholder
  details replace existing media/text without showing the old values; zero-width characters are not neutralised; 1 MB
  values in the review are a possible hang.
- RA-01: a removed folder cannot be forgotten and keeps refusing later folders at its path; nested removed folders;
  conflict messages embed raw paths and stay English in the Turkish frame.
- RA-05, RA-07, 033, 010: as in §4.

## 7. Blocked or not performed
**Not done by anyone:**
- Clean Windows VM: install, first start without .NET, upgrade from 0.1.0.0, uninstall.
- Physical USB / FAT / exFAT / SD / NAS: decides whether SR-01 is common; also CHECK2-020, 025 and cross-volume moves.
- Real Recycle Bin: disabled bin, machine policy, oversized file (RA-06).
- Two-PC LAN: pairing, transfer, revoke, firewall.
- Installed MSIX: decoder worker start and integrity level, plugin AppContainer.
- Narrator, high contrast, 200 % text and display scaling.

**Not done by me in this round:** any live UI check (no permission was given for desktop interaction; the developers'
walk, Axe and keyboard results are their evidence, not mine); the system folder picker in Locate folder; the sync review
dialog in the running app; CI; 1,000,000-item benchmarks.

## 8. Required release actions
**Code, blocking**
1. SR-02 — refuse or correctly handle a new root inside/around the folder's own root; test with the probe.
2. SR-01 — no automatic adoption without a folder id on both sides.
3. SR-04 and SR-05 — or ship V1 with metadata-file import and LAN sync disabled.

**Code, should precede release:** SR-06, SR-03; RA-04's copied-table case; RA-06 latch and truthful outcome; RA-05 retry
versus cool-down; the pending vault-restore job after a database restore (033).

**Evidence, blocking for what ships enabled:** every item of §7 "not done by anyone", plus production signing and
timestamping, the public version decision and the About link.

**Then** a focused re-check of folder registration/relocation and sync import — not a full audit.

## 9. Recommendation
**NO-GO.** The reason is no longer loss of files: that class is closed and independently verified. It is that the
recovery feature added for RA-01 can corrupt the catalog in two reproduced ways, one of them through a single confirmed
dialog, and that metadata import still trusts an unauthenticated file. With §8 items 1–3 fixed and re-checked, and the
§7 verifications done for the features that ship enabled, a **CONDITIONAL GO** would be defensible.
