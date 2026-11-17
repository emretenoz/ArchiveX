# Phase 12 — Advanced search and discovery: working checklist

Branch `phase-12-advanced-search-discovery` from `main` = `origin/main` = `5c45aa5` (2026-11-18). The official milestone is
`docs/MILESTONES.md` § Phase 12; this list is the order of work. Baseline (Debug): build 0 warnings / 0 errors; 1,099 tests,
1,074 passed, 0 failed, 25 skipped. Schema 5, version `0.1.0-preview`. The other worktree (`claude/gifted-knuth-629236`) is not touched.

## 1. Query model (workstream 1)
- [x] `SearchExpression` (AND / OR / NOT, grouping; pinned field and comparison values; depth/term/text limits)
- [x] Advanced search language `SearchSyntax` (English + Turkish fields and keywords, quoted values, sizes, dates, ranges)
- [x] `ItemQuery.Where` compiled to one parameterized predicate (`SearchExpressionSql`); references resolved by name
- [x] Smart collection filters version 2 (structured `where`), version 1 still written without conditions
- [x] References between smart collections (evaluated in place) with cycle and depth limits at save and at evaluation
- [x] Equivalence: random expressions = reference evaluation; flat filters = same conditions as an expression

## 2. Index (workstream 2)
- [x] Measure name-substring search before changing anything (raw SQL, P-cores pinned, 100k / 1M)
- [x] Trigram table adopted (ADR-087) with backfill job; scan fallback while incomplete
- [x] Covering folder index for "faster counts for large referenced folders"
- [x] Batched, pausable, resumable index rebuild (AUD-021)

## 3. Content extraction (workstream 3)
- [x] Opt-in setting (library-scoped), off by default; enable / disable / clear
- [x] Bounded extraction job (size, characters, time, one file at a time), plain-text formats; online-only never opened
- [x] Stamps for change detection; resumable; failures recorded per item; search never fails because of extraction
- [x] Content search field and snippets; redaction of content from diagnostics/logs

## 4. Discovery (workstream 4)
- [x] Similar files: identical content (hash), similar names, same type + similar size and date, same folder
- [x] Match explanations (matched in name / path / tags / collections / description / content) with snippets

## 5. Limits (workstream 5)
- [x] Expression limits; page size limit (existing); cancellation interrupts SQLite (existing, covered for expressions)
- [x] Stale results never replace newer ones (view model)

## 6. UI (Presentation + WinUI)
- [x] Advanced conditions box with errors, saved-search name/update/delete, smart collections distinguishable
- [x] Content indexing settings; similar files panel; match explanation in details
- [x] en-US and tr-TR strings

## 7. Verification
- [x] Phase 8 catalog benchmarks + Phase 12 benchmarks at 10k/100k/500k/1M (P-cores pinned)
- [x] Full suite; release script; MSIX verification
- [x] Real app with isolated `ARCHIVEX_DATA_DIR` (no File Explorer, window-only captures)

## 8. Documentation
- [x] `docs/SEARCH_DISCOVERY.md`, ADR-086…, ARCHITECTURE, PERFORMANCE, SECURITY, PRIVACY, UI_UX, MILESTONES, PROGRESS
