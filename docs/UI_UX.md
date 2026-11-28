# UI and interaction design (Phase 11)

This document describes how the ArchiveX interface is built and how it behaves. Architecture: `docs/ARCHITECTURE.md` §7;
decisions: ADR-081…085 in `docs/DECISIONS.md`. User-visible text is in `src/ArchiveX.App/Strings/{en-US,tr-TR}/Resources.resw`.

## 1. Principles

1. **Data safety before convenience.** Nothing that was confirmable became silent. Every change that affects more than one
   item shows the item count first; nothing in the UI modifies, moves or deletes referenced files.
2. **Native Windows 11, quiet premium.** WinUI 3 controls with their default templates, Mica behind the shell, opaque working
   surfaces, theme brushes (`{ThemeResource …}`) and Segoe Fluent Icons. No custom theming engine; light, dark and high contrast
   come from the system resources. The only colors defined by ArchiveX are the teal accent ramp and the syntax-coloring brushes
   (with a high-contrast dictionary). Every visual element must serve clarity, usability, hierarchy or feedback (V1 UI Redesign).
3. **Honest information.** Numbers come from the catalog or recorded checks. When something is unknown the page says so
   ("not checked yet", "no verified backup yet") instead of showing an estimate.
4. **Responsiveness at a million records.** Lists are virtualized and page through the catalog with keyset paging; no page
   materializes the catalog; no database call runs on the UI thread (enforced, §6).
5. **Restrained motion.** Only the filter panel animates (167 ms fade/slide), and not at all when Windows animations are off.

## 2. Visual language (design system, V1 UI Redesign — ADR-155)

All styling comes from three dictionaries merged in `App.xaml`: `Styles/Tokens.xaml` (values), `Styles/Components.xaml`
(shared styles) and `Styles/Theme.xaml` (converters, syntax brushes). Pages use these keys; they do not define their own
radii, title sizes or icon colours. Design record: `docs/superpowers/specs/2026-11-28-v1-ui-redesign-design.md`.

**Tokens.** Spacing on a 4 px grid (`SpaceXS` 4 … `SpaceXXL` 32). Page padding 32,20,32,32 (`PagePadding`; 16,12,16,16 in narrow
windows on the library page). Radii: controls 4 (WinUI), surfaces 8 (`SurfaceCornerRadius`), small marks 4 (`SmallCornerRadius`).
Motion 83 ms (`MotionFast`) and 167 ms (`MotionNormal`). One accent (teal ramp); semantic colours are the WinUI success / caution /
critical brushes and are always paired with an icon or text. Shell: Mica behind title bar and sidebar only, the content area is
an opaque layer with a hairline edge.

| Element | Convention |
|---|---|
| Page header | `PageTitleStyle` (24 px SemiBold, Narrator heading level 1), `MutedBodyStyle` subtitle (count or description), 16 px below the header |
| Section header | `SectionHeaderStyle` (BodyStrong, 24 px above, 8 below, heading level 2) |
| Panel title | `PanelTitleStyle` (16 px SemiBold): Library details name, bulk selection count, dialog-like panels |
| Surfaces | `CardStyle`: card background and stroke brushes, 8 px corners, 16 px padding. `SidePanelStyle`: a panel beside a list, separated by a 1 px divider instead of a box |
| Statistics | `StatValueStyle` (20 px SemiBold) inside one overview surface with `VerticalDividerStyle` dividers |
| Lists | Column header row in `ColumnHeaderStyle` (12 px SemiBold, secondary) over a hairline divider; informative glyphs (kind, storage, collection) in `MetaGlyphStyle` / secondary text colour |
| Labels / secondary text | `CardLabelStyle` (caption, secondary text brush, wraps) |
| Toolbars | Icon-only buttons and toggles use `ToolbarIconButtonStyle` / `ToolbarIconToggleStyle` (36 × 32, the height of the search box); one accent button per toolbar |
| Accent | Primary action, selection, focus, links and progress only. Decorative or informative icons are never accent |
| Messages | One `InfoBar` per page bound to the view model's message (`NoticeSeverity` → `InfoBarSeverity`) |
| Progress | Determinate `ProgressBar` only where real progress exists (import bytes, backup pages); otherwise indeterminate |
| Empty states | `EmptyStateGlyphStyle` (32 px, tertiary), `EmptyStateTitleStyle`, one sentence (`MutedBodyStyle`), and the next action (clear search and filters, or import) |
| Icon-only buttons | Always `AutomationProperties.Name` and a tooltip; the tooltip names the shortcut when there is one |
| Long names | `CharacterEllipsis` trimming in lists with the full name as tooltip; full text (selectable) in the details pane |

