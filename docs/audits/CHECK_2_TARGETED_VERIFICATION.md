# Check #2 — Final targeted safety verification (round 5)

Auditor: Claude Fable 5.2, independent. Date: 2026-11-30. Subject: `check-2-remediation` at `60a0ef0`.
This report and `check2-targeted-verification-probes/` are untracked and uncommitted. No production code was changed;
nothing was committed, pushed, merged, installed, signed or published; no CI; no desktop interaction. Earlier reports and
evidence were not edited.

The work was interrupted once by a usage limit and then completed; §6 records what that left.

## 1. Decision
**CONDITIONAL GO.** SR-01, SR-02, SR-03, SR-05 and SR-06 are fixed and independently reproduced as fixed; the RA-02
data-loss protections are intact; the remaining corrections hold by reading. SR-04 is fixed in its reported form, with
one reproduced residual (**TV-01**, Medium): a metadata *file* can still plant an id mapping that a later genuine LAN
package follows. Release may proceed only after the conditions in §7: TV-01 fixed or metadata-file import shipped
disabled, the external verifications for what ships enabled, signing and the version decision.

## 2. Verified baseline
| Claim | Result |
|---|---|
| HEAD `60a0ef0`, local only | Verified: clean tree, no remote branch contains it, `main` = `origin/main` = `d0f9c50` |
| Release pipeline, 2,628 tests, 0 failed, 49 skipped | **Reproduced** at `60a0ef0`: total 2,628 / passed 2,579 / failed 0 / skipped 49; unsigned MSIX `0.2.0.0` (101,415,497 bytes) built and verified, 195 s |
| Schema 16 | Verified: a real schema-15 library (built by the `d4d601b` build) opens at `user_version` 16 |
| Auditor probes kept as regression tests | Verified: the three copies in the test tree are identical to my originals except one documented change to the last assertion of the SR-02 probe. That change is correct — my original assertion was too strict (a correct single-pass rewrite legitimately yields one `Fotoğraflar\Fotoğraflar` path) |

## 3. Results per finding

| ID | Result | Evidence |
|---|---|---|
| **SR-02** endless path rewrite | **VERIFIED FIXED** | A: original probe passes. New probes (5/5): into a real subfolder and back to the parent, twice; sibling with a common name prefix; a second relocation over a pending one; a batched rewrite interrupted after one row then finished by a scan. Each asserts every catalogued path is an existing file under the new root, no duplicate paths, same item ids, tag and collection kept, SQLite integrity ok. C: both overlap directions handled in one transaction from a snapshot; range bounds exact |
| **SR-01** adoption without folder id | **VERIFIED FIXED** | A: original probe passes (unrelated folder becomes a separate folder; Trash unchanged). New probe: on an id-less volume an unconfirmed Locate and an unconfirmed Relocate are refused with "could not be verified… the user must confirm" and change nothing; Restore at the unchanged path works; Restore with storage absent brings the folder back Offline at its old path. C: `ProvesSameFolder` requires both ids |
| **SR-03** refused reattach changed state | **VERIFIED FIXED** | A: original 3-case probe passes (data folder, another registered folder, inside one: refused, folder still removed, items still in Trash) |
| **SR-04** file trusted as claimed device | **FIXED as reported; residual TV-01** | A: original probe passes (claimed id → conflict). New: two files from an invented id → the second is a conflict; a forged file with a huge sequence leaves peer state and sequences unchanged. C: every use and every write of bases, ledger, agreements and staleness is gated on how the package arrived; the flag is persisted and not settable by a caller. **A: TV-01 reproduced (§4)** |
| **SR-05** unshown write | **VERIFIED FIXED** | A: original probe passes. New: for 8 of 11 categories (descriptions, favorites, tags, collections, smartCollections, locations, media, contentText) removing the declaration while records still carry the data stores nothing of it. folderPaths, mediaLocation and tombstones were not exercised by the seed data (reviewer reads them as cut at the same single point). Unknown and duplicate category names are ignored; a manifest with no categories stores no gated fields |
| **SR-06** kept copy misreported after a crash | **VERIFIED FIXED** | A: original probe passes (19/19 in that file). New (6/6): the user's own identical file named `belge (2).pdf` is never deleted or altered by roll-back or resume; ArchiveX's kept copy becomes `belge (3).pdf` |
| **RA-02** protections | **INTACT** | A: 30/30 earlier probes + 19/19 safety probes, content checked by SHA-256 |
| **RA-04** migration with an orphan row | **VERIFIED FIXED** | A: real schema-15 library with one orphan in `SyncItemState` now migrates to 16; 7 items intact; integrity ok; pre-migration backup written; the orphan is carried over (2 reported violations, both the pre-existing one), none introduced |
| RA-04 foreign-keys-off path | VERIFIED by reading (C) | Pragma switched outside the transaction and restored in `finally`; every connection open re-issues `foreign_keys = ON`, so a pooled connection cannot carry the relaxed mode into app writes; relaxed mode only when a check already reports violations; "new" judged by missing parent key. Low: the result depends on the order in which SQLite lists child tables (holds for the shipped scripts; failure direction is a rollback) |
| RA-05 decoder retry | VERIFIED by reading (C) | Retry is a stored Pending state with a next-attempt time, capped at 5 min; no slot or lock held; 3 attempts |
| RA-06 Recycle Bin | VERIFIED by reading (C) · real shell Env | First affected row carries `NotInRecycleBin`; later moves keep their original, later duplicates are skipped; latch is per operation and per volume, rebuilt from the journal |
| 033 jobs after restore | VERIFIED by reading (C) | Folder removal paused and vault restore interrupted in a restored backup; what still starts is scans, checks and analysis |
| 010 / RA-07 plugins | VERIFIED by reading (C) | Kept data not handed to another publisher; slot released exactly once; a host that finishes starting after a revoke is ended, not attached. The only new deletion call in the executor since `806deac` is guarded by `ProveOriginalAsync` and a file-id check |
| Intermittent plugin test | Not reproduced | A: `PluginsViewModelTests` class 15/15 green. Reviewer's reading: the new cancel/wait code is not on that test's path; most likely an older, cosmetic race between unsequenced list refreshes in the view model (a stale row until the next refresh), or the host missing its start deadline under load. Cause not established |

