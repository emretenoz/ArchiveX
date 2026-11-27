# Multi-storage support (Phase 15)

Status: implemented on branch `phase-15-multi-storage-support` (2026-11-21). Decisions: ADR-107 … ADR-111 (`docs/DECISIONS.md`).
Measurements: `docs/PERFORMANCE.md` §19. Architecture: `docs/ARCHITECTURE.md` §5.5.

ArchiveX keeps one catalog for files spread over several places: internal disks, external SSD/HDD, USB sticks and memory cards,
network shares (UNC paths and mapped drive letters). The rule of this phase: **a file that cannot be reached right now is
unavailable, never deleted.**

## 1. What is supported

| Storage | How it is reached | Notes |
|---|---|---|
| Internal SSD/HDD | drive letter or folder mount point | storage type "Local disk" |
| External SSD/HDD | drive letter | Windows reports most USB enclosures as fixed disks, so they show as "Local disk" too |
| USB flash drives, memory cards | drive letter | "Removable drive" |
| Network shares (SMB) | `\\server\share\…` or a mapped drive letter | through the Windows redirector only; Windows handles sign-in |
| Optical media, RAM disks | drive letter | read-only media are reported as read-only |
| Several referenced folders on several drives | — | each folder has its own state, identity and checks |

Not supported (milestone non-goals): cloud provider APIs, FTP/WebDAV, storing or asking for share credentials, mounting or mapping
anything, several managed vaults, and copying or moving files between storage locations. The managed vault stays one folder
(`storage.vault_root`, Phase 2); it may be on any local drive and is still changed only while empty. Device sync and portability are
Phase 16; nothing here synchronises anything.

## 2. Storage identity

A drive letter is not an identity. When a folder is added — and at every later check — ArchiveX opens the folder itself for
attributes only and records:

- the **volume serial** (64-bit where the file system reports it),
- the folder's own **file ID** on that volume,
- the **volume GUID path** (local volumes on this PC only: it tells where a volume is mounted now),
- the file-system name, storage type, capacity, read-only flag and the **path Windows resolves the folder to** (subst drives,
  mapped drives and links resolved).

Nothing is written to the drive (no marker files). Comparing what is recorded with what answers now:

| Found now | Result | What ArchiveX does |
|---|---|---|
| same serial, same folder ID | verified | scans, re-associates, lifts files back to available |
| nothing recorded (folder added before Phase 15) | adopted | records the identity once; same trust as before the upgrade |
| different serial | different drive | **Identity mismatch**: nothing is scanned, files are shown offline |
| same serial, different folder ID | different folder (recreated, restored copy) | **Identity mismatch** |
| identity cannot be read | unknown | **Identity mismatch** |

"Use this storage" on the Referenced Folders page adopts what answers at the registered path after a confirmation; the following scan
matches files by path and marks the rest missing (never deleted).

Limits: a server that reports no serial gives no identity (its path is trusted, as before Phase 15). Two FAT volumes with the same
serial and the same folder at the same directory position would look identical. Volume GUIDs are specific to one PC.

## 3. States and what they mean for files

| Folder state | Shown as | Files become |
|---|---|---|
| Available | "Available" | as the last scan found them |
| Offline | "Drive not connected" | Offline (kept, searchable, with tags and collections) |
| Unreachable | "Network share not reachable" | Offline |
| Access denied | "Access denied" | Inaccessible |
| Folder missing | "Folder not found on its drive" (the registered drive answers, the folder is not on it) | Missing (kept; never deleted) |
| Identity mismatch | "Different drive or folder at this path" | Offline |
| Removed | hidden (the user removed the folder with its items) | items without other copies are in Trash |

Every state has a text and a glyph; colour is never the only signal. The details pane says why a copy cannot be reached
("Offline — drive not connected", "Offline — network share not reachable", "Offline — a different drive is at this path",
"Inaccessible — access denied", "Missing — folder not found on its drive").

## 4. Checks, monitoring and reconnection

- **When:** at start-up (every folder), within 5 s of a drive being connected, removed or re-lettered (the drive-letter mask changes),
  every 5 minutes for available local folders and every 2 minutes for available network folders, and on "Check now".
- **Unavailable network shares** are re-checked after 30 s, 60 s, 2 min … at most every 10 minutes. Unavailable local drives wait for
  a drive change (or 10 minutes). Nothing retries in a loop.
- **Bounded waiting:** a check waits at most 5 s (local), 10 s (removable, optical) or 15 s (network, unknown). A device that does not
  answer is reported as unreachable; a second check of the same folder joins the first instead of starting another one. No storage
  call ever runs on the UI thread.