## 2a. V1 UI Redesign: what changed and why

The Phase 11/18 interface is the baseline; only changes with a usability reason were made. Before/after:
`docs/images/v1-ui-redesign-before-after.png`.

| Change | Why it is better |
|---|---|
| Page titles 28 → 24 px, page padding 36,24 → 32,20 | Titles still lead, but the first screen holds more content; matches the scale of Windows 11 productivity apps |
| Library: removed the 36 px of blank space between toolbar and list (grid `RowSpacing` across empty rows); rows 56 → 44 px (36 px thumbnail, 4 px padding) | 14 instead of 10 rows at 1440 × 900 with the same information per row: more of a large library is visible without scrolling |
| Library: column header in semibold caption over a hairline divider, aligned with the file name | Columns read as a table; the header no longer looks like row metadata |
| Kind, storage and collection icons from accent to secondary text colour (Library rows and tiles, Collections, Duplicates, Sources, Background Tasks, preview placeholder) | Every row competed with the selection for the accent; now the accent marks only what is actionable or selected, and names stay the strongest element |
| Library details: a side panel with a hairline divider instead of a boxed card; name 20 → 16 px; preview frame 220 → 200 px | The details read as part of the workspace instead of a floating card; long names wrap less, more metadata fits above the fold |
| Toolbar icon buttons and toggles 36 × 32 | One baseline with the search box and the sort box |
| Dashboard: four statistic cards → one overview strip with dividers | One summary instead of four competing boxes; the same numbers and hints |
| Dashboard: "Application data" in a collapsed Expander | Folder paths and versions are support information; they stay one click away instead of taking a fifth of the first screen |
| Empty states: one glyph style (32 px, tertiary) and one title style on all pages | Same convention everywhere; an empty page is calm instead of drawing an accent icon |
| Page titles and section headers are Narrator headings (level 1 / 2) on every page | Heading navigation (H / 1 / 2 in Narrator scan mode) works the same on all pages; before, only Operations had it |

Kept deliberately: navigation structure and order, sidebar width, separators (section headers were tried and rejected: fixed
40 px height in WinUI and invisible to UI Automation), WinUI control templates and states, the teal accent, the dark theme, all
texts, shortcuts, confirmations and data-safety wording.

## 3. Navigation

- `NavigationView` with `PaneDisplayMode="Auto"`: expanded above 1100 px, compact from 640 px, minimal below.
- The navigation parameter is the destination key (`NavigationKeys`); one `LibraryPage` serves All Files, Managed Archive,
  Favorites, Recent and the views of one collection or tag (`Collection:{id}`, `Tag:{id}`), which highlight their section.
- The sidebar selection and the window title follow the page shown, including after back navigation or a declined one.
- Back: the back button, **Alt+Left** and the mouse back button. Settings: **Ctrl+,**.
- **Leaving work in progress**: a page that would cancel work by being left (Recovery while a backup is being written)
  implements `ILeaveGuard`; the window asks first and repeats the navigation only after the user agrees.
- **State across navigation** (`NavigationStateStore`, in memory): per destination, the search text, filters, sort,
  filter-panel state, selected item ids and the first visible item. Coming back re-runs the query (the rows are never
  kept, so they are never stale), re-selects the remembered items as their pages arrive, and scrolls back to the first
  visible item if it is within the first five pages. Entries expire after 30 minutes; at most 32 destinations are kept.

## 4. Library

