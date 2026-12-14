# File operations (Phase 19, Phase 20)

Status: implemented in Phase 19 (ADR-143 … ADR-148); bulk rename, undo/redo and presets added in Phase 20 (ADR-151 … ADR-154, §16–§19). This document states what ArchiveX does to files on disk, what it guarantees, and
where the guarantees end. Code: `ArchiveX.Domain/FileOperations`, `ArchiveX.Application/FileOperations`,
`ArchiveX.Infrastructure/Catalog/SqliteFileOperationStore.cs`, `ArchiveX.Storage/FileOperations`, `ArchiveX.Presentation/ViewModels/FileOperationViewModels.cs`,
`ArchiveX.App/Views/OperationsPage.xaml`, `FileOperationDialogs.cs`. Tests: `tests/ArchiveX.Integration.Tests/FileOperations`.

## 1. What exists

| Operation | Where | What it does to files | What it does to the catalog |
|---|---|---|---|
| **Copy to folder…** | Library details pane and context menu | Reads the selected items' files (a referenced file, or the vault copy) and writes verified copies into the chosen folder. Originals are only read. | Inside a registered folder: a further location of the **same** item. Elsewhere: nothing (the copy is not catalogued). |
| **Move to folder…** | Library details pane and context menu | Moves referenced files into a registered folder: one rename on the same volume; across volumes copy → verify → original to the **Windows Recycle Bin**. | The location keeps its id and gets the new path, folder, file id and hash: item, tags, collections, favorites and search follow. |
| **Clean up…** | Duplicates page | Sends marked extra copies of byte-identical files to the **Windows Recycle Bin**, after re-hashing each one and the copy that stays. | The location becomes Deleted; an item left without any copy goes to ArchiveX Trash (restorable). |
| **Compare the two items** | Library (two selected: button and context menu) | Reads both files (SHA-256) — read-only. | Nothing. |
| **Find duplicates in the background** | Duplicates page switch | Off by default. When on, the read-only duplicate analysis runs at maintenance priority at most once a day. | Stores hashes (as the Analyze button does). |
| **Operations page** | Sidebar | Lists every operation, its state, counts and per-file results; Resume, Roll back, Pause, Cancel. | — |

| **Rename files…** (Phase 20, power tools on) | Library context menu, Shift+F2, bulk and details buttons | Gives referenced files new names in their own folders from a naming template: one rename each, never a copy (§16). | The location keeps its id and gets the new path; the display name follows only while it was the file name. |
| **Undo… / Redo…** (Phase 20, power tools on) | Operations page, Ctrl+Z / Ctrl+Y on the selected operation | Renames files back (or again) after re-checking that each is unchanged (§17). Previewed and approved like any operation. | As for a move. |
| **Presets** (Phase 20, power tools on) | Rename dialog; Settings → Power tools (import, export, delete) | None: a preset only fills a dialog (§18). | None. |

Not offered (ADR-144, ADR-152): Replace on conflict, permanent deletion of any user file, secure erase, editing file contents, undo of
copies, Recycle Bin clean-ups and cross-volume moves, file-moving automation rules, plugin access to file operations, sync.

## 2. Ownership

| Kind | Example | May a file operation change it? |
|---|---|---|
| Catalog-only change | Remove from ArchiveX (Trash), tags, collections | Not a file operation; files untouched (Phase 4). |
| Managed file (vault blob) | `vault\blobs\ab\cd\<sha256>` | **Never moved or deleted** by file operations. It can be the source of a copy (export) and counts as the copy that stays during clean-up. The vault keeps its own retention rules. |
| Referenced file | a file in a registered folder | Only through an approved plan: copied (read), moved (renamed or copied+recycled), or recycled as a duplicate. |
| Destination file ArchiveX created | staging `.axop-*.tmp`, a committed copy | ArchiveX may remove its own staging file at any time, and its own committed copy during a roll-back — only when the file id and SHA-256 are the ones it recorded. |

A catalog entry is not permission: nothing happens to a referenced file without a plan the user previewed and approved (test:
`Planning_and_discarding_change_nothing_on_disk`, `An_unapproved_or_discarded_plan_never_runs`, `Only_the_approved_rows_run_…`).

## 3. Safety invariants