- **Reconnection:** when the registered storage answers again and is verified, its offline files become available at once and a scan
  is queued; the scan updates only what changed (new, changed, moved, missing files). It is the same incremental scan as always: every
  folder is listed, only differences are written.
- **Another drive letter:** if the drive is not where it was, ArchiveX looks at the volumes mounted now; the same volume at the same
  path below its root, verified, is re-associated automatically (`source.relocated` in Activity). An unverified look-alike is offered
  ("Use the found location") and needs a confirmation. "Locate folder…" lets the user point a folder at its new place at any time.
  Re-association rewrites catalogued paths in short batches before the next scan walks the folder; items, tags, collections and
  descriptions are kept and no item is duplicated. The rewrite is resumable after a crash.
- **Activity and notifications:** a state change is recorded once (offline, reconnected, unreachable, access denied, folder missing,
  identity mismatch, relocated) — not on every check.

## 5. Scans on removable and network storage

- Before a scan changes anything the folder is checked: unavailable or unverified storage is not scanned (files become offline or
  inaccessible as above).
- **Disconnect during a scan:** an error that may mean the storage went away (device not ready, device removed, network name deleted,
  path not found …) is confirmed with a bounded check of the root. If the storage is gone the walk stops, the batches already written
  are kept, nothing is marked missing and the files become offline. Before deciding what is missing the root is checked once more.
- **Pause and resume:** scans can be paused (Background Tasks or the Referenced Folders page). A paused, interrupted or crashed scan
  continues from its last checkpoint (at most 2 s old) with the same scan number, so nothing already recorded is redone or lost.
- **Renames and moves:** on local NTFS volumes a file keeps its item when it is renamed *and* moved to another folder (same file ID,
  size and modification time). Elsewhere (FAT/exFAT, ReFS, network shares) the Phase 3 rule applies: same size and time and the same
  name or the same folder, unambiguous.
- Files are never opened by a scan; network files are read the same way as local ones (directory metadata only). Previews and media
  analysis of files on a share still run in the decoder worker (Phase 13.1); network location does not bypass it.

## 6. Overlap and duplicate registrations

The same place can be spelled many ways: `E:\Photos`, `\\pc\E$\Photos`, a `subst` letter, a mapped drive, a mount folder, a junction.
A folder is refused when it is the same as, inside or around a registered folder under any spelling — compared as written, as Windows
resolves both now, against the resolved path recorded for a folder whose drive is not connected, and by volume serial and folder file
IDs along the path to the volume root. Folders removed with their items keep their paths reserved; adding the same folder again
brings it back.

## 7. Removing a folder that still has files

"Remove from library" on a folder with catalogued files shows how many items move to ArchiveX Trash and how many keep another copy,
and asks for confirmation (default: Cancel). The folder is hidden at once; a background task moves its single-copy items to Trash in
batches. Tags, collections and descriptions stay with the items and they can be restored. **Files on disk are never touched.**

## 8. Consistency model and recovery

SQLite and the file system cannot share a transaction. Every step here is either read-only on the file system (checks, scans) or a
short database transaction that can be repeated:

| Operation | Durable steps | After a crash |
|---|---|---|
| Check | one transaction: state + facts (+ activity); file availability in batches of 5,000 | next check repeats it |
| Reconnection | lift Offline → Available in batches; queue scan | the scan job resumes (automatic) |
| Re-association | one transaction: new root, old root recorded; then path rewrite in batches of 2,000 | the next scan finishes the rewrite |
| Scan | batches of ≤ 500 changes; checkpoint after committed batches | resumes from the checkpoint (same scan number) |
| Removal with items | Removed state; Trash in batches of 1,000 | the job resumes (automatic) |

Backups remain catalog-only (Phase 10): they never contain files from any drive, share or the vault. Restoring a catalog keeps every
folder's recorded identity; folders whose storage is not connected simply show as offline, and nothing is written to a drive by a
restore. A drive that got another letter since the backup is found and re-associated like any other reconnection (verified only).

## 9. Privacy and security

- Share credentials are never asked for, stored, logged or exported; Windows authenticates. ArchiveX never maps, mounts or connects
  a share and never probes shares that are not registered.
- Activity and logs name folders as the user registered them (local operational data, as before). Diagnostic exports redact source
  roots to `<source-N>` and any other path or UNC name to `<path>` (ADR-068); volume serials and folder IDs are not exported.
- Network shares are treated as untrusted file systems: everything a scan reads is metadata; changes between checks are expected
  (files are re-checked when opened, as since Phase 5); decoders run in the restricted worker.