- **List or grid** (toggle in the toolbar, remembered in `settings.json` as `LibraryLayout`). Both share one incremental
  collection and one selection; switching keeps the selection and the position. Grid tiles show a 140 px thumbnail.
- **Selection**: click, Ctrl+click, Shift+click, Shift+arrows, Ctrl+A (all loaded rows). A selection bar shows the count with
  "Select all loaded" and "Clear selection" (Esc). After a refresh, a search change or back navigation, the rows that are
  still listed are selected again — never rows that are no longer listed, so an action cannot target an item the user
  cannot see.
- **Batch actions** (favorite, unfavorite, add tag, add to collection, remove from this collection) confirm with the item
  count when more than one item is selected, and say whether the change can be undone. Partial results are reported as such
  (for example "added 18, 2 were already in the collection").
- **Context menu** (right click, Shift+F10, menu key) built from what the selection allows: Preview, Open with the default
  app, Show in File Explorer, Copy path, Edit details, favorite, Add tag ▸, Add to collection ▸, Remove from this
  collection, Copy into the managed archive. Unavailable actions are disabled; each action re-checks when it runs (launch
  policy, path checks).
- **Edit details** (F2): name and description in the catalog. The file on disk keeps its name.
- **Drag and drop from File Explorer** onto the library page: the drop target shows what will happen; dropped files become a
  managed import (copies, verified; originals untouched) and dropped folders can be registered as referenced folders —
  each after a confirmation. Links (junctions, symbolic links), device paths, alternate data streams, duplicates, missing
  entries and more than 5,000 entries are refused with a reason. The import and registration services validate again.
- **Drag onto a collection**: dragging selected rows (list or grid) shows the manual collections as drop targets over the right
  edge of the page (also in narrow windows). The drag carries only this session's token and item ids, never paths, so File
  Explorer cannot receive it and other programs cannot forge it. Every drop is checked again: the target must still exist and be
  a manual collection (smart collections are refused with an explanation), only items still in the library are added, several
  items are confirmed with the count, and "already there" / "left out" counts are reported. Only catalog data changes.
- **Narrow windows** (< 1100 px) hide the details pane; the preview and the context menu still reach every action.
- **Empty state**: "No matches" offers to clear search and filters; an empty library offers to import.

## 5. Keyboard shortcuts

Shortcuts are listed only where they work. Shortcuts that act on the list do nothing while a text box has focus (the
standard text editing keys keep working there) and while a dialog is open.

| Keys | Where | Action |
|---|---|---|
| Ctrl+F | Library | Focus the search box (in the preview: find in text) |
| Esc | Search box / list / preview | Clear the search text / clear the selection / close the preview |
| Enter | List or grid | Open the preview of the selected item |
| Ctrl+A | List or grid | Select all loaded rows |
| Ctrl+C | List or grid | Copy the path of each selected item (referenced path; the name for managed-only items) |
| F2 | List or grid | Edit name and description (one item) |
| Delete | List or grid in a manual collection | Remove the selection from this collection (confirmed; files untouched). Elsewhere Delete does nothing |
| F5 | Library | Refresh |
| Ctrl+I | Library | Import files into the managed archive |
| Shift+F10, menu key | List or grid | Context menu |
| ←/→, Ctrl +/−/0, Page Up/Down | Preview | Previous/next item, zoom, PDF pages |
| Ctrl+N | Collections, Tags | New collection / new tag |
| Alt+Left, mouse back button | Anywhere | Back (Phase 18: also while a radio button group has focus) |
| Ctrl+, | Anywhere | Settings |

## 6. Feedback, errors and dialogs

- **Messages** use `ErrorText` (ADR-082): access denied, missing file, disconnected drive, file in use, drive full, database
  busy/damaged/unavailable, unsafe location, cancelled. Raw OS or SQLite texts ("SQLite Error 13 …") are not shown; the
  exception with its details is in the local log. Domain messages written for users (catalog rules) are kept.
- **Severity**: success, informational, warning (partial results), error. A partial success is never shown as success.
- **One dialog at a time** (`DialogGate`, audit AUD-008): a second request while a dialog is open is answered like Cancel.
  Consequential confirmations (restore, cancel, clear, leave during a backup) default to Cancel.