| # | Invariant | How it is enforced | Tested by |
|---|---|---|---|
| 1 | No source is removed before its destination is verified | The only removal of a source is the Recycle Bin call at the `Committed` step, reached only after the staging copy's SHA-256 equalled the source's on an independent re-read; before the call the destination must still have the recorded file id (and, after a restart, the recorded SHA-256) and the source must be unchanged | `A_copy_that_does_not_verify_…`, `A_destination_modified_after_it_was_verified_…`, kill tests |
| 2 | Nothing is silently overwritten | All renames pass "no replace"; staging files are created with `CreateNew`; every row re-checks that the final name is free; conflict policies are Skip (default) and Keep both | `Conflicts_are_never_overwritten_…`, `A_destination_that_appears_after_the_preview_…` |
| 3 | Destructive steps need authorization | Approval of the exact stored rows; the executor refuses unapproved plans | `An_unapproved_or_discarded_plan_never_runs` |
| 4 | Cancellation leaves no unverified replacement | Cancellation is honoured between rows; an in-flight copy's staging file (and uncommitted verified staging files of its group) are removed | `Cancellation_mid_copy_removes_the_staging_file_…` |
| 5 | The catalog never claims success before the disk | A row's final step and its catalog change are one SQLite transaction, written after the file effect | `A_database_failure_after_the_file_moved_…` |
| 6 | File success + database failure is recoverable | The row stays at its last durable step; the next run applies the catalog change | same |
| 7 | Replay never repeats a destructive effect | Steps are conditional on the step the executor saw; a source already gone with a verified copy is treated as recycled | `…resume_completes_it` (recycled once), idempotency check |
| 8 | Temporary files never look committed | Staging names `.axop-<operation>-<row>.tmp` (hidden from scans by the `*.tmp` default exclusion); the final name appears only by rename | kill test at `copying` |
| 9 | A disconnected source is not a deleted source | Absent file + unreachable root = Offline (row fails, nothing else happens) | `A_disconnected_source_is_offline_never_missing_…` |
| 10 | A failed batch reports every row | Each row has its own outcome; the job does not stop for one file | `Permission_disk_full_lock_and_offline_errors_…` |
| 11 | Roll-back never overwrites newer changes | Roll-back deletes only files with ArchiveX's file id and SHA-256; renames back only into a free path | `Roll_back_after_a_crash_…` |
| 12 | File contents are never modified | Sources are opened read-only; destinations are new files | `Copy_verifies_keeps_the_original_…` (fingerprint) |
| 13 | External changes are detected | Size, write time and file id re-checked before every change | `A_source_changed_after_the_preview_is_skipped`, `…rehashes_both_copies…` |
| 14 | Links and scope escapes are controlled | ADR-147, §8 | `Move_destination_must_be_a_usable_registered_folder_…` |
| 15 | Existing security boundaries hold | ADR-148 | `FileOperationBoundaryTests` |

## 4. Life of an operation

```
request ──planner──▶ Planned (rows stored) ──preview──▶ approve ──▶ Approved + FileOperation job ──▶ Finished
                        │                                                │
                        └──── discard (rows deleted) ◀───────────────────┤ crash / cancel / pause: job Interrupted, Cancelled, Paused
                                                                         └──▶ Resume (same rows) or Roll back (compensate)
```

Each row has one action and a path of journal steps (`OperationSteps`, Domain):

| Action | Steps | Meaning of the middle steps |
|---|---|---|
| Copy | Pending → Prepared → Done | Prepared: verified staging copy (hash, staging file id recorded) |
| Rename (same-volume move) | Pending → Prepared → SourceRemoved → Done | Prepared: intent with the file id; SourceRemoved: renamed |
| CopyThenRecycle (cross-volume move) | Pending → Prepared → Committed → SourceRemoved → Done | Committed: final name, file id; SourceRemoved: original in Recycle Bin |
| Recycle (duplicate clean-up) | Pending → Prepared → SourceRemoved → Done | Prepared: both copies re-hashed equal |
| Skip | Pending → Done | planned skip with its reason |

Outcomes: Succeeded, Skipped, Failed, NotStarted, RolledBack, SourceKept (move: verified copy made, original kept), Blocked (needs review).
Counts are always shown in full ("82 done, 3 skipped, 1 failed, 4 not started"); only a batch where every row succeeded is "Completed".

## 5. Copy

