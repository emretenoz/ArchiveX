# Automation engine (Phase 14)

Status: implemented on branch `phase-14-automation-engine` (2026-11-21), on top of `main` `f0b4b4b` (Phase 15 already merged —
Phase 14 was built **after** Phase 15 by the owner's decision; see `docs/PROGRESS.md`). Decisions: ADR-112 … ADR-118
(`docs/DECISIONS.md`). Measurements: `docs/PERFORMANCE.md` §20. Architecture: `docs/ARCHITECTURE.md` §15.

ArchiveX can tag and organize catalog items by rules, scan registered folders on a schedule, and scan a folder soon after its files
change. The rule of this phase: **automation changes catalog metadata only, every run can be previewed exactly and undone, and
nothing runs while ArchiveX is closed.**

## 1. Rules

| Part | What it is |
|---|---|
| Name, description | Up to 100 / 1,000 characters |
| Condition | A Phase 12 search expression (`docs/SEARCH_DISCOVERY.md`): the same language as the advanced search box, in English or Turkish (`ext:pdf AND NOT tag:Fatura`, `uzantı:pdf ve değil etiket:Fatura`). Names of tags, collections and folders are resolved to ids when the rule is saved. Every Phase 12 field works: name, extension, type, size, dates, tags, collections (incl. smart collections and subcollections), favorite, folder, storage kind, availability, media facts, description and extracted text. |
| Actions | 1–8, in order, from this list only: **add tag**, **remove tag**, **add to collection**, **remove from collection** (manual collections only), **mark as favorite**, **remove from favorites** |
| Triggers | Always runnable by hand. Optional: *after each import* (on the items that import added) and *after each folder scan* (on that folder's items) |
| State | **Disabled when created** (unless "Enabled" is ticked on purpose). Enabling asks for confirmation and records the time |
| Order | Rules higher in the list win conflicts (move up / down) |

A rule's condition and actions are stored as a versioned document (`AutomationRules.definition_json`, v1). A stored rule that cannot be
read — written by a newer ArchiveX, damaged, or naming an unknown action — is listed as **invalid** with its reason and never runs.
Actions name their tag or collection by id; a rule cannot refer to a missing tag, a missing collection or a smart collection (a smart
collection's contents come from its own filter). Conditions are never executed as code: they are compiled to one parameterized SQL
predicate by the Phase 12 compiler.

What a rule can **never** do: move, rename, delete, copy or modify a file; edit embedded media metadata; change names or descriptions;
change a folder registration, the vault, backups or settings; run a program, a script or a command; open a URL. Physical file operations
belong to Phase 19 and its operation planner.

## 2. How a run works

```
AutomationService (start)  →  AutomationRun job (lock "automation")
   loop:  ReadBatch  (one read transaction: up to 500 matching items after the cursor, their current values, which targets exist)
          AutomationPlanner.Plan  (pure: precedence, conflicts, duplicates, already satisfied, invalid targets)
          CommitBatch  (one write transaction: dry run → planned rows | real run → each change applied only if still as planned,
                        journal rows, conflict rows, counts, cursor)
   done:  run Completed; a real run started from a dry run is compared with it
```

- **Evaluation order (ADR-113).** Items in ascending id order; rules by list order, ties by id; actions in their order. Every condition
  sees the item as it was before the run changed it, so a rule never sees another rule's effects in the same run (it does on the next
  run). One "now" per run (for "added within N days").
- **Conflicts.** For each item and each slot (one tag, one collection, the favorite flag) the first rule that sets it wins. A later rule
  that wants the same value is a *duplicate*; one that wants the opposite is a *conflict*, recorded with both rules and actions and
  shown in the preview ("“Add” (add tag “X”) won over “Remove” (remove tag “X”) because it is higher in the list").
- **Already satisfied.** A winning value that the item already has is counted, not changed, and has nothing to undo; running a rule
  twice changes nothing the second time.
- **Scope.** Manual runs look at the whole catalog (items in Trash are never evaluated); triggered runs at the folder or import that
  triggered them.

## 3. Dry run (preview)

A dry run is the same job and the same planner as a real run; it writes *planned* journal rows instead of changing anything (ADR-114).
The preview shows: changes by action kind, matching items, already satisfied, conflicts (with winner and reason), skipped invalid targets,
and the planned changes page by page (100 at a time; the journal is never loaded whole). The page says plainly "nothing has been changed".

**Apply these changes** starts a real run of exactly the dry run's rules. It is refused if a rule was edited, added or deleted since (the
dry run must be repeated). If the catalog changed in between, the real run applies the current plan — values changed meanwhile are
*stale* and skipped, never overwritten — and the history shows "differs from the dry run". On an unchanged catalog the real run makes
exactly the planned changes (tested on random catalogs: same items, actions, targets, values, rules, conflicts and counts).

## 4. History and undo

Every run has a durable record (`AutomationRuns`): mode, trigger, the rules as they ran (frozen names, versions and definitions), start
and end, state, counts of matched items, changes, stale, satisfied, duplicates, invalid targets and conflicts, error text, undo state.
No file names, paths or contents are stored there. The journal (`AutomationChanges`) holds item id, rule, action, target, previous and
new value (and the original membership time of a removed collection membership); it is written in the same transaction as the change.
Runs also appear in the Activity page ("Rules ran …", "Automation run undone …").

**Undo** (ADR-115) restores the previous value of every change of a run, newest first, in batches. A value that was changed again after
the run — by you or by another run — is **kept** and reported ("kept because they changed since"); a change whose item, tag or collection
no longer exists is reported as kept too. The run then shows "undone" or "partly undone" with the counts; ArchiveX never claims a full
undo it did not do. Undo is idempotent (a second undo finds nothing to do), works after a restart, after the rule was edited or deleted,
and after a cancelled or interrupted run (for the batches it committed). Files are never touched.

Known limit: if you removed and re-added the same tag by hand after the run, the tag has the value the run set and undo removes it.

Retention: run records and journals are kept; nothing prunes them automatically (that would remove undo data).

## 5. Triggers

| Trigger | When | Items |
|---|---|---|
| By hand | "Run now", "Run all enabled", "Dry run" | whole catalog |
| After import | a managed import job completed | the items that import added |
| After folder scan | a referenced folder scan completed | the items of that folder |

Each completed scan or import starts at most **one** run, ever: the run is keyed by the job's id (`scan:<job>`, `import:<job>`, unique).
Repeated notifications, job retries and the start-up catch-up (completed scans/imports of the last 24 hours without a run, e.g. after a
crash right after a scan) all find the same run. Only rules enabled *before* the scan or import finished take part — enabling a rule
never processes old events. A run's own completion never triggers anything, and rules cannot start scans: there is no feedback loop.

## 6. Scheduled scans

Schedules start ordinary folder scans while ArchiveX is open: **every N minutes/hours** (15 min – 7 days), **daily** or **weekly** at a
local time, or **when ArchiveX starts**; for one folder or for all. They are disabled when created. Behaviour (ADR-116):

- The next time is always computed from the stored last run and the current clock and time zone — never from an in-memory timer — so a
  restart, a time-zone change or a clock change gives the right answer.
- Daily/weekly times are local wall-clock times: a time skipped by the spring daylight-saving jump runs right after the jump; a time that
  occurs twice in autumn runs once. Intervals count elapsed time (daylight saving does not shift them).
- Missed while closed: runs **once** at the next start (about 20 s after start-up), never once per missed occurrence. A clock set
  backwards does not postpone a schedule; a clock set forwards makes at most one occurrence due.
- Offline, unreachable, access-denied, missing or mismatched folders are skipped (their reconnection already queues a scan). A scan you
  paused is never resumed by a schedule; two schedules for the same folder give one scan.
- The last result is shown: scans queued, offline skipped, paused left alone.

## 7. Folder watching

Off by default (Automation page, "Watch registered folders for changes"). When on (ADR-118):

- Only folders that are enabled, Available with a verified identity, not being relocated after a drive-letter change, and on a fixed (or
  `subst`) drive are watched — at most 64. Removable drives are not watched (an open directory handle would block "safely remove"),
  network shares are left to scheduled scans (change notifications over SMB are unreliable).
- A change notification is only a **hint**. Notifications are counted per folder (no event list: memory stays constant); after the
  folder has been quiet for 5 s — or at the latest 60 s after the first change — one scan is requested, at most once per 30 s per folder.
- **Buffer overflow, watcher errors, and every (re)start of a watcher** (at start-up, after reconnection, after an error) mean changes may
  have been missed: a scan is requested. A watcher that fails to start is retried after 1, 2, 4 … up to 10 minutes.
- The scan decides everything, with the Phase 15 identity checks. A notification never marks a file missing, deleted or renamed. When a
  folder goes offline or changes identity it stops being watched under its old path; when it is verified again it is watched again.

## 8. Recovery

Runs and undos are durable jobs that resume automatically after ArchiveX stops (ADR-117). The run's cursor moves in the same transaction
as each batch, so a resumed run continues after the last committed batch and never applies a change twice; a duplicated or retried job
never runs a finished run again. At start-up, runs whose job was cancelled or failed are closed with that result, triggered runs that never
got a job are queued, manual runs that never started are closed as cancelled. A failure inside a batch (disk full, database error) rolls
back that batch's changes together with their journal rows. Tested by in-process termination and by real process kills at every commit
point (`AutomationRecoveryTests`).

## 9. Limits

| Resource | Limit |
|---|---|
| Rules / actions per rule / schedules | 200 / 8 / 32 |
| Batch | 500 items per read and per write transaction (undo: 500 changes) |
| Preview page | 100 changes (journal pages capped at 500) |
| Conflict rows | 10,000 per run (the count is always exact) |
| Watched folders | 64; 64 KiB kernel buffer each |
| Watcher timing | quiet 5 s, max delay 60 s, ≥ 30 s between watcher scans of a folder, retry 1 → 10 min |
| Trigger catch-up | completed scans/imports of the last 24 h, 50 per start |
| Concurrency | one automation job at a time (lock `automation`), Normal priority for triggered runs and scheduled scans |

## 10. Known limitations

- Nothing runs while ArchiveX is closed (by design: no Windows service, no scheduled task).
- Rules cannot be chained within one run (a rule sees another rule's tag on the next run).
- Undo cannot tell a value the user re-set to the same value from the value the run set (§4).
- Watching covers fixed drives only; removable drives and network shares rely on scheduled or manual scans.
- A watcher-requested scan is a full scan of that folder (the scanner is incremental, but it walks the whole folder).
- Rule templates (optional deliverable) are not included.

## 11. Phase 20 boundary

Phase 20 adds no rule action: rules still change metadata only and cannot rename, move or delete files (six actions, test
`Automation_rules_still_have_only_metadata_actions`). Rule undo (§4) reverts catalog changes of a run and is unrelated to the
file-operation undo of Phase 20 (FILE_OPERATIONS §17). Renames done by the user re-index search in the same transaction; a rule whose
condition matches the new name sees it at its next run like any other change (no feedback loop: renames are never started by rules).