- **Duplicate submissions**: long actions disable their button while running (import, backup) and ignore a second call.
- **UI thread**: every catalog and file-system call of a view model runs off the UI thread; overlapping loads apply only the
  newest result (library refresh generations, preview request numbers, Recovery load versions).

## 7. Recovery and safety wording

- Database backups contain the catalog only, never managed file content; the Dashboard, the Recovery page and the restore
  confirmation say so.
- Restore: validation, a comparison with the current catalog and the consequences are shown before the restore is scheduled;
  cancelling a scheduled restore is reported as cancelled only when its marker is really gone (AUD-012).

## 8. Accessibility (Phase 18; checklist and results: `docs/ACCESSIBILITY.md`)

- Every interactive control has a localized accessible name (static tests); list rows say what icons and colour show (storage,
  availability, favourite, badge); remove buttons say what they remove; tag colours have spoken names.
- Search results and InfoBar messages that change while open are announced (UI Automation notifications, rate-limited; ADR-138).
- Focus (ADR-136): dialogs focus their first field (Cancel for consequential ones) and give focus back; after a file or folder picker
  focus returns to the control that opened it; after Ctrl+, / Alt+Left / an in-page link it moves to the first control of the new page;
  background refreshes never move it. No invisible tab stops (plain ItemsControls are not tab stops).
- The sidebar grows with the Windows text size; the library shows its details pane and a full toolbar according to the page width and
  the text size (at 100 % text the Phase 11 thresholds are unchanged); in compact mode Import is an icon button with name and tooltip.
- With Windows animation effects off, page and drill-in transitions and list motion are not used.
- Verified: keyboard-only workflow (20 steps), Axe.Windows 0 errors on 18 pages (en, tr, high contrast, 200 % text, 175 % display),
  owner-heard Narrator pass of the five core flows. Not verified: 200 % display scaling (not offered by the test display).

## 9. Test architecture

| Layer | What runs | Where |
|---|---|---|
| View models and interaction logic | Real SQLite library, real storage/indexing/preview/job services, real `.resw` strings; plain .NET fakes only for the WinUI seams (`IUiDispatcher`, `IImageFactory`, `IIncrementalCollectionFactory`) | `tests/ArchiveX.Presentation.Tests` (every build, CI) |
| UI-thread rule | View models on a single-threaded test "UI thread"; `UiThreadGuard` reports any SQLite connection opened on it | `UiThreadDisciplineTests` |
| Timings through the view models | Phase 8 synthetic catalogs (opt-in `ARCHIVEX_BENCH=1`) | `ViewModelBenchmarks`, `docs/PERFORMANCE.md` |
| XAML, input routing, rendering, drag and drop | Real app with an isolated `ARCHIVEX_DATA_DIR`, driven by UI Automation and injected mouse input (`mouse_event`); frame-time and search probe (`ARCHIVEX_FRAME_PROBE`) | scripted, recorded in `docs/PROGRESS.md` |

What the automated tests do **not** cover: XAML bindings, keyboard accelerator routing, drag data from File Explorer,
`ContentDialog` rendering. Those were exercised in the real app where stated in `docs/PROGRESS.md`, and nowhere else.