Source opened read-only with read sharing only (no other program can write it during the copy) → streamed into the staging file in the
destination folder (1 MiB pooled buffer, pre-allocated) while SHA-256 is computed → flushed to disk → source re-checked unchanged →
staging re-read and compared → write time and Mark-of-the-Web zone applied → journal `Prepared` → rename to the final name (no replace)
→ journal `Done` with the catalog change. Free space is checked at planning (cumulative, plus a 64 MiB margin) and again per row. A
vault copy is checked against its content address as well (a damaged blob fails the row with "run vault verification").

## 6. Move

**Same volume** (same serial and the same volume path as Windows names it): one rename through the file's handle, identity-checked, no
replace, no copy fallback. **Across volumes**: copy as in §5 → `Committed` → destination re-checked as ArchiveX's own, source re-checked
unchanged → Windows Recycle Bin → source verified gone → `SourceRemoved` → catalog. Between `Committed` and the Recycle Bin call **both
copies exist** (by design; never neither). Atomicity across volumes or shares is not claimed.

The Recycle Bin is used only for local fixed drives with a Recycle Bin and paths the shell accepts (≤ 259 characters). On removable and
network drives, and for longer paths, the original is **kept** and the row ends as "Copied, original kept" (announced in the preview).
If Windows asks to delete a file permanently (for example too large for the Recycle Bin), ArchiveX's request carries
`FOF_WANTNUKEWARNING`, so the question is shown; "no" keeps the original. ArchiveX never deletes a user file permanently.

A loopback share or `subst` drive pointing at the same disk counts as another volume (copy and verify): the safe direction.

## 7. Duplicate clean-up

Only copies the user marked; at planning each needs a current SHA-256 (from duplicate analysis) and a surviving copy outside the plan
(a vault blob in use, preferred, or another available referenced copy with the same current hash). At execution both files are
re-hashed; any difference skips the row. The last copy of any content is never removed (`LastCopy`). Vault blobs are never candidates.

## 8. Links, reparse points and identity

Destination links/junctions/mount points are refused ("choose the folder it points to"), checked again per row. Destinations inside the
data folder or vault are refused, also through aliases (resolved paths). Source links and folders are skipped; cloud placeholders are
not read (no download). Probes, opens, renames and roll-back deletes go through handles opened with `FILE_FLAG_OPEN_REPARSE_POINT` and
compare file ids read through those handles.