## 4. Residuals

### TV-01 — A metadata file can plant an id mapping that a later genuine package follows (Medium, A)
- *Code (C):* `SyncIdMap` is keyed by `(kind, foreign_id)` with no origin; it is written at the top of `ApplyBatchAsync` for
  every import, authenticated or not, and looked up without regard to origin. Item records may carry aliases (`aka`).
- *Reproduction* (`Sync.TargetedVerificationSyncProbes.cs`, `A_file_cannot_plant_an_id_mapping_that_a_later_genuine_package_follows`):
  A and B are paired and agree on item L. B has an item X that A has not seen. A file carries X's record with
  `aka: [L]` and L's name and description. A imports the file, answering its one conflict with *keep local*. Output:
  "id mapping stored for X: [3:<L>]; X exists on A as its own item: False". Then B's genuine package, opened as
  LAN-received: "listed changes on L: [Update/Description, Update/Collections]; conflicts on L: 0; rows for X: 0".
- *Impact:* the paired device's unrelated item is applied onto an existing local item as ordinary listed changes of a
  trusted sync, and the new item is not created. The attacker needs item ids (present in any export) and the user to
  import one crafted file; nothing in that file's own review shows the effect. Metadata only; no file is touched.
- *Required:* do not write id mappings for unauthenticated imports, or key them by origin and honour them only for
  packages from that authenticated origin.

### Other residuals (not blocking)
| Item | Severity | Evidence |
|---|---|---|
| The LAN inbox derives the "authenticated sender" from the file when listing; a file placed in the inbox folder by another process of the same user would be trusted | Low (conceded by the developers; needs local access) | C |
| An overlapping relocation is one large write transaction (other writers may hit the 5 s busy timeout on very large folders) | Low–Medium, availability only | C, not measured |
| A paused scan's checkpoint may survive a relocation into a subfolder | Low–Medium, candidate | C, not traced to the end |
| Automatic drive-letter follow for listed folders still accepts a serial match without folder ids (needs a second volume with the same serial) | Low | C |

## 5. Tests executed
Release pipeline (2,628 / 2,579 / 0 / 49); earlier auditor probes 60/60 (30 + 19 + 2 + 9); new targeted probes 17/17
(relocation and identity 5, sync files 6, kept-copy safety 6); the id-mapping probe, which **fails = TV-01**; cross-build
migration with an orphan row; plugin view-model class × 15.

## 6. Limits of this verification
- RA-05, RA-06, 033, 010/RA-07 and the foreign-keys-off path are verified by a reviewer's reading plus the developers'
  passing tests, not by experiments of my own (RA-04's outcome was confirmed by experiment).
- Stale-review behaviour: by reading only. Three sync categories (folder paths, media location, tombstones) were not
  exercised by my SR-05 probe.
- The id-mapping probe first failed in its own setup; the corrected probe is the one in the probes folder.

## 7. Conditions for release
1. Fix TV-01 and have the probe pass, or ship V1 with metadata-file import disabled.
2. External verifications, none of which has been performed by anyone: clean Windows VM install/upgrade/uninstall;
   physical USB/FAT/exFAT/NAS storage; real Recycle Bin behaviour; two-PC LAN; installed-MSIX worker and plugin
   isolation; Narrator, high contrast, 200 % scaling. Each is required for the feature it covers if that feature ships
   enabled.
3. Production signing and timestamping, the public version decision, the About link.

## 8. Recommendation
**CONDITIONAL GO.** No open High finding remains, and the previous blockers are demonstrably fixed. It is not a GO:
TV-01 is open, and the §7 evidence from other environments does not exist yet.