Drag and drop in the real app (2026-11-18): dragging rows onto a collection was verified end to end with injected mouse input
(panel shown, count confirmation, "2 added", a repeated drop "2 already there"). A real File Explorer drag reached the page once
(the planner classified the dropped item and the confirmation appeared; it was cancelled), but the **Explorer → managed import**
path was not completed with a real drag: automating Explorer by screen position proved unsafe on this desktop (the drag picked
up a different window's item), so those attempts were stopped. The planner and the import job it calls are covered by tests.

## 10. Search and discovery (Phase 12)
- **Conditions box** in the filter panel (AutomationId `AdvancedSearchBox`): the search language of `docs/SEARCH_DISCOVERY.md`,
  with the field list under it. Typing applies after 400 ms, Enter at once, Esc clears. Errors (`AdvancedSearchError`) say what
  and where (character position) in the UI language; the list keeps the last valid results. The active-filter badge counts each
  condition. Saved searches show their conditions with current names; deleted references read "(deleted)".
- **Details pane:** "Matched in: …" (`MatchExplanation`) and an excerpt with the matched words in bold (`MatchSnippet`) for the
  selected item; *Find similar files* (`FindSimilar`) with a cancel button, a status line and one row per file giving the reason
  and whether it is exact ("the content hashes are equal") or approximate ("not proof that the contents are the same"). A new
  selection clears both, so results never belong to another item.
- **Settings → Document text search:** an off-by-default toggle (`ContentIndexToggle`), supported types, limits, status
  (`ContentIndexStatus`), a notice when indexing is off but text is still stored, *Index now*, *Remove stored text…* (confirmation,
  Cancel is the default button).
- Every new text exists in en-US and tr-TR (parity tests).

## 11. Media intelligence (Phase 13)
- **Details pane:** after the Phase 5 facts, the stored media analysis: state (with the reason when not analysed successfully),
  when it was analysed and whether that matches the bytes resolved now, capture time with its UTC offset or "device clock, time
  zone not recorded", camera, lens, exposure, location (coordinates only when stored, otherwise "the file contains a location;
  coordinates are not stored"), picture/audio/video facts, keywords, fingerprint and group membership, and notes about malformed
  or truncated metadata. Missing values produce no row (never a placeholder); tag text is neutralized for display (ADR-071).
- **Find similar files:** two more reasons — *Looks similar (visual fingerprint, approximate)* with the fingerprint likeness in %
  and the note that it is not proof, and *Same burst* marked as related only. *Identical content* remains the only exact reason.
- **Settings → Media analysis:** the analysis toggle (`MediaAnalysisToggle`, on by default), limits, status (`MediaAnalysisStatus`:
  analysed / not supported / damaged / too large, fingerprints, groups, bursts), the separate *Store GPS coordinates* toggle
  (`MediaLocationToggle`, off) with how many files contain a location, a notice when analysis is off but records remain,
  *Analyse now*, *Analyse all again*, *Remove media records…* (confirmation). Errors stay visible after the reload that follows.
- **Thumbnails:** audio files with an embedded cover show it (also vault copies); others keep the type icon — no fake pictures.
- **Search:** the conditions hint lists the media fields in both languages.
- Not done: duration/dimension badges in list and grid rows; a grouped "similar pictures" page; a map.
- All new strings exist in en-US and tr-TR (94 keys; parity and "every key exists" tests).

## 12. Multi-storage (Phase 15)
- **Referenced Folders rows:** storage-type glyph and text (Local disk, Removable drive, Network share, Optical disc, Virtual drive,
  unknown), name and full path (tooltip for long UNC paths), a state glyph **and** text (Available, Drive not connected, Network share
  not reachable, Access denied, Folder not found on its drive, Different drive or folder at this path, Not checked yet; "read-only"
  appended for write-protected media), capacity as Windows reports it ("120 GB free of 500 GB", "40 GB free", or "Capacity not
  reported" — nothing is guessed), item count and size, last scan and last check. The row's automation help text is the state.
- **Buttons:** Add folder…, Rescan, **Check now** (bounded check, the result as a message), **Locate folder…** (folder picker →
  relocation), Remove from library. The scanning bar has **Pause** and Cancel; a paused scan resumes from Background Tasks.
- **Needs attention bar** (selected folder): one paragraph saying what happened and what ArchiveX does about it (offline files stay
  in the library; shares are re-checked with back-off; nothing was scanned for a different device). It offers only the fitting action:
  *Use this storage…* (identity mismatch) or *Use the found location…* (an unverified candidate). Both confirm first with the reason
  ("it is on a different drive", "it is a different folder on the same drive", "its identity cannot be read"); the default button is
  Cancel and the text states that files are matched by path and the rest marked missing, never deleted.
- **Removing a folder with items:** the dialog shows how many items move to ArchiveX Trash and how many keep another copy; files on
  disk are not changed. Default: Cancel. The folder disappears from the list at once; the Trash move is a background task.
- **Details pane:** each copy says why it cannot be reached ("Offline — drive not connected", "Offline — network share not
  reachable", "Offline — a different drive is at this path", "Inaccessible — access denied", "Missing — folder not found on its
  drive").
- **Updates:** the page follows storage state changes while it is shown (coalesced to one reload per 400 ms); checks never run on
  the UI thread.
- All new strings exist in en-US and tr-TR (80 keys; parity, placeholder and "every key exists" tests).

## 13. Automation (Phase 14)
- **Place:** a new sidebar destination *Automation* (after Duplicates); one scrolling page of cards in the Phase 11 card style: Rules,
  the dry-run / run changes card (shown when there is something to show), History, Folder watching and scheduled scans.
- **Rules card:** New (Ctrl+N), Edit (double-click), Enable / disable (asks first and says when the rule will run), Move up / down
  (precedence, "higher rules win conflicts"), Delete (confirmation, default Cancel; history and undo stay). Each row shows name, On /
  Off / Invalid as text, the condition in the search language with current names, the actions, and the triggers ("by hand, after folder
  scans"). Dry run / Dry run all enabled / Run now / Run all enabled; the run buttons are disabled while a manual run is going, and a
  second click starts nothing (message "A run is already in progress").
- **Rule editor:** separate sections *Condition: which items*, *Actions: what changes, in this order*, *Triggers: when it runs by
  itself*, then "Enabled" (unticked by default) and the safety sentence ("never move, rename, delete or change files; every run can be
  undone"). The condition is typed in the search language (English or Turkish names); errors are the Phase 12 localized syntax and
  name messages, shown in the dialog, which stays open with the input unchanged. Actions: kind + target pickers (tags; manual collections
  only), add/remove lines, at most 8.
- **Preview card:** title "Dry run: N change(s) would be made" or "Run: N change(s) made", and a sentence that says plainly whether
  anything changed ("Dry run: nothing has been changed …" / "These changes were made by this run …"); counts by action, already
  satisfied, conflicts, skipped targets; conflict lines naming winner, loser and why; changes 100 at a time ("Show more"). *Apply these
  changes* confirms first and is refused (message) if a rule changed since the dry run.
- **History card:** rule names, mode, trigger, time, result ("Completed: 120 change(s), 2 conflict(s), 0 skipped …", "differs from the
  dry run", "partly undone: 98 restored, 2 kept because they changed since …"). Show changes, Undo (confirmation, default Cancel),
  Cancel run. A run is never described as fully undone when values were kept.
- **Watching and schedules card:** the watch switch with status ("Watching 2 folder(s). Not watched: 1 (offline, removable, network or
  not verified)"), the schedules list ("Mon Fri at 09:30 - All folders", last run, next run, last result), New / Edit / Delete. The
  schedule editor shows only the fields of the chosen kind (interval, time, days).
- **Accessibility foundations:** every icon-only button has an automation name and tooltip text in both languages; list rows carry the
  item name as automation name; states are text, never colour alone; the editor is a ContentDialog (keyboard focus and Esc as usual);
  button rows scroll horizontally in narrow windows and the page scrolls vertically. Full verification is Phase 18.
- All new strings exist in en-US and tr-TR (182 keys; parity, placeholder, "every key exists" and enum-key tests).

## 14. Devices & sync page (Phase 16)

- New sidebar entry **Devices & sync** (between Automation and Integrity Center). One page, five cards that never mix workflows:
  *This device* (name, ID, LAN key fingerprint, identity status, renew), *Export metadata to a file*, *Import metadata from a file*
  (review, folder mappings, options, paged conflicts with both values side by side, per-conflict and per-kind decisions, Apply is
  disabled while a conflict is open), *LAN transfer* (off switch, receiving session with duration, pairing, paired devices, inbox of
  received packages) and *Transfer files to a paired device* (plan preview, send, history with resume and discard).
- Dialogs: the pairing code (large, monospaced, with the other device's key fingerprint; "Codes differ" is the default button), the
  incoming transfer offer (sender, files, size, collisions, free space, policy; *Receive* stays disabled until a folder is chosen),
  confirmations for apply, send, revoke, renew identity and discard (consequential ones default to Cancel).
- Progress shows real counts (records, files, bytes) — never an estimated percentage — with a Cancel button.
- Accessibility: list items carry names (conflicts read "item, field: local / incoming"), all controls are standard WinUI controls with
  headers or labels; text boxes update while typing (no focus dependency). Comprehensive verification stays with Phase 18.
- Real-app walk (Debug x64, two isolated installations, synthetic files, 2026-11-21): export via the save dialog, import with review,
  conflict shown and resolved, restart persistence, LAN enable/receive/pair (codes equal on both windows), transfer plan, offer dialog
  with destination, cancel mid-transfer of a 2 GiB file, resume, SHA-256 equal, revoke, LAN off (no socket), Turkish UI. Found and
  fixed: clipped long Turkish category labels (wrap grid → vertical list), label save depending on focus, a missing space in Turkish
  labels, review counts, history not refreshed after a cancelled send.

## 15. File operations (Phase 19)

- **Library**: *Copy to folder…* and *Move to folder…* in the details pane (one item) and the bulk panel (several items), *Compare the two
  selected items* (exactly two), and the same three in the context menu (folder picker → preview → approve). The preview dialog states consequences first ("originals are only read", "original to the Windows Recycle Bin", "nothing is
  ever overwritten or deleted permanently", "a finished operation cannot be undone"), then counts ("12 selected: 10 will run, 2 skipped")
  and the first 300 rows (skipped rows first, each with its reason). Cancel is the default button. Conflicts offer *Keep both (rename)*;
  Replace is never offered.
- **Duplicates page**: a *Recycle Bin* check box on each available referenced copy, *Clean up…* per group (preview → approve), and the
  *Find duplicates in the background* switch (off by default).
- **Operations page** (sidebar, after Background tasks): every operation with its state ("Completed" only when every file succeeded;
  otherwise "Finished with problems" and full counts), progress while running, *Pause*, *Cancel* (confirmed), *Resume* and *Roll back*
  (confirmed, with what it will and will not undo), and the per-file results of the selected operation (problems first).
- Words kept apart: *Remove from ArchiveX* / *Trash* (catalog only) versus *Recycle Bin* (Windows, files) versus *Roll back* (unfinished
  operations only).

## 16. Power tools (Phase 20)

- **Progressive disclosure:** Settings → Power tools → *Show power tools*, off by default. Off, no Phase 20 command, button, shortcut or
  sentence appears outside that Settings section; the Phase 19 preview texts are unchanged.
- **Rename files…** (Library context menu, Shift+F2, bulk and details buttons): one dialog with the naming template and a one-line token
  reference, live validation (a reason in words, announced politely), an example for the first selected file, find/replace, letter case
  of name and extension, counter order and start, *Rename related files with them*, *If a name is taken, add a number*, presets and
  *Save as preset* inside the same dialog (a window shows one dialog at a time). *Preview* leads to the usual preview: rows read
  *old name → new name*, related files are marked, skipped rows say why.
- **Reversibility in words:** every preview (power tools on) says whether the operation can be undone; one without a reversal path
  needs *I understand that this cannot be undone in ArchiveX* ticked before its approve button is enabled. "Remove from ArchiveX" (Trash),
  "send to the Recycle Bin", "roll back" (unfinished) and "undo" (finished) stay four different words.
- **Operations page:** *Undo…* / *Redo…* per finished operation with an undo state line (also in the row's spoken name); Ctrl+Z undoes and
  Ctrl+Y redoes the selected operation — always through a preview. Visual design unchanged (Phase 11 card list); the V1 redesign
  can restyle these controls without touching the view models.

## Check #2 remediation (2026-11-28)
New sidebar destination **ArchiveX Trash** (after Duplicates; 20 destinations). Confirmations start on Cancel (ADR-158). Duplicates
copy rows show the full path on its own wrapping line with kind and availability below. See [CHECK_2_REMEDIATION.md](audits/CHECK_2_REMEDIATION.md).
