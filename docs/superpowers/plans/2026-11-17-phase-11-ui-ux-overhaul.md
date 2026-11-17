# Phase 11 — UI/UX overhaul: implementation checklist

Result (2026-11-18): implemented and verified as recorded in `docs/PROGRESS.md` (Phase 11 entry); `[~]` marks partial items.

Branch `phase-11-ui-ux-overhaul` from `main` = `origin/main` = `3fb0bd0`. Official scope: `docs/MILESTONES.md` § Phase 11.
This file is the working checklist; results are recorded in `docs/PROGRESS.md`.

## Stage A — review and baseline
- [x] Read MILESTONES, PROGRESS, ARCHITECTURE, SECURITY, PRIVACY, BACKUP_RECOVERY, audit #1 report
- [x] Branch created; other worktree (`claude/gifted-knuth-629236`) left alone
- [x] Baseline Debug build + full suite; counts recorded

## Stage B — UI testability (audit #1 priority; before any redesign)
- [x] New assembly `ArchiveX.Presentation` (no WinUI reference): view models, rows, localizer interface, incremental
      collection core, navigation scope, formatting helpers
- [x] Seams: `IUiDispatcher` (enqueue + timer), `IImageFactory` (decoded images as opaque objects), `NoticeSeverity`
      (replaces `InfoBarSeverity` in view models), `AppFacts` (version/package facts), `DialogGate`
- [x] App keeps only XAML, WinUI adapters, pickers, dialogs, theme
- [x] Architecture test: Presentation references no `Microsoft.UI*` / WindowsAppSDK
- [x] Test project `ArchiveX.Presentation.Tests` (runs in the existing `dotnet test` / release script / CI)
- [x] Test localizer reading the real `Resources.resw` (missing keys fail tests)
- [x] Regression tests: AUD-006 (disk-full/I-O as message), AUD-007 (play on vanished file → message),
      AUD-008 (second dialog request), AUD-010 (paging while a page is in flight), AUD-011 (overlapping/late preview),
      AUD-012 (cancel of a restore that did not take effect)

## Stage C — audit follow-ups in scope
- [x] AUD-011 rest: stale failure path in `PreviewViewModel.OpenAsync`, render/late results
- [x] AUD-018: thumbnail cache trim/clear off the UI thread
- [x] AUD-026: `File.Exists` per row and backup listing off the UI thread; list reload version checks
- [x] AUD-019: text session disposed when its first load fails (Preview, small)
- [x] "No database call on the UI thread": enforced by instrumentation + test

## Stage D — design system and navigation
- [~] Theme tokens (spacing, radii, type ramp styles, surfaces), page header pattern — existing styles kept and documented
      (`docs/UI_UX.md` §2); no new shared empty-state control (each page keeps its own empty text)
- [x] Navigation: page titles, selection sync, back (Alt+Left, mouse back), state preservation per section
- [x] Dashboard overview from verified data only
- [x] Narrow-window layout (NavigationView adaptive, details pane collapse)

## Stage E/F — library, selection, DnD, shortcuts
- [x] Grid view next to list (virtualized, shared selection model, persisted view mode)
- [x] Selection model: select all loaded / clear / count; stale rows ignored; confirmation with item count for batch actions
- [x] Edit item name/description in the UI
- [~] Drag and drop: Explorer files → managed import via the existing import job (validated) — done; items → collection: not done
- [x] Context menus by capability; shortcuts (Ctrl+F, Ctrl+A, Ctrl+C, Delete, Enter, Esc, F5, Alt+Left), discoverable

## Stage G/H — search, preview, recovery, errors
- [x] User-facing error mapping (disk full, access denied, missing, database unavailable…) — no raw exception text
- [x] Search: progress, clear, no-result state, stale-result protection (tests)
- [x] Preview: request sequencing tests, safe states
- [x] Recovery: off-thread loading (done); database-only wording was already explicit on the page and in the restore
      confirmation (kept, now repeated on the Dashboard); duplicate-submission guard (existing, now tested)

## Stage I — accessibility and localization
- [x] AutomationProperties names for icon-only controls; every new string in en-US and tr-TR

## Stage J — verification and docs
- [x] Full suite, Release build (`Build-ArchiveXRelease.ps1`), MSIX validation
- [x] Benchmarks: first page / search / dashboard at 1M vs Phase 8 values; frame-time harness
- [x] Real-app walkthrough with isolated `ARCHIVEX_DATA_DIR`
- [x] Docs: MILESTONES, PROGRESS, ARCHITECTURE §7, ADRs (from ADR-0xx), `docs/UI_UX.md`, audit register status