- Path rules of Phase 9 apply to every registered and relocated folder (`PathPolicy`: no device paths, alternate data streams or
  reserved names); scans never follow links or junctions.

## 10. Known limitations

- No HDD in the test machine: HDD numbers are not measured (PERFORMANCE §19). Cold-cache directory listing cannot be produced without
  administrator rights (no cache purge); the numbers are warm-cache. The network numbers use the loopback administrative share on the
  same PC (SMB stack, no real network latency).
- Removing and inserting a real USB device was not done in automated tests: unplugging is simulated by removing a session-local
  `subst` mapping (a real disappearance of the drive letter) or by scripted probe answers. A manual check with a real removable drive
  is still open.
- Automatic re-association needs a real volume (USB drives are); `subst` letters and mapped network drives are re-associated by hand
  ("Locate folder…").
- A drive that returns under the same letter without any change of the drive-letter set is noticed by the 5-minute check or "Check now".
- Phase 14 (automation engine) was not built before this phase (owner's decision, 2026-11-21); there are no storage-event automations.

## 11. Automation on multi-storage (Phase 14, added 2026-11-21)

Phase 14 was built after this phase (the note above describes the state when Phase 15 was finished). What automation does with
storage (`docs/AUTOMATION_ENGINE.md`, ADR-116, ADR-118):

- Scheduled scans and folder watching only **request** ordinary `FolderScan` jobs. The scanner's identity check, offline handling, root
  re-check and "never deleted" rules apply unchanged; automation has no other access to storage.
- Schedules skip folders that are Offline, Unreachable, AccessDenied, FolderMissing or IdentityMismatch (counted as "offline skipped");
  their reconnection already queues a scan. A scan the user paused is never resumed by a schedule or a watcher.
- Watchers are created only for folders that are Available **with a recorded identity**, not being relocated, on fixed (or `subst`)
  storage. A folder that goes offline, changes identity or is re-lettered stops being watched under its old path; when it is verified
  again it is watched again and scanned once (events may have been missed). Removable drives are not watched (an open directory
  handle blocks safe removal); network shares rely on schedules.
- A watcher event never marks a file missing, deleted or renamed.

Fixed in Phase 14 (found by the Phase 14 full-suite runs under load): `WindowsStorageInspector` could hand a **finished** probe of a
folder to a later check of the same folder, because the in-flight entry is removed by a thread-pool continuation that can lag; a
folder deleted and recreated then reported its old identity as Verified, and a scan right after its root was renamed still saw it as
available (it then completed with errors instead of reporting the folder missing). A finished probe is now never reused
(`A_finished_probe_is_never_handed_to_a_later_check`).

## 12. Device sync and storage identity (Phase 16, added 2026-11-21)

* Packages carry **folder-relative** locations (`folder id + relative path`); the other device's folder ids and (optional) root paths
  are information only. Paths from another PC are never scanned, opened, registered or trusted.
* **Cross-device mapping**: in the import review the user may map a folder of the other device to a folder registered here (for example
  `D:\Media` there to `E:\Archive` here). The mapping is only used to look up paths **already catalogued** under the local folder
  (`root + relative path`, same size); nothing is scanned or registered, and an unmapped folder matches nothing. Mappings are remembered
  per device (`SyncSourceMap`) and removed with the local folder.
* Phase 15 states are respected: an offline, unreachable or mismatched local folder is never interpreted as deleted by an import; item
  tombstones only offer a move to the Trash; transfer planning excludes offline, missing, link and cloud-placeholder copies with the
  reason. A received file inside a registered folder is recorded as a copy in that folder (the next scan sees it as known).
* Volume and folder identities (Phase 15), device identity (ADR-119), LAN key pins (ADR-125) and catalog record ids are different
  identities and are never mixed.

## 13. File operations across storage (Phase 19, added 2026-11-28)

Copy and move read and write only sources whose state is Available (identity verified by Phase 15). A source that is Offline,
Unreachable or IdentityMismatch makes its rows fail as "drive not connected (offline, not deleted)"; a drive that disappears during
execution is detected by its unreachable root (tested with a real `subst` letter removed mid-plan). A drive letter later reused by
another device cannot be used: the identity check marks it IdentityMismatch first. Same-volume detection uses the volume serial and the
volume path, so a `subst` drive, a mapped drive or the loopback share of the same disk is treated as another volume (copy and verify, the
safe direction). The Recycle Bin is used only on local fixed drives; on removable and network drives a moved file's original is kept.
Read-only volumes are refused as destinations. Not verified with real hardware in Phase 19: a real USB disk or a second physical volume
(the open items of §10 stay open).