Remaining time-of-check/time-of-use windows (ADR-147): staging files are created by path in the destination folder (a folder swapped
after the per-row check receives only ArchiveX's own staging file); the Recycle Bin call takes a path (the shell has no handle API), so
a source replaced in the microseconds between its identity re-check and the shell call would itself go to the Recycle Bin (restorable).

## 9. Batches, cancellation, recovery

Rows run in order; a row's problem ends that row only. Copies and same-volume renames are committed in groups of up to 64 rows
(64 MiB for copies) — fewer journal transactions; each row keeps its own steps. Pause and Cancel take effect at the next safe point: a
copy in progress is stopped and its staging file removed (also the uncommitted verified staging files of its group), unfinished rows stay
"not started" and can be resumed or rolled back. After an unexpected end the
job is Interrupted and waits on the Operations page (the source drive may be gone; moving files is the user's call).

| Interrupted at | On disk | Resume | Roll back |
|---|---|---|---|
| copying | partial staging file | removed, row starts again | removed, NotStarted |
| prepared | verified staging file (or, if the rename happened, the final file with the recorded id) | staging re-hashed, committed | staging/own copy removed (id + hash), RolledBack |
| committed (cross-volume) | final file + original | destination re-verified, original to Recycle Bin, catalog | own copy removed if original intact, RolledBack |
| source-removed | final file; original in Recycle Bin | catalog updated | finished forward (Succeeded, "already in the Recycle Bin") |
| rename prepared / renamed | file at old or new path (recorded id) | rename done or finished | renamed back into the free old path, RolledBack |
| before the final transaction | file effect complete | catalog change applied | as above |

These are verified by in-process crashes (`FileOperationRecoveryTests`) and real `Process.Kill` of a job process at each point
(`FileOperationProcessKillTests`). Process-kill evidence only: a power loss can also lose the drive's write cache; ArchiveX flushes each
copy (`FlushFileBuffers`) and SQLite commits with `synchronous=FULL`, but cannot prove more than the storage stack guarantees.

## 10. Undo

Roll-back (§9) applies to unfinished operations. Finished operations are undone through the Phase 20 command model (§17), which is
shown only with power tools on; without them, the preview says, as in Phase 19, that a finished operation cannot be undone in ArchiveX.
Originals removed by a cross-volume move or clean-up are in the Windows Recycle Bin (restorable there, not by ArchiveX); copies can be
removed like any other file.

## 11. Multi-storage and device sync

Sources must be Available (Phase 15 state, identity verified) to be read or written; an Offline, Unreachable or IdentityMismatch source
yields a per-row "drive not connected (offline, not deleted)". A disconnected drive during execution is detected by an unreachable root
(real `subst` removal in tests). A drive letter reused by another device is caught by Phase 15's identity check before a plan can use the
source. Device sync is unchanged: portable packages do not contain the file-operation tables, and moved items keep their item id (the
identity sync uses). Real removable devices were not used in Phase 19 testing (§14).

## 12. Catalog consistency

A move updates the location in place (same id), with the destination folder's scan number, so the next scan of either folder sees no
Missing file and no new item (`Same_volume_move_is_one_rename_…`, 10k move test with scans of both folders). Search documents are rebuilt
for the item in the same transaction. A copy into a registered folder adds a location of the same item; the scan that follows recognizes
it. A recycled copy's location becomes Deleted; duplicate counts drop. A catalog change that would conflict (the new path is already
catalogued) is not forced: the row is Blocked and the file stays where the disk has it.

## 13. Performance (PERFORMANCE §24)

Measured on the development machine (NVMe, Windows 11, Debug build, Defender on): a 512 MiB file copies with verification at about
211 MiB/s; small files cost about 7.5 ms each (flush to disk, independent re-read, rename, journal); same-volume moves about 1–2 ms each;
10,000 copies took 82.7 s and 10,000 moves 21.8 s; planning 10,000 rows about 1 s. Details: PERFORMANCE §24.

## 14. Known limitations

- No physical second volume or removable device was available: cross-volume moves were verified through the loopback share
  (`\\localhost\C$`, a real cross-device rename refusal and SMB copy) and a forced cross-volume mode on one NTFS volume; the manual check
  with removable storage that the milestone asks for is **not done**.
- The real Windows Recycle Bin is not used by automated tests (a simulated one is); the shell call was exercised once in the real-app
  walk (one 59-byte synthetic file, found in the Recycle Bin afterwards with its original folder; PROGRESS, Phase 19). The "too large
  for the Recycle Bin" prompt path (`FOF_WANTNUKEWARNING`) was not triggered on a real drive.
- No undo of copies, Recycle Bin clean-ups or cross-volume moves; no Replace; bulk rename only within a file's own folder (§16, §17).
- Small-file copy throughput (§13).
- Time-of-check/time-of-use windows in §8.
- File operations are not offered to automation rules or plugins.

## 15. Running the tests

```
dotnet test --project tests/ArchiveX.Integration.Tests/ArchiveX.Integration.Tests.csproj --filter-namespace "ArchiveX.Integration.Tests.FileOperations"
```

All destructive tests work in `%TEMP%\ArchiveX.Tests\<guid>`; the test file system refuses any path outside it (plus a `subst` letter or
loopback share a test created). The loopback-share test is skipped when the administrative share is not reachable; the `subst` tests
are skipped when no drive letter is free.

Phase 20 tests in the same namespace: `RenameTests`, `UndoTests`, `RenameProcessKillTests` (10,000 rows with `ARCHIVEX_STRESS=1`).

## 16. Bulk rename (Phase 20, ADR-151)

**What changes.** Only the names of referenced files in available, writable registered folders; each file stays in its own folder.
Vault items have no name on disk (their display name is edited in the catalog: *Edit details*, F2 — a different, catalog-only action).
A rename is a Phase 19 plan of `Rename` rows: one handle-based, identity-checked rename with no replace, never a copy. The item keeps
its id, tags, collections, favorite, media facts and stored hashes (a rename changes neither content nor write time). The display name
becomes the new file name only if it was still the old file name; a name the user chose is kept. Search is reindexed in the same
transaction.

**Naming template.** Literal text and tokens: `{name}` (current name without extension), `{ext}`, `{n}` / `{n:3}` (counter, zero-padded
width 1–9), `{modified}` / `{modified:yyyy-MM-dd}` (last-write time, local), `{taken}` / `{taken:…}` (capture date from media analysis),
`{folder}`, `{width}`, `{height}`. `{{` and `}}` are literal braces. Date formats may contain only `y M d H h m s - _ .` and spaces.
Then an optional literal find/replace, the letter case of the name (keep, lower, UPPER, Title — in the UI language: Turkish `i → İ`,
`ı → I`; culture-independent casing leaves `ı` unchanged), and the extension's case. The extension itself is never changed. A token
with no value for a file (no capture date, no pixel size) skips that file (*TokenUnavailable*) — nothing is guessed.

**Counter order.** By folder, then current name (default), last-modified time or capture date (files without one last). Related files
(same folder and name, another extension: `DSC_0042.NEF` + `DSC_0042.jpg` + `dsc_0042.xmp`) form one group with one counter value and
one new name; selected or not, catalogued related files join when *Rename related files with them* is on (default). Files that are not
catalogued (for example a sidecar type excluded from scans) are not renamed.

**Collisions — all found before execution and shown per file.** A file or folder with the new name on disk (*DestinationExists*), a
catalogued path with that name even if Missing, two files of the batch wanting one name (*DuplicateTargetInBatch*), a name held by a
file of the batch that does not run, and cycles (`a → b`, `b → a`: *RenameCycle*, both keep their names; breaking a cycle would need a
temporary name a crash could leave behind). With *Keep both* the next free `name (2).ext` is used instead of skipping. Chains
(`1 → 2`, `2 → 3`, `3 → 4`) run from the end so every target is free when its turn comes. Invalid names (reserved device names such as
`CON` or `LPT1`, trailing dot or space, an empty name, more than 255 characters, paths that would be too long) are refused per file.
Case-only renames (`rapor.PDF → RAPOR.pdf`) are supported.

**Between preview and execution** each row is re-checked as for a move (size, write time, file id; target still free; folder still a
real folder). A file edited, replaced or moved since the preview is skipped (*SourceChanged*); a target that appeared is skipped
(*DestinationExists*); nothing is overwritten. Measured: 10,000 files planned in ≈ 1.0 s and renamed in ≈ 9 s (PERFORMANCE §25).

## 17. Undo and redo (Phase 20, ADR-152)

**What can be undone.** Each operation kind declares it: bulk rename and undo — yes; move — the rows that were same-drive renames;
copy, Recycle Bin clean-up and cross-volume moves — no (the copy may hold later work; the original is in the Windows Recycle Bin, which
ArchiveX does not restore). The Operations page says per operation *Can be undone while the files stay unchanged*, *Partly undoable:
n can, m cannot*, *Undone*, *Redone*, *Being undone* or *Cannot be undone*. Without power tools none of this is shown.

**Undo is a new operation.** *Undo…* plans one rename back per reversible row, newest first, and shows the usual preview; nothing
changes before it is approved. A row is planned only if the file now at the new path is the one the operation moved (file id recorded
when the rename was prepared), with the same size and write time, still catalogued there, its old folder present and its old name free
(or freed by an earlier row of the same undo). Otherwise the row is skipped with its reason — *changed, moved or replaced after the
operation*, *a file with this name is already there*, offline, read-only — and the file is left as it is. Newer data is never
overwritten or moved to reconstruct the past. The executor re-checks all of it again before each rename. Rows of the original that
changed the disk without a reversal path are listed as *cannot be undone*.

**Partial results.** An undo where 95 files were renamed back and 5 refused is *Finished with problems: 95 done, 5 skipped* — never
*Completed*. Redo is the undo of the undo (same rules). An operation can be undone once (a second live undo of it cannot be stored:
schema 13 unique index); an undo preview closed without an answer is discarded when a new one is made.

**Records and retention.** Undo uses the operation's own journal (old and new path, file id, size, write time); no copies or backup
material are kept, so nothing accumulates. Eligibility is computed from the journal and the disk each time, survives restarts and
does not expire; it ends when the file changes. The Operations page lists the last 200 operations.

**Recovery.** An undo interrupted by a crash or a kill is *Interrupted* and waits on the Operations page like any operation: Resume
completes it; Roll back renames back every rename of it that happened (identity-checked) — renames committed in one group (up to 64)
are rolled back together. Verified by in-process crashes (`UndoTests`) and real `Process.Kill` at *prepared* and *source-removed*
(`RenameProcessKillTests`), each with Resume and Roll back after a restart.

**Not the same as** Phase 14 automation undo, which reverts catalog metadata changes of a rule run and is unchanged.

## 18. Presets and their files (Phase 20, ADR-153)

A preset stores the values of one dialog: naming rules (rename) or a destination folder and conflict choice (copy/move). Applying one
only fills the dialog; the operation is planned, previewed and approved as usual. Three built-in rename templates are read-only and not
exported. User presets live in `workflows.json` next to `settings.json` (atomic replace, previous version kept as `.bak`; an invalid
file is moved aside as `.corrupt-…`, never overwritten, and no presets are offered). Export writes the user's presets; import reads a
file of at most 256 KB and validates **all** of it before anything is added: the format name (`archivex.workflows`), version 1 (any
other version is refused), only the properties of the format (anything else refuses the whole file), values from closed lists, numbers
in range, templates checked by the rename engine, folders checked by the path policy. Imported presets get new ids and never replace
existing ones. Nothing in a preset is executed.

*Phase 20 completion (2026-12-14).* With power tools on, Copy to… and Move to… first offer the copy or move presets that have a folder,
then the folder picker; a picked folder can be saved as a new preset (ADR-167). With power tools off they go straight to the picker as
before. **Multi-step workflows** (ADR-168): a preset of kind `workflow` holds two to four steps, each a rename, move or copy with its own
values; a copy may only be the last step (a copy adds a location, so later steps would act on one copy only). A file that contains a
workflow is written as version 2; a file without one is still written as version 1, so older builds keep reading it. Version 2 is read
only by this build; nested workflows, a workflow's own rename/destination/conflict values and steps in a version 1 file are refused.
A workflow runs step by step: each step is planned only after the previous one has finished, previewed and approved on its own (or
cancelled, which stops the workflow and keeps the earlier steps done); a step that does not finish completely stops the rest. Nothing
is approved for the user.

## 19. Power tools switch (Phase 20, ADR-154)

Settings → Power tools → *Show power tools* (off by default). Off: the interface offers exactly what Phase 19 offered (the Settings
section itself is the only addition). On: Rename files…, Undo/Redo, undo states, presets, and in every preview a sentence on whether the
operation can be undone; an operation (or part of one) without a reversal path then needs *I understand that this cannot be undone in
ArchiveX* ticked before its approve button is enabled.

## 20. Check #2 remediation (2026-11-28)
Changes made in answer to the independent audit ([CHECK_2_REMEDIATION.md](audits/CHECK_2_REMEDIATION.md)); the audit's conclusions are not changed by this section.
- **Roll-back of a copy (CHECK2-032):** a committed copy is deleted during roll-back only when the original is still in place and
  matches its recorded size, write time and file id. Otherwise (original gone, its drive not connected, or changed) the verified copy
  is kept and the row finishes as a completed copy with the reason. Invariant 11 ("never the only copy") now holds for this path too.
- **Scans during an interrupted operation (CHECK2-004):** a scan does not catalogue a new file at a source or destination path of a
  started, unfinished row of an approved operation; Resume or Roll back reconciles it into the original item.
- **Write time and Mark-of-the-Web (CHECK2-005, CHECK2-006):** the zone stream is written before the write time is set; a copy taken
  out of the vault carries the zone recorded at import.
- **Rename (CHECK2-023):** a rename that would give a file a program, script or shortcut type it did not have is skipped
  (`ExecutableExtension`).
- **Previews (CHECK2-017, CHECK2-037):** names and paths are neutralised for display and never shortened; a duplicate going to the
  Recycle Bin names the copy that stays (ADR-158).
- **Restore of a catalog backup (CHECK2-033):** approved file operations that had not run in the backup wait for the user after the
  restore (BACKUP_RECOVERY).

### 20.1 Round 2 (2026-11-28)
- **Interrupted approval (CHECK2-034):** an approved operation without a recorded job can be resumed (its job is queued then) or
  discarded while none of its rows has started and no job is waiting for it.
- **Recycle Bin settings (CHECK2-024):** before recycling, ArchiveX reads the Recycle Bin settings (policy `NoRecycleFiles`,
  `NukeOnDelete` and `MaxCapacity` of the drive); when Windows would delete instead of recycle, the row is skipped and the shell is not
  asked. Read-only; never changes the settings.
- **FAT/FAT32/exFAT (CHECK2-025):** no file ids are reported there; identity steps fall back to size and time and never delete on an id.
- **Planning (CHECK2-020):** the folders a plan touches are probed at once; a changed medium makes the plan skip their rows.
- Real removable media and real Recycle Bin settings remain unverified (CHECK_2_HANDOFF.md §10 B, C).
