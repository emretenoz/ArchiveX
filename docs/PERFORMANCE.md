# Performance and scalability (Phase 8)

Status: measured 2026-11-17 on the branch `phase-8-performance-scalability`. All numbers below were produced by the opt-in
benchmark suites in this repository; nothing is estimated. They are **indicative for this machine** (see Environment), not
guarantees.

## 1. Summary

| Area | Before (Phase 7 code) | After (Phase 8) | At |
|---|---:|---:|---|
| Dashboard statistics | 9,553 ms | 128 ms | 1M records |
| Tags page counts | 4,485 ms | 90 ms | 1M records |
| Collections page counts | 3,039 ms | 40 ms | 1M records |
| Search, first page (common word / varied words p50) | 1,291 / 1,258 ms | 426 / 364 ms | 1M records |
| Managed Archive count | 821 ms | 1.5 ms | 1M records |
| Collection filter count | 2,908 ms | 36 ms | 1M records |
| Referenced-folder filter count | 10,463 ms (quadratic) | 7.1 ms | 10k records |
| First page of any unfiltered list / keyset page 51 | 0.2 ms | 0.2 ms | 1M records |
| Initial folder scan | 2,530 files/s | 3,735 files/s | 100k real files |
| Rescan, nothing changed | 44,469 files/s | 73,507 files/s | 100k real files |
| Managed allocations, initial scan | 23.9 KiB/file | 11.1 KiB/file | 100k real files |
| Search while a rescan runs (p50 / p95) | 131 / 153 ms | 35 / 46 ms | 100k-file catalog |
| First thumbnail request after restart | 2,949 ms | 1.8 ms | 100k cache entries |
| Library list | count before first page, no cancellation | first page first, obsolete queries interrupted | UI |

Correctness was checked on every measured result (direct SQL references; `QueryEquivalenceTests` compare every rewritten
statement with its Phase 7 form on every build). No data format changed except one additive index (schema 5).

## 2. Environment and limitations

- Intel Core i9-14900KF (32 logical CPUs), 64 GB RAM, NVMe SSD (2 TB), Windows 11 Pro 10.0.26300, .NET SDK 10.0.400,
  Microsoft.Data.Sqlite 10.0.14 (bundled SQLite), **Release** build, no debugger.
- The OS file cache was warm: catalog templates are copied right before use and generated files were just written. Cold-start
  disk reads, hard disks and network shares were **not** measured. On an HDD, scans and large counts will be slower.
- Benchmarks ran one at a time on an otherwise idle desktop; background Windows activity was not controlled.
- UI frame times were not measured automatically in Phase 8; Phase 11 added a frame-time probe (§14.3).
- Latencies are wall-clock times of one service call (thread-pool hop + pooled connection + statement), p50/p95/max over
  5 (≥500k) or 15 repetitions after one warm-up. "alloc/op" is process-wide managed allocation per operation
  (`GC.GetTotalAllocatedBytes`), so it includes work on other threads during the call.

## 3. Methodology

### 3.1 Synthetic records vs. real files
- **Synthetic catalogs** (`SyntheticCatalog`, generator version 2, seed 20261117): records only, no files exist. 10k, 100k, 500k
  and 1M items. Names `word-word-NNNNNNN.ext` from 40 Turkish/English words (each word in ≈5 % of names), weighted
  extensions (35 % jpg …), log-uniform sizes 1 KiB–1 GiB, added times over 3 years, 2 % favorites, 0.5 % trashed, 90 %
  referenced (one source, 500 files per folder) and 10 % managed (one blob each), 50 tags (skewed; 0–2 per item), 30
  collections (10 roots × 2 children; 25 % of items in one). Full-text rows are written exactly like `SearchIndexWriter`.
  Database size: 17 MiB (10k), 171 MiB (100k), 855 MiB (500k), ≈1.7 GB (1M). Templates are generated once (raw SQL, one
  transaction: 0.8 s / 9.9 s / 60 s / ≈2.5 min) and cached in `%TEMP%\ArchiveX.Bench`; every run copies one into an isolated
  `%TEMP%\ArchiveX.Tests\<guid>` library. No `ANALYZE` statistics are created (the app never creates them, ADR-062).
- **Real filesystem** (`ScanBenchmarks`, `StressTests`): files generated in the test directory (50–100 per folder, 1–256
  bytes, distinct modification times, one 30–40-level nested branch), deleted afterwards. Never personal files.
- **Thumbnail cache** (`ThumbnailCacheBenchmarks`): 1,200-byte synthetic entries (≈ a 96 px JPEG); nothing is decoded.

### 3.2 Before/after
"Before" is commit `20982c2` (Phase 7 main) with only the benchmark files added, run in a separate worktree on the same
templates; "after" is the final branch. The referenced-folder count was skipped at ≥100k for "before" because it is quadratic
(10.5 s already at 10k). The before scan and thumbnail numbers were taken on the branch before the scanner/cache changes.

### 3.3 Reproduction
```powershell
.\scripts\perf\Invoke-ArchiveXBenchmarks.ps1                       # 10k/100k catalogs, 20k files, plans, 20k cache entries
.\scripts\perf\Invoke-ArchiveXBenchmarks.ps1 -Stress -Suites Catalog,Plans,Scan,Thumbnails,Stress   # + 500k/1M, 100k files
```
Variables (also usable with `dotnet test … -- --filter-class "*CatalogBenchmarks"`): `ARCHIVEX_BENCH=1`, `ARCHIVEX_STRESS=1`,
`ARCHIVEX_BENCH_SIZES=10000,1000000`, `ARCHIVEX_BENCH_FILES=100000`, `ARCHIVEX_BENCH_PLAN_SIZE`, `ARCHIVEX_STRESS_SIZE`,
`ARCHIVEX_BENCH_SKIP="scenario@minSize;…"`, `ARCHIVEX_PERF_OUT=<report.md>`. Delete `%TEMP%\ArchiveX.Bench` to regenerate
templates (bump `SyntheticCatalog.GeneratorVersion` when the generator changes). Ordinary `dotnet test` runs skip all of them.

## 4. Bottlenecks found (baseline)

Evidence: `EXPLAIN QUERY PLAN` from `QueryPlanReport` plus the baseline tables in §5.

| # | Symptom (baseline) | Cause (plan) |
|---|---|---|
| 1 | Referenced-folder count 10.5 s at 10k items, page 125 ms | `EXISTS … fl.source_id = $src` used `IX_FileLocations_SourceSeen (source_id=?)`: every location of the folder, once per item — O(n²) |
| 2 | Dashboard 9.6 s at 1M (startup page) | four bit-mask counts read every row (no usable index); referenced bytes joined every location to its item |
| 3 | Tags / Collections page counts 4.5 s / 3.0 s at 1M | join of every assignment to its item to exclude the trash |
| 4 | Counts with tag/collection filters 0.4–3.4 s at 1M | every catalog row tested with `EXISTS`, instead of starting from the (few) members |
| 5 | Search first page 1.2–1.4 s at 1M, even for no match (0.9 s) | `LibraryItems LEFT JOIN hits WHERE hit OR instr(name)`: every catalog row read and tested; bm25 computed for every hit even for counts |
| 6 | Managed Archive count 0.8 s at 1M | `(storage_presence & 1) = 1` cannot use an index |
| 7 | Library page waited for the full count before showing rows; no cancellation | `RefreshAsync` awaited `CountItemsAsync` first; nothing was ever cancelled |
| 8 | Initial scan 2,530 files/s, 23.9 KiB allocated per file | ~15 statements per new file (re-reading its own derived state and empty tags/collections/metadata), each prepared anew; walking paused during every batch commit |
| 9 | First thumbnail after restart waited 2.9 s (100k entries) | reads awaited the usage index, which stat-ed every entry |

Not bottlenecks (measured, left alone): keyset paging (0.2 ms at any depth vs. 33 ms for `OFFSET 500,000` at 1M), first pages of
unfiltered lists, database open (1.5 ms), connection pooling, WAL size (≤ 19 MiB after the update benchmarks, checkpointed
automatically), thumbnail generation (Phase 5: deduplicated, bounded, downsampled, cancellable), memory (flat; §8).

## 5. Catalog results (synthetic records; p50 ms, before → after)

| Scenario | 10k | 100k | 500k | 1M |
|---|---:|---:|---:|---:|
| open + initialize (pool cleared each time) | 1.5 → 1.6 | 1.5 → 1.6 | 1.5 → 1.5 | 1.4 → 1.3 |
| count all (library header) | 0.2 → 0.2 | 1.3 → 1.3 | 11.1 → 8.6 | 26.1 → 16.5 |
| first page, name ↑ | 0.3 → 0.2 | 0.2 → 0.1 | 0.2 → 0.2 | 0.2 → 0.2 |
| first page, added ↓ (Recent) | 0.3 → 0.2 | 0.2 → 0.1 | 0.2 → 0.2 | 0.2 → 0.2 |
| first page, size ↓ | 0.3 → 0.2 | 0.2 → 0.1 | 0.2 → 0.2 | 0.2 → 0.2 |
| page 51 by keyset cursor, name ↑ | 0.3 → 0.2 | 0.2 → 0.2 | 0.2 → 0.2 | 0.2 → 0.2 |
| search common word (≈5 % of names): first page | 5.5 → 4.0 | 116.8 → 39.5 | 627.6 → 210.8 | 1291.4 → 425.6 |
| search common word (≈5 % of names): count | 3.0 → 2.8 | 43.0 → 30.1 | 372.6 → 161.2 | 1242.6 → 322.4 |
| search two words: first page | 3.8 → 2.2 | 103.3 → 20.7 | 572.9 → 104.6 | 1157.7 → 206.5 |
| search two words: count | 2.2 → 0.7 | 32.9 → 17.1 | 184.3 → 88.8 | 390.8 → 176.0 |
| search rare: unique number: first page | 2.0 → 0.7 | 83.7 → 9.5 | 453.2 → 48.8 | 914.1 → 96.3 |
| search rare: unique number: count | 1.2 → 0.5 | 14.6 → 9.3 | 74.6 → 48.8 | 151.2 → 95.7 |
| search 2-char prefix: first page | 6.1 → 6.4 | 124.2 → 63.5 | 691.9 → 342.3 | 1400.3 → 696.6 |
| search 2-char prefix: count | 3.4 → 4.2 | 48.9 → 44.9 | 670.6 → 240.6 | 1655.9 → 480.2 |
| search tag name: first page | 3.9 → 2.5 | 104.7 → 21.6 | 576.2 → 111.5 | 1178.3 → 226.2 |
| search tag name: count | 2.3 → 1.8 | 34.2 → 18.8 | 197.6 → 98.8 | 413.1 → 196.9 |
| search no match: first page | 1.8 → 0.5 | 81.0 → 8.9 | 436.0 → 46.7 | 881.2 → 92.7 |
| search no match: count | 0.9 → 0.4 | 12.3 → 8.7 | 65.8 → 46.9 | 130.4 → 92.6 |
| search 20 different words: first page | 5.1 → 3.6 | 114.7 → 35.1 | 617.9 → 178.6 | 1257.6 → 363.6 |
| filter kind = image: first page | 0.3 → 0.2 | 0.2 → 0.2 | 0.2 → 0.2 | 0.2 → 0.2 |
| filter kind = image: count | 0.2 → 0.1 | 1.0 → 1.0 | 7.4 → 7.2 | 14.6 → 15.0 |
| filter favorites: first page | 0.9 → 0.8 | 10.6 → 10.9 | 14.0 → 13.9 | 13.8 → 13.5 |
| filter favorites: count | 0.1 → 0.0 | 3.3 → 3.5 | 18.0 → 18.4 | 37.1 → 36.8 |
| filter managed only: first page | 0.4 → 0.4 | 2.4 → 2.5 | 2.6 → 2.7 | 2.4 → 2.4 |
| filter managed only: count | 1.1 → 0.0 | 75.3 → 0.2 | 408.1 → 0.8 | 820.9 → 1.5 |
| filter common tag: first page | 0.5 → 0.4 | 0.5 → 0.4 | 2.2 → 2.2 | 2.7 → 2.5 |
| filter common tag: count | 2.5 → 0.5 | 35.8 → 14.5 | 936.7 → 76.1 | 2392.9 → 153.5 |
| filter rare tag: first page | 2.1 → 2.0 | 3.1 → 3.1 | 3.1 → 3.1 | 4.5 → 4.6 |
| filter rare tag: count | 1.9 → 0.1 | 29.1 → 3.5 | 181.2 → 17.4 | 378.2 → 35.5 |
| filter collection: first page | 2.2 → 2.1 | 10.4 → 10.8 | 31.2 → 31.6 | 38.2 → 37.9 |
| filter collection: count | 2.0 → 0.1 | 65.3 → 3.4 | 1242.8 → 18.0 | 2908.4 → 36.4 |
| filter collection + subcollections: first page | 2.2 → 2.1 | 5.5 → 5.7 | 13.1 → 14.0 | 15.8 → 15.6 |
| filter collection + subcollections: count | 4.9 → 0.2 | 100.0 → 11.3 | 1487.5 → 58.1 | 3441.8 → 119.3 |
| filter referenced folder: first page | 124.5 → 0.2 | — → 0.2 | — → 0.3 | — → 0.2 |
| filter referenced folder: count | 10462.5 → 7.1 | — → 80.9 | — → 409.9 | — → 862.3 |
| filter size 1–10 MiB + last 90 days: first page | 0.5 → 0.4 | 38.7 → 39.7 | 244.7 → 243.5 | 519.7 → 510.3 |
| filter size 1–10 MiB + last 90 days: count | 0.3 → 0.3 | 38.3 → 38.9 | 243.6 → 241.9 | 514.0 → 510.0 |
| filter search + kind = image: first page | 3.7 → 3.9 | 55.1 → 39.5 | 292.2 → 204.6 | 596.1 → 417.2 |
| filter search + kind = image: count | 2.7 → 2.9 | 49.6 → 30.7 | 271.2 → 165.4 | 552.4 → 331.8 |
| filter trash: first page | 0.4 → 0.4 | 8.9 → 9.0 | 45.3 → 45.7 | 90.8 → 91.6 |
| filter trash: count | 0.0 → 0.0 | 0.0 → 0.0 | 0.1 → 0.0 | 0.1 → 0.0 |
| tag item counts (Tags page) | 3.7 → 0.3 | 238.5 → 8.5 | 1875.2 → 44.9 | 4484.7 → 90.4 |
| collection member counts (Collections page) | 2.3 → 0.1 | 71.5 → 3.2 | 1289.8 → 18.5 | 3038.8 → 40.2 |
| catalog statistics (Dashboard) | 22.8 → 0.5 | 644.1 → 10.7 | 4064.5 → 61.5 | 9552.6 → 128.3 |
| duplicate candidate count | 25.8 → 25.7 | 608.2 → 610.6 | 4160.7 → 4139.8 | 9803.9 → 9801.0 |
| favorite toggle on ~1,000 items | 11.7 → 10.0 | 50.1 → 46.9 | 58.1 → 54.1 | 63.0 → 63.8 |
| assign + unassign tag on ~1,000 items | 174.2 → 193.1 | 365.1 → 340.0 | 436.0 → 435.0 | 464.0 → 452.0 |
| add + remove ~1,000 items to a collection | 172.1 → 157.0 | 345.9 → 321.9 | 425.0 → 421.0 | 451.9 → 459.0 |
| rename one item (reindexes its search row) | 2.0 → 2.0 | 2.1 → 2.0 | 2.2 → 2.0 | 2.1 → 2.0 |

Notes: "→" values are p50 in milliseconds; p95 values are in the raw reports (`artifacts\perf\…` when the script is used).
The OFFSET rows are references only (the app never uses OFFSET).

## 6. Scan results (real files, 100,000 generated files, SSD, warm cache)

| Scenario | Before | After |
|---|---:|---:|
| Initial scan (index every file) | 39.5 s — 2,530 files/s | 26.8 s — 3,735 files/s |
| Managed allocations during the initial scan | 2.34 GiB (23.9 KiB/file) | 1.08 GiB (11.1 KiB/file) |
| Rescan, nothing changed (p50 of 3) | 2,082 ms — 44,469 files/s | 1,369 ms — 73,507 files/s |
| Rescan after 1,001 modified, 1,000 added, 1,000 deleted, 500 renamed | 3,059 ms | 2,194 ms (all counts exact) |
| Search first page while a rescan runs (p50 / p95) | 131 / 153 ms | 35 / 46 ms |
| Scan cancellation, request → `ScanAsync` returned (p50 / max of 5) | 0.2 / 0.4 ms | 1.6 / 86 ms (waits for the in-flight batch to commit) |
| Process peak working set | 150 MiB | 157 MiB |

20,000 files (after): initial 5,325 files/s, unchanged rescan 69,657 files/s, changed rescan 437 ms, search during a rescan
p50 7.3 ms. The 40-level nested branch is walked iteratively (explicit stack); unreadable folders, links and long paths keep
their Phase 3 handling (covered by `FolderScannerTests`).

## 7. Thumbnail cache (100,000 synthetic entries)

| Scenario | Before | After |
|---|---:|---:|
| First request after restart | 2,949 ms (waited for the index) | 1.8 ms |
| Usage index ready (background) | — | 185 ms (size/time from the directory listing) |
| Warm hit, random key (p50 / p95) | 0.049 / 0.105 ms | 0.052 / 0.082 ms |
| Miss (p50) | 0.024 ms | 0.022 ms |
| One screen of 40 rows, concurrent hits (p50 / p95) | 1.62 / 1.81 ms | 1.72 / 1.95 ms |
| Store (temp file + atomic rename) | 0.48 ms/entry | 0.48 ms/entry |
| LRU trim of 51,135 entries (background) | 3.6 s | 3.7 s |

## 8. Stress and endurance (opt-in `ARCHIVEX_STRESS=1`)

| Test | Dataset | Runtime | Peak working set (process) | Throughput / latency | Correctness and recovery |
|---|---:|---:|---:|---|---|
| 40 × open + count + close | 100,000 | 3.0 s | 87 MiB | open+count p50 3.0 ms, p95 3.3 ms | managed heap after GC: 1.7 → 1.7 MiB (Δ +0.0 MiB); full check OK |
| initial scan, managed heap sampled every 20 ms | 100,000 | 27.7 s | 120 MiB | 3,609 files/s | managed heap above start: peak 20 MiB (bounded: batches of 500, one in flight); all files added; full check OK |
| 20,000 items × (tag + favorite + unfavorite), 4 concurrent search readers | 100,000 | 7.7 s | 147 MiB | 7,782 item updates/s; search during writes p50 56 ms, p95 72 ms (533 searches) | no reader errors (WAL readers never blocked); tag count, tag filter and full-text tag search exact; full check OK |
| 15 scans cancelled at random times (20–400 ms), then a full scan | 30,001 | 8.9 s | 150 MiB | 15 of 15 actually cancelled before finishing | final catalog = files on disk (no duplicates, none missing/unavailable); full check OK |
| 40 × open + count + close | 1,000,000 | 38.5 s | 88 MiB | open+count p50 19.0 ms, p95 20.0 ms | managed heap after GC: 1.7 → 1.7 MiB (Δ +0.0 MiB); full check OK |
| 20,000 items × (tag + favorite + unfavorite), 4 concurrent search readers | 1,000,000 | 10.3 s | 172 MiB | 5,840 item updates/s; search during writes p50 660 ms, p95 773 ms (58 searches) | no reader errors (WAL readers never blocked); tag count, tag filter and full-text tag search exact; full check OK |
| 40 × open + count + close | 500,000 | 17.6 s | 87 MiB | open+count p50 10.4 ms, p95 11.0 ms | managed heap after GC: 1.7 → 1.7 MiB (Δ +0.0 MiB); full check OK |
| 20,000 items × (tag + favorite + unfavorite), 4 concurrent search readers | 500,000 | 10.4 s | 159 MiB | 5,791 item updates/s; search during writes p50 327 ms, p95 385 ms (121 searches) | no reader errors (WAL readers never blocked); tag count, tag filter and full-text tag search exact; full check OK |

Every stress test ends with a full database check (integrity_check, foreign keys, FTS integrity, unindexed items): all passed.
Memory: the catalog benchmarks peak at 105–122 MiB working set for every size from 10k to 1M (the list never loads more than
the requested page); the managed heap after 40 open/close cycles is unchanged (1.7 MiB); a 100k-file scan stays within 20 MiB
of managed heap above its start.

## 9. Responsiveness (UI)

- Library list (`LibraryViewModel.RefreshAsync`): a new refresh cancels the previous one — its page and count statements are
  interrupted inside SQLite — and the first page is shown without waiting for the total ("Counting…" until it arrives), with
  an indeterminate progress bar while the first page loads. Selection survives a refresh for rows still in the first page.
- Search stays debounced (250 ms, Enter immediate); every keystroke after the debounce cancels the previous query.
- Pages already observe jobs through coalesced events (Phase 6); scans, imports, verification and checks run as jobs off the
  UI thread. No new synchronous database call was added to the UI thread.
- Real app on a copy of the 1M catalog (Release, isolated data folder): All Files first page + count 296 ms after navigation;
  search first page + count 161–804 ms after the 250 ms debounce; dashboard statistics ≈0.1–0.2 s after the window. Details
  and the pre-existing shutdown exit code (0xC000027B, also in Phase 7) in docs/PROGRESS.md.

## 10. Established targets (after the baseline) and status

| Target | Status (1M records unless stated) |
|---|---|
| Unfiltered list, first or any keyset page ≤ 5 ms | ✅ 0.2 ms |
| Filtered first page ≤ 50 ms | ✅ for kind, favorites, storage, tags, collections, folder (≤ 39 ms) · ❌ trash view 91 ms · ❌ size + date combination 510 ms |
| Dashboard ≤ 250 ms | ✅ 128 ms |
| Tags / Collections page counts ≤ 250 ms | ✅ 90 / 40 ms |
| Search first page p95 ≤ 500 ms for words of ≥ 3 characters | ✅ varied words p95 445 ms · ❌ 2-character prefix 697 ms |
| Header counts ≤ 500 ms | ✅ every filter count, including collection + subcollections (119 ms) · ❌ a single folder holding 90 % of the catalog (862 ms) and size + date range (510 ms) — counts only, non-blocking, cancellable |
| Initial scan ≥ 3,000 files/s, unchanged rescan ≥ 50,000 files/s (SSD, warm) | ✅ 3,735 / 73,507 |
| Scan memory bounded | ✅ ≤ 20 MiB managed heap above start for 100k files; two 500-file batches at most |
| Scan cancellation ≤ 250 ms | ✅ max 86 ms |
| Query cancellation | ✅ interrupted inside SQLite (test asserts < 2 s for an endless query; typically immediate) |
| No lost records or wrong results | ✅ equivalence tests, benchmark checks, stress convergence, full checks |

## 11. Remaining limitations and follow-ups

- **Substring search is linear** (name-index scan: ≈95 ms floor at 1M; 2-character prefixes ≈0.7 s). Follow-up: a trigram
  index over `sort_name` as a pre-filter (ADR-063).
- **A referenced folder holding most of the catalog**: its count takes 862 ms at 1M (≈900,000 distinct item lookups); the
  first page is 0.2 ms and the count is non-blocking and cancellable. Candidate: a covering `(source_id, item_id)` index.
- **Combined range filters** (size + "last 90 days": 510 ms at 1M) use one range index and sort by name.
- **Duplicate candidate count** (≈10 s at 1M) runs only inside the duplicate-analysis job as its progress total; unchanged.
- **Bulk tag/collection edits** reindex each item (≈0.45 s per 1,000 items at 1M).
- **Migration 0005 at upgrade**: 3.6 s at 1M including the pre-migration backup; shown as part of startup, no progress UI.
- **Search during heavy writes** at 1M: p50 660 ms (readers share CPU and cache with the writer; never blocked).
- Not measured: HDD, network shares, cold OS cache, UI frame times, low-memory conditions (no reliable in-process way to
  constrain memory; bounded structures are asserted instead), Arm64.

## 12. Phase 9 (security) impact

Measured 2026-11-17 on the same machine, Release, default sizes (`Invoke-ArchiveXBenchmarks.ps1 -Suites Thumbnails,Scan`);
"before" is `099ed2c` (Phase 8 main) in a temporary worktree, "after" the Phase 9 branch. Two to four runs per side; p50 ms.

| Scenario | Before | After | Note |
|---|---:|---:|---|
| Thumbnail store, 20k entries (per entry) | 0.94-1.03 | 1.34 (1.51-1.56 before the open-first change) | `OwnedDirectory` opens and pins `cache\thumbnails\xx`, then renames by handle |
| Thumbnail warm hit / one screen of 40 rows | 0.45-0.52 / 17.0 | 0.12 / 3.8-4.1 | read path unchanged by Phase 9; the difference is run-to-run environment noise |
| Initial scan, 20k files | 6,436 | 6,376 | scanner code unchanged |
| Unchanged rescan, 20k files | 340 | 417 | scanner code unchanged; single run each, noise |
| Changed rescan | 690 | 577 | unchanged code |

- The only measurable cost is about **+0.4 ms per stored thumbnail** (a handful of extra handle opens). A thumbnail store
  follows a decode and encode that take several to tens of milliseconds on a background worker, so generation throughput is
  affected by a few percent at most; reads, which dominate scrolling, are untouched. Accepted (ADR-067).
- Imports add a constant number of handle operations per file (pin staging, open the blob bucket, rename by handle); this is
  negligible next to copying and hashing every byte twice and was not benchmarked separately.
- Catalog queries, search and the Phase 8 statement shapes are unchanged (no catalog-query code changed), so the catalog
  benchmarks were not re-run. Overlap checks that resolve final paths run when a folder is registered or the vault moves, and
  once per imported file (two attribute-only handle opens).
- Pre-existing benchmark issue (not caused by Phase 9, fails identically on `099ed2c`): at the default 20k size
  `ThumbnailCacheBenchmarks` halves the limit to about 12 MiB, which the 64 MiB minimum (`AppSettings`) clamps back to 64 MiB,
  so the trim step removes nothing and `Assert.True(removed > 0)` fails. The 100k run used in §7 is not affected. Left for a
  benchmark fix outside this phase.

## 13. Phase 10 (reliability and recovery) impact

Measured 2026-11-17 on the same machine, Debug test build, warm OS cache, single runs (indicative). Recovery numbers come from
the opt-in `RecoveryEnduranceTests` (`ARCHIVEX_STRESS=1`); the scan check from `ScanBenchmarks` (`ARCHIVEX_BENCH=1`).

| Scenario | Result | Note |
|---|---:|---|
| Start-up probe after a clean exit, 100k-item catalog | 34 ms (median of 5) | header, page count, schema read; the whole initialization took 67 ms |
| Start-up deep check after an unexpected end, 100k items | 433 ms (`quick_check`) | only after a crash/kill or a recorded damage (ADR-076); ≈ 3 s at 1M (Phase 6 measurement) |
| Backup + validation, 100k items (171 MiB) | 2.6 s | page-by-page copy; managed heap grew 1 MiB (streamed, not buffered) |
| Restore preview (validation + comparison), 100k items | 2.2 s | hashing + `integrity_check` of the backup |
| Catalog vs. storage comparison, 100k items | 0.6 s | presence checks only |
| Backup, ~2,000-item catalog | 99 ms median / 99 ms p95 (25 cycles) | |
| Initial scan, 20k files | 3,966 ms (5,050 files/s) | Phase 8 after: 5,325 files/s; Phase 9 run: 6,376 ms — run-to-run noise, scanner unchanged |
| Unchanged rescan / changed rescan, 20k files | 275 / 444 ms | Phase 9 run: 417 / 577 ms |
| Search while a rescan runs, 20k files | p50 7.3 ms, p95 9.3 ms | |

- The only change on a hot path is a `try`/`catch` around every write transaction (`SQLITE_FULL` → `DatabaseFullException`),
  which costs nothing unless an exception is thrown; catalog queries and the scan pipeline are unchanged, so the catalog
  benchmarks were not re-run.
- The start-up probe adds about 34 ms per start (one extra non-pooled open); acceptable for its purpose.
- Backups no longer block: they run page by page (1024 pages per step) and can be cancelled between steps.

## 14. Phase 11 (UI/UX) impact

Measured 2026-11-17 on the same machine, **Release**, 1M-record synthetic catalog (generator version 2), warm OS cache.

### 14.1 Catalog services: Phase 11 against `main` on the same day
Phase 11 changes no catalog query. To separate Phase 11 from today's machine state, the Phase 8 `CatalogBenchmarks` ran at 1M
twice, back to back: once on `main` (`3fb0bd0`, a separate worktree) and once on the Phase 11 branch.

| Scenario (p50 ms) | Phase 8 record | `main` today | Phase 11 today |
|---|---:|---:|---:|
| count all (library header) | — | 44.9 | 45.8 |
| first page, name ↑ | 0.2 | 0.4 | 0.4 |
| search common word: first page | 426 | 920.5 | 911.9 |
| search common word: count | — | 700.5 | 693.1 |
| search two words: first page | — | 465.4 | 460.4 |
| search 20 different words: first page | 364 (varied words) | 852.0 | 841.1 |
| catalog statistics (Dashboard) | 128 | 294.0 | 284.7 |
| tag item counts (Tags page) | 90 | 200.3 | 197.7 |
| filter referenced folder: count | — | 1,842.4 | 1,831.4 |

**Reading:** Phase 11 is equal to `main` within noise for every catalog scenario. Both are about 2× the Phase 8 record for
search and statistics in these runs; that difference already exists on `main` and is not caused by Phase 11. Its cause was
investigated afterwards: see §14.4 (CPU core placement of the benchmark process, not code).

### 14.2 What a page waits for (view models, `ViewModelBenchmarks`)
| Scenario at 1M | p50 ms | p95 ms | Note |
|---|---:|---:|---|
| All Files: first page shown | **120.5** | 126.8 | before the fix below: 2,493 ms |
| All Files: first page + total count | 101.8 | 121.2 | Phase 8 real-app record: 296 ms |
| Dashboard: full load | 265.3 | 1,225.2 | statistics, sources (names), imports, tasks, integrity, backups; p95 includes the previous iteration's background folder count still running |
| Search (common word): first page shown | 1,215.2 | 1,662.3 | service first page ≈ 900 ms (§14.1) + options and count started together |
| Select 1,000 loaded rows | < 0.1 | < 0.1 | selection model and count text |
| Back navigation: restore query and selection, scroll to row 900 | 58.7 | 76.4 | five pages read to find the anchor |
| Recovery page load | 50.5 | 57.8 | backups and markers read off the UI thread |

**Found and fixed in Phase 11:** the library page and the Dashboard waited for `ISourceService.ListAsync`, which counts every
location of every source — 2.3 s at 1M when one folder holds 896,000 files — before showing anything (the library needed only
the names for its filter list). New `ListSourcesAsync` (names only, one indexed read) is used for filter lists; the Dashboard shows
the folder names at once and fills their counts afterwards (`SourceCountsLoaded`). The Referenced Folders page still counts (that
is its purpose). Peak working set during the view-model benchmark: 142 MiB.

### 14.3 Frame times (real app, `ARCHIVEX_FRAME_PROBE`)
The app scrolls the All Files list and then the grid at a quarter of the viewport per frame for 900 frames while every frame is
timed (`CompositionTarget.Rendering`); incremental page loads, container recycling and thumbnail requests happen as in real use.
Release build, 1M-record catalog copy in an isolated data folder, default window (1320 × 860 logical px), high-refresh display.

| View | Frames | Distance | p50 ms | p95 ms | p99 ms | max ms | > 33 ms | Rows loaded |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| List | 900 | 128,618 px | 5.6 | 6.6 | 13.6 | 14.8 | 0 | 2,400 |
| Grid | 900 | 133,123 px | 5.5 | 7.9 | 8.2 | 10.3 | 0 | 2,400 |

Not measured: frame times on a 60 Hz display or a slower GPU, with thumbnails decoding for real image files (the synthetic catalog
has no files), and at 125–200 % scaling.

### 14.4 Why search at 1M measured ≈ 2× the Phase 8 record (investigation, 2026-11-18)
Same dataset in every run: the cached 1M template (`SyntheticCatalog` generator version 2, fixed seed — the generator and the
benchmark code are unchanged since Phase 8), Release, warm OS cache (template copied right before each run, one warm-up).

1. **Code since Phase 8** — no catalog query changed between `18e4eef` (Phase 8 tip) and `main`: the only edits on the read path
   are a fault-injection hook in `SqliteConnectionFactory` and a disk-full `catch` around write transactions.
2. **Phase 8 code on today's machine** — `CatalogBenchmarks` built from `18e4eef` in a separate worktree, 1M: search common word
   first page **902.7 ms**, 20 different words 834.8 ms, statistics 294.0 ms, count all 22.0 ms. So the Phase 8 code itself is
   ≈ 2× its own record today: the difference is not in the code.
3. **CPU core placement** — the i9-14900KF has 8 performance cores (logical CPUs 0–15) and 16 efficiency cores (16–31). The same
   `ServiceCostBreakdown` at 1M, pinned with `start /affinity`:

| Affinity | search 'tatil' relevance | search 'tatil' name | statistics | count all |
|---|---:|---:|---:|---:|
| P-cores only (`FFFF`) | **449.7** | 348.7 | 146.2 | 21.8 |
| E-cores only (`FFFF0000`) | 883.4 | 684.9 | 268.6 | 42.0 |
| all cores (how the runs in §14.1–14.2 ran) | 911.2 | 696.3 | 146.5 | 40.6 |

   With all cores allowed, Windows placed the long single-threaded queries of the test host (started from a background shell,
   no foreground window) on efficiency cores. Pinned to performance cores, search returns to the Phase 8 record (426 ms).
4. **The real app** — in the foreground Release app at 1M, a search's first page took **p50 559 ms, max 756 ms** over 7 words
   (frame-time probe, includes the count query that starts in parallel): performance-core speed. Users of a focused window are
   not affected.

**Conclusion:** root cause verified — scheduling of the benchmark process on efficiency cores, not a code regression. No query was
changed. Fix applied to the measurement: every benchmark table now records the process affinity (`Bench.Placement()`); for numbers
comparable with Phase 8, run the suites pinned, for example
`start /affinity FFFF /wait /b dotnet test --project tests\ArchiveX.Integration.Tests -c Release -- --filter-class *CatalogBenchmarks`.
Not measured: a minimized or background ArchiveX window (Windows may then use efficiency cores; searches are user-started from a
focused window).

## 15. Phase 12 (advanced search and discovery)

Measured 2026-11-18 on the same machine (i9-14900KF, NVMe, Release), **pinned to the performance cores**
(`start /affinity FFFF`, see §14.4), warm OS cache, synthetic catalogs of §3 (generator version 2). p50 in ms unless stated;
raw tables (p95, max, allocations) in the run reports (`TrigramEvaluation`, `SearchDiscoveryBenchmarks`, `CatalogBenchmarks`).

### 15.1 Trigram decision (ADR-087), measured before any code change (raw SQL, `TrigramEvaluation`)
| 1M items | name-index scan (`instr`) | trigram phrase, ids only |
|---|---:|---:|
| `TAT` / `TATIL` (≈ 5 % of names) | 101.7 / 99.7 | 40.0 / 43.8 |
| `RAPOR-FATURA` (627 names) | 97.2 | 7.1 |
| unique number (7 / 5 digits) | 101.0 / 102.1 | 0.6 / 0.3 |
| no match (`ZZQ`, `ARAP`) | 100.5 / 99.8 | 0.0 / 0.0 |
| `-00` (every name) | 102.9 | 7.8 |
Build in one transaction 22.2 s, +118 MiB (1,720 → 1,837 MiB, +7 %); 1,000 inserts 9.0 ms. `detail=none` was rejected: it cannot
answer phrases (needles > 3 characters). At 100k: 1.4 s, +13 MiB. Target set in ADR-087 (≤ 50 ms candidates for ≥ 3 characters
at 1M): met.

### 15.2 Upgrade and backfill (`SearchDiscoveryBenchmarks`)
| | 100k | 1M |
|---|---:|---:|
| upgrade to schema 6 (migration 0006 incl. pre-migration backup; creates `IX_FileLocations_SourceItem`) | 636–909 | 4,991–5,245 |
| trigram backfill, all batches of 5,000 (job work) | 384 | 5,164–5,285 |
| longest backfill batch (write lock held) | 40 | 56 |
| database growth after upgrade + backfill | +19 MiB (172 → 191) | +184 MiB (1,720 → 1,903) |
At 10k: 0.1 s upgrade, 35 ms backfill, +1 MiB. (The 500k template was generated at schema 6, so it shows no upgrade.)

### 15.3 Search before → after the backfill (Phase 8 search paths, same rows asserted)
| Search | 100k | 500k | 1M |
|---|---:|---:|---:|
| common word: first page / count | 41.5 → 35.7 / 31.3 → 25.5 | 212.7 → 196.3 / 166.5 → 143.1 | 450.6 → 365.6 / 341.5 → 284.0 |
| rare number: first page / count | 10.3 → 0.3 / 10.2 → 0.2 | 48.5 → 0.4 / 48.8 → 0.2 | 106.7 → 0.6 / 104.1 → 0.5 |
| no match: first page / count | 9.6 → 0.1 / 9.3 → 0.1 | | 100.7 → 0.2 / 99.7 → 0.1 |
| two words: first page / count | 21.9 → 12.6 / 18.3 → 9.3 | | 222.1 → 120.4 / 191.1 → 87.4 |
| 2 characters (no trigram possible): first page | 65.7 → 66.1 | | 744.5 → 684.9 |

### 15.4 Phase 12 workloads at 1M (100k in brackets)
| Workload | p50 |
|---|---:|
| conditions `(name:tatil OR name:rapor) type:image -favorite:yes`: page / count | 120.7 / 639.0 (13.0 / 60.8) |
| conditions `(tag OR under:collection) type:document`: page / count | 41.3 / 721.7 (33.8 / 70.8) |
| conditions `size:1MB..10MB added:2025`: page / count | 511.0 / 508.7 — same as the Phase 8 flat size + date filter (510) |
| conditions `-type:image -storage:managed ext:pdf`: page / count | 3.6 / 82.4 |
| conditions `path:<folder>`: page / count — per-item EXISTS → one IN pass over the rows → over the path-key index (final) | 1,654 → 3,381 → **149** / 7,776 → 3,517 → **272** |
| saved search including another smart collection: page / count | 29.9 / 452.2 |
| page 21 of a conditions query by keyset cursor | 0.3 |
| content search (2 % of items with text), common word: page / count — before → after the driver set | 37.5 → 135.1 / 324.7 → 136.0 |
| content search, rare word: first page — before → after the driver set | 114.1 → 0.3 |
| folder count (90 % of the catalog in one folder) | 95 (Phase 8: 862) |
| explain 100 results (UI explains only the selected item) | 192.5 |
| similar files for one item | 361.5 |
| cancel a full-scan count 30 ms after start (time until it returns) | 31.5 (max 32.1) |
| add one item in its own transaction (search + trigram rows) | 2.11 (p95 4.06) |
| full batched rebuild, 1,000,000 items (20,000 with text) | 80 s without pauses; 191 s with the 100 ms pause per batch |
| a rename while the rebuild runs | without pauses p50 34 / p95 1,432 / max 9,437 ms; with pauses p50 7.1 / p95 66.6 / max 1,123 ms |
| process peak working set | 147 MiB |
Database growth from extracted text: +9 MiB for 20,000 short texts at 1M.

### 15.5 Phase 8 catalog suite on this branch (1M, P-cores; template migrated, trigram backfill not run)
Every row equals the Phase 8 record (§5) within noise — e.g. search common word 424.3 (426), rare 96.2 (96.3), 2-char 692.2 (697),
tag counts 89.2 (90.4), statistics 134.2 (128.3), favorite toggle 63.0 (63.8) — except:
- **filter referenced folder: count 862 → 95 ms** (covering index, ADR-090);
- **open + initialize: 1.3 ms → 4,223 ms**: not a Phase 12 change. Since Phase 10 the start-up runs `quick_check` when the previous
  session did not end cleanly (ADR-076); the benchmark closes its test library without the clean-exit marker, so every reopen
  takes the deep path (≈ 4 s at 1M, as recorded in §13). A cleanly closed library opens with the cheap probe.

### 15.6 Notes and limits
- `path:` reads every referenced path key (no index can answer a substring of a path): the final form scans the partial
  `UX_FileLocations_PathKey` index (keys only) and reads location rows for matches only: 272 ms to count at 1M.
- Compound conditions without a full-text/trigram part (OR of names, tags, sizes) walk the sort index for pages and every item for
  counts, like Phase 8 flat filters; counts are cancellable and run after the first page.
- The rebuild trades duration for responsiveness (pauses); it is a rare, user-started repair.

## 16. Phase 13 (media intelligence)

Measured 2026-11-18 on the same machine (i9-14900KF, 32 logical CPUs, NVMe, Debug test build, **not pinned** to the performance
cores unless stated), synthetic data only. Suites: `MediaBenchmarks` (opt-in, `ARCHIVEX_BENCH=1`, `ARCHIVEX_STRESS=1` for 100k files and
the 500k/1M catalogs), `MediaQueryPlans` (plans and raw-SQL alternatives), `MediaSimilarityMeasurements` (§16.4).

### 16.1 Media analysis throughput (real files, real job)
1,000 distinct generated files (50 % JPEG 640×480, 30 % PNG 256×256, 10 % WAV 1 s, 10 % tagged MP3) exposed as N items through NTFS hard
links (no extra disk; every item is resolved, detected, read, decoded and saved separately; OS file cache warm). Folder scan first, then
the `MediaAnalysis` job (parallelism 3 on this machine).

| | 10k files | 100k files |
|---|---:|---:|
| first analysis (every file, incl. grouping) | 26.5 s — 377 files/s | 299.5 s — **334 files/s** |
| re-run, nothing changed (the start-up case) — before the candidate-query fix | 2.4 s | 214.7 s (O(N²): every page re-sorted all media items) |
| re-run, nothing changed — after (candidate pages walk the primary key) | — | **33.1 s — 3,021 files/s** |
| process peak working set | 115 → 184 MiB | 123 → 219 MiB |
| cancellation (request → job settled) | 13 / max 45 ms | 11 / max 212 ms |

The re-run still resolves every copy on disk (one metadata read per file) to detect changes; that is the cost of not missing a changed
file. At 334 files/s an upgraded library of 100,000 media files is analysed in about 5 minutes of background work.

### 16.2 Search with media conditions (synthetic MediaInfo rows; p50 ms, first page / count)
One MediaInfo row per item (≈ 60 % images, 25 % video, 15 % audio; random facts; random 64-bit fingerprints with planted near-copies).
Forms (ADR-091): an index-bounded count decides between an id set / driver (≤ 5,000 matches) and a per-row probe (`EXISTS`).

| Condition (matches at 1M) | 100k | 1M — first form (`IN` list) | 1M — final |
|---|---:|---:|---:|
| `width>=6000` (145k) | 13.6 / 650 | 2,510 / 8,589 | **18.0** / 9,056 |
| `orientation:portrait` (423k) | 226 / 869 | 14,335 / 22,150 | **681** / 10,700 |
| `taken:2024-05` (10k) | 44.8 / 44.8 | 14,838 / 19,847 | **184** / 9,864 |
| `camera:"cam 7"` (0, text scan) | 74 / 74 | 598 / 533 | 632 / 647 |
| `duration:1m..2m` (40k) | 178 / 174 | 9,827 / 18,844 | **54.5** / 9,926 |
| `type:image width>=3000 -similar:yes` (264k) | 7.7 / 580 | 12,433 / 14,293 | **10.7** / 5,821 |
| `media:pending` (0) | 428 / 416 | 17,378 / 2,232 | 4,046 / 4,183 |

- The first form materialized every matching item id (36-byte text) in a temporary B-tree that spilled to disk at 1M (5–20 s per page).
- **First pages are fast** for rare and common conditions alike (10–700 ms at 1M). **Counts of broad media conditions at 1M take 6–11 s**:
  they probe MediaInfo once per catalog item at random and are I/O bound with SQLite's default 2 MiB page cache. Measured alternative
  (`MediaQueryPlans`, raw SQL): the same count takes **2.2 s with a 64 MiB page cache** (10.6 s default); walking in id order or counting
  from the MediaInfo side does not help (7–10 s). A larger page cache is a connection-wide change that also affects the Phase 8 statements and
  memory; it is recorded as a follow-up, not adopted in Phase 13. Counts run after the first page and are cancellable (unchanged behaviour).
- `media:pending` has to check every media-type item for a missing record (4 s at 1M); it is meant for the transition after an upgrade.

### 16.3 Similar files and grouping
| | 100k | 1M |
|---|---:|---:|
| similar files, 20 pictures (all reasons) | 4.1 s (205 ms/item) | 39 s (1.95 s/item) |
| similar files, 20 videos (Phase 12 reasons only) | 4.1 s | 39 s |
| same 20 items before / after MediaInfo rows exist (`MediaQueryPlans`) | — | 30.0 s / 31.4 s (+5 %) |
| regroup (≈ 60 % of items fingerprinted): read / compute / write — first version | 1.1 / 5.7 / 0.0 s | 14.1 / 388.7 / 2.9 s |
| regroup — final (compressed band arrays, pairs once, 256-member cap per band value) | **1.1 / 0.9 / 0.2 s** | **14.1 / 53.0 / 2.6 s** |
| peak working set during regroup | 123 MiB | 289 MiB |

- The visual reason adds about 5 % to *Find similar files*; the lookup itself is < 1 ms (band indexes). The ≈ 1.5–2 s per item at 1M is the
  Phase 12 reasons on this unpinned run (Phase 12 recorded 361 ms pinned to the performance cores, §15.4); not investigated further here.
- Grouping runs at the end of each analysis job, in the background. An earlier run with degenerate synthetic fingerprints (many sharing
  a band value) made the first version quadratic (110 s at 500k); the per-band cap bounds that case.

### 16.4 Visual similarity accuracy (`MediaSimilarityMeasurements`, 120 pictures)
Resize 50 %/25 %, recompression to q=0.5/0.2 and resize + recompression: 100 % detected (max pHash distance 4); centre crop 5 %: 97.5 %;
10 %: 72.5 %; 20 %: 4.2 %; 0 false positives among 7,140 unrelated pairs (minimum distance 14). Details: `docs/MEDIA_INTELLIGENCE.md` §5.

### 16.5 Storage
MediaInfo with all indexes at 1M rows: +380 MiB (1,720 → 2,099 MiB file incl. schema-6/7 upgrade); ≈ 2.1 MiB per 10k rows. Inserting rows
with random fingerprints costs 100–190 µs per row in one large transaction (band indexes are random inserts); the analysis job saves 48 rows
per transaction.

### 16.6 Phase 8 catalog suite: this branch against `main`, same session (1M, Release, P-cores `start /affinity FFFF`)
`main` (8dc47be, schema 6) was built in a temporary detached worktree and run directly before/after this branch under identical
conditions (template migrated, trigram backfill not run, no MediaInfo rows). p50 ms, `main` → branch:

| Scenario | main | branch |
|---|---:|---:|
| search common word: first page / count | 618.0 / 475.3 | 591.3 / 436.0 |
| search rare number: first page / count | 149.7 / 148.0 | 141.6 / 140.2 |
| search 2-char prefix: first page / count | 993.5 / 700.6 | 953.5 / 728.2 |
| filter size 1–10 MiB + 90 days: first page / count | 839.3 / 835.3 | 828.8 / 803.1 |
| filter common tag: first page / count | 4.2 / 218.1 | 4.9 / 252.1 |
| filter referenced folder: count | 137.9 | 153.4 |
| tag item counts / collection member counts | 146.5 / 63.1 | 139.8 / 62.8 |
| catalog statistics | 213.0 | 206.8 |
| favorite toggle on 1,000 items / tag assign+unassign | 101.1 / 895.9 | 85.1 / 706.0 |
| duplicate candidate count | 17,202 | 15,489 |
| open + initialize (deep start-up check, §15.5) | 5,540 | 6,081 |

Every row is within run-to-run noise (differences of up to ±15 % in both directions): **no regression from Phase 13**. Both are about
45 % slower than the Phase 12 record of §15.5 on this day (e.g. rare number 140–150 vs 96.2 ms, tag counts 140–147 vs 89.2 ms), for rows Phase 13 does not touch
either; that is machine state, which is why the comparison is made within one session.

## 17. Phase 13.1 (decoder worker)

Measured 2026-11-18 22:09–22:10 UTC (benchmark clock), Debug build, 32 logical CPUs, same session for both modes
(`WorkerBenchmarks`, `MediaBenchmarks.Media_analysis_throughput_on_real_files(Worker|InProcess)`, `ARCHIVEX_BENCH=1`).

### 17.1 Latency

| Scenario | in-process p50 / p95 ms | worker p50 / p95 ms |
| --- | ---: | ---: |
| Cold start of a restricted worker + first 256 px thumbnail (1024×768 JPEG), 5 runs | — | 127.0 (max 188.6) |
| 256 px thumbnail, 1024×768 JPEG | 12.8 / 18.5 | 11.4 / 13.8 |
| 256 px thumbnail, 4000×3000 JPEG | 232.0 / 300.4 | 210.2 / 231.1 |
| Preview open, 4000×3000 JPEG (decoded to ≤ 4096 px) | 241.2 / 308.0 | 260.6 / 283.9 |
| Request after the worker died (restart + thumbnail), 5 runs | — | 128.2 (max 134.1) |

The worker adds about one copy of the pixel buffer over the pipe (a 4096×3072 preview is 48 MiB: ≈ +20 ms p50). Allocation in
ArchiveX drops for thumbnails (389 KiB vs 1.6–20 MiB per thumbnail) because decoding buffers live in the worker.

### 17.2 Throughput and memory

| Scenario | in-process | worker |
| --- | ---: | ---: |
| 2,000 × 256 px thumbnails, 8 parallel | 198/s | 216/s (4 workers, peak worker commit 27 MiB) |
| Media analysis, 10k real files, first run | 362 files/s | **473 files/s** (3 workers, peak worker commit 87 MiB, 0 crashes) |
| Media analysis, unchanged re-run | 6,103 files/s | 5,919 files/s (no decoding: stamps only) |
| Analysis cancellation (request → settled), p50 / max | 15 / 27 ms | 11 / 22 ms |
| ArchiveX peak working set during analysis | 191 MiB | 192 MiB (same process ran the in-process case first) |

Analysis is faster through the worker because decoding no longer competes with ArchiveX's own garbage collector and the analysis
job's parallelism maps onto separate processes. No regression was accepted; PDF sessions now load the document once per rendered
page (the 1,500-page test document still opens and renders its last page within the 10 s test bound).

## 18. Phase 13.2 (poster frames, badges, container tags)

Measured 2026-11-20 (`VideoPosterMeasurements`, Debug build, 32 logical CPUs). Synthetic 1920×1080 H.264 MP4, 20 s, written by the
Windows encoder; 10 runs each after one warm-up request.

| Poster frame | p50 ms | max ms |
| --- | ---: | ---: |
| Vault copy (Source Reader), worker, 96 px | 48.0 | 50.6 |
| Vault copy (Source Reader), worker, 256 px | 49.6 | 51.0 |
| Vault copy (Source Reader), in-process, 256 px | 49.0 | 114.1 |
| Referenced copy (shell thumbnail), worker, 256 px | 5.0 | 232.2 (first call; the shell keeps its own cache) |

A poster frame is made once per content identity and size and then served from the thumbnail cache like every other thumbnail
(generator version 3 invalidates the earlier entries once). Badges cost one indexed `MediaInfo` lookup per loaded page of 200 rows
(primary-key lookups by item id); its cost was **not measured** separately in this phase. The container
readers read at most the header object (ASF), the `meta` box (HEIF) or the Info/Tracks/Tags elements (Matroska, ≤ 1 MiB each);
clusters and media data are skipped by size.

## 19. Phase 15 (multi-storage)

Measured 2026-11-21 on the development machine (32 logical CPUs, one NVMe SSD, Windows 11, Debug build) with
`MultiStorageBenchmarks` (`ARCHIVEX_BENCH=1`, `ARCHIVEX_STRESS=1` for 500k/1M) on the Phase 8 synthetic catalogs (one referenced
source holds about 90 % of the locations) and on generated files in `%TEMP%`. No HDD is installed, so HDD numbers are **not
measured**; the OS file cache cannot be purged without administrator rights, so every scan number is **warm cache**. The network
numbers use the loopback administrative share `\\localhost\C$` (the SMB redirector and server on the same PC — no real network
latency or bandwidth limit).

### 19.1 Catalog operations (p50, ms; one source holding the share of locations shown)

| Operation | 10k | 100k | 500k | 1M |
|---|---:|---:|---:|---:|
| Open + upgrade to schema 8 (pre-migration backup included; templates are schema 5, so 0006–0008 run) | 117 | 759 | 3,573 | 6,994 |
| Drive unplugged: source locations → Offline (batches of 5,000) | 90 (9,027) | 1,129 (90,089) | 5,681 (450,290) | 11,231 (900,734) |
| … first-page query running concurrently (p95 / max) | 1 / 1 | 1 / 14 | 1 / 8 | 1 / 13 |
| Drive reconnected: Offline → Available | 96 | 1,097 | 5,357 | 10,638 |
| Search while the source is offline (word: first page + count) | 8.1 | 84.6 | 476.7 | 960.1 |
| Count `availability:offline` | 0.8 | 24.9 | 123.6 | 266.2 |
| Sources list with counts and sizes (Referenced Folders page) | 10.8 | 118.4 | 628.3 | 1,283.6 |
| Sources list without counts (monitor tick, filters) | < 0.1 | < 0.1 | < 0.1 | < 0.1 |
| File location lookup, 100 items one by one | 1.3 | 2.6 | 1.7 | 1.4 |
| Drive-letter change: rewrite all paths + search documents | 603 | 7,655 | 55,261 | 149,684 |
| … per batch of 2,000 (one transaction; p95 / max) | 151 / 151 | 220 / 226 | 318 / 421 | 486 / 610 |

A second unplug/reconnect cycle gave the same numbers within ±5 %. Offline propagation runs at 77,000–100,000 locations/s and never
blocked the concurrent first-page query for more than 14 ms (short transactions; readers use WAL snapshots). The path rewrite is the
expensive operation (≈6,000–15,000 paths/s, dominated by reindexing each item's search document because the path is searchable);
it runs inside the scan job, so the UI stays responsive, but other writers wait up to ≈0.6 s per batch at 1M. Peak working set of
the benchmark process: 134 MiB at every size (bounded batches). The "sources list with counts" cost is the Phase 11 per-source count
(it was already ≈0.9 s at 1M in Phase 8); the monitor never uses it.

### 19.2 Probes (p50 of 20, ms)

| Probe | p50 | p95 | Result |
|---|---:|---:|---|
| Local folder: identity, capacity, facts | < 0.1 | < 0.1 | Reachable |
| Unused drive letter | < 0.1 | < 0.1 | VolumeAbsent |
| Loopback share `\\localhost\C$\…` (SMB) | 5.8 | 8.4 | Reachable, network class, same folder identity as the local path |
| Hung network folder (simulated, never returns) | 15,012 | — | TimedOut after the 15 s network limit; joined calls start no new thread |

### 19.3 Folder scans, 100,000 generated files (50 per folder), warm cache

| Listing | Initial scan | Unchanged rescan (p50 of 3) |
|---|---:|---:|
| Local NTFS, native listing with file IDs (default) | 38.4 s — 2,603 files/s | 1,594 ms — 60,991 files/s |
| Local NTFS, .NET enumerator (no file IDs; what FAT/exFAT/ReFS/servers without the class use) | 36.2 s — 2,760 files/s | 1,515 ms — 64,174 files/s |
| Loopback share `\\localhost\C$` (native listing; file IDs not used on network storage) | 37.1 s — 2,692 files/s | 1,909 ms — 52,477 files/s |

The native listing is within run-to-run noise of the .NET enumerator (initial scans are bound by catalog inserts, rescans by the
per-folder lookups); it adds file IDs at no measurable cost. Through the loopback share an unchanged rescan is ≈20 % slower than
locally. Comparison with the Phase 8 record (26.8 s initial, 1,369 ms rescan): see §19.4.

### 19.4 Same benchmark on `main` and on this branch (Phase 8 `ScanBenchmarks`, 100,000 files, run back to back)

| Scenario | `main` `8d680f1` | Phase 15 branch | Change |
|---|---:|---:|---:|
| Initial scan | 36.3 s — 2,755 files/s | 38.2 s — 2,619 files/s | +5 % |
| Managed allocations, initial scan | 1.12 GiB | 1.17 GiB | +5 % |
| Rescan, nothing changed (p50) | 1,538 ms | 1,575 ms | +2 % |
| Rescan after 1,001 modified / 1,000 added / 1,000 deleted / 500 renamed | 2,678 ms (all counts exact) | 2,897 ms (all counts exact) | +8 % |
| Search first page while a rescan runs (p50 / p95) | 34.4 / 48.4 ms | 33.7 / 46.6 ms | = |
| Cancellation (p50 / max) | 1.7 / 131 ms | 1.8 / 141 ms | = |
| Peak working set | 154 MiB | 156 MiB | = |

Phase 15 costs a few per cent on scans (file IDs stored with every new location, the identity probe before and after the walk, file-ID
updates in rescans); single runs, so differences under ≈5 % are within noise. The Phase 8 record (26.8 s initial, 1,369 ms rescan)
is not reproduced by `main` itself on this machine today (36.3 s): the gap to that record is environmental, not a Phase 15 regression.

## 20. Phase 14 (automation engine)

`AutomationBenchmarks` (opt-in: `ARCHIVEX_BENCH=1`, sizes with `ARCHIVEX_BENCH_SIZES`), on copies of the Phase 8 synthetic catalogs
(`%TEMP%\ArchiveX.Bench`, schema 5 templates upgraded to 9 on open), Debug build, 32 logical CPUs, process affinity all CPUs, warm
cache, SSD, 2026-11-21. Each catalog: a broad rule (*type is image* → add tag + add to a manual collection, ≈ 52 % of items, two changes
per item), a selective rule (*tag AND name contains*), and the broad rule against a second rule that removes the same tag and membership
from items whose name contains "a" (conflicts). Wall-clock times of the whole job (queue → completed). Numbers below: 100k and 1M from
the run on `b09fed3` (after the two access-path fixes of §20.2); 10k and 500k from the run before the undo fix (dry/real/conflict rows
are comparable; their undo rows are the pre-fix ones and marked so).

### 20.1 Results

| Scenario | 10k | 100k | 500k | 1M |
|---|---:|---:|---:|---:|
| Open + upgrade to schema 9 (incl. pre-migration backup) | 0.1 s | 0.6 s | 3.2 s | 6.4 s |
| Dry run, broad rule (planned changes) | 0.09 s (10,322) | 0.81 s (103,466) | 4.3 s (517,986) | 8.4 s (1,037,042) |
| Real run of that dry run (applied + journal + search documents) | 0.47 s | 5.5 s | 28.0 s | 57.7 s |
| — throughput | 22,000 changes/s | 18,700 changes/s | 18,500 changes/s | 18,000 changes/s |
| Same rule again (all already satisfied) | 0.06 s | 0.44 s | 2.1 s | 4.3 s |
| Undo of the real run | (0.69 s pre-fix) | 7.9 s | (71.6 s pre-fix) | 82.8 s (12,500 changes/s) |
| Dry run, selective rule | 17 ms | 38 ms | 125 ms | 248 ms |
| Dry run, two conflicting rules (conflicts; 10,000 rows kept) | 0.13 s (6,924) | 1.06 s (69,544) | 4.9 s (346,444) | 10.4 s (693,998) |
| Text search "rapor" while a real run writes, p50 (idle p50) | 5 ms (3.9) | 44 ms (43) | 216 ms (211) | 442 ms (428) |
| History: newest 50 runs / journal page of 100 (first or last) | ≤ 0.2 ms | ≤ 0.2 ms | ≤ 0.2 ms | ≤ 0.2 ms |
| Start-up: reconcile runs + trigger catch-up | ≤ 4 ms | ≤ 4 ms | ≤ 4 ms | ≤ 4 ms |
| Schedule dispatch: 32 due schedules, start-up pass | 67 ms | 109 ms | 75 ms | 92 ms |
| Watcher: 1,000,000 change events counted | 41 ms | 45 ms | 43 ms | 42 ms |
| Peak working set of the test process | 139 MiB | 142 MiB | 139 MiB | 142 MiB |

- **Bounded memory:** the peak working set does not grow with the catalog (≈ 140 MiB at 10k and at 1M): batches of 500 items, the
  plan of one batch at a time, journal and preview read in pages. A million watcher events leave the managed heap unchanged (counted,
  never queued).
- **Searches are not blocked:** the same text search while a 1M real run commits batches is 3 % slower at p50 (442 vs 428 ms; max 471 ms
  over 116 searches). Each batch transaction is short (500 items).
- **Real-run cost** is dominated by re-indexing the search document of every changed item (tags and collections are searchable) in the
  same transaction as the change and its journal row — the price of "index and catalog always agree" (ARCHITECTURE §6).
- **Dry-run equivalence at scale:** every real run in these tables reported `matches dry run: True`.

### 20.2 Findings fixed during the measurements
| Finding | Cause | Fix | Before → after |
|---|---|---|---|
| Dry run grew faster than the catalog (10k 0.18 s, 100k 4.0 s) | for a type/extension condition the planner used `IX_LibraryItems_Extension` and sorted every match for every batch | the match query walks the primary-key index in id order (`INDEXED BY`, ADR-062 practice) | 100k dry run 4.0 → 1.2 s; "already satisfied" 3.7 → 0.44 s |
| Undo grew quadratically (100k 8.7 s, 500k 72 s, 1M 217 s) | `state = 1 ORDER BY seq DESC` walked the primary key and passed every already-undone row in every batch | read through `IX_AutomationChanges_State` | 1M undo 217 → 83 s |

### 20.3 Phase 8 catalog benchmark, `main` vs. this branch (back to back, 100k)
`CatalogBenchmarks` at 100k on `main` `f0b4b4b` (detached worktree) and on this branch, run one after the other on the same machine: every
row equal within noise (largest difference +8 % on a 13 ms count; text searches 42.8 → 43.0 ms, tag filter count 16.0 → 16.6 ms,
folder count 8.8 → 9.4 ms). Phase 14 changes no catalog query; the new tables are not touched by ordinary searches. 1M was not
re-compared (the Phase 12/15 1M records stand).

## 21. Phase 16 (device sync and portability)

`SyncBenchmarks` (opt-in: `ARCHIVEX_BENCH=1`, `ARCHIVEX_STRESS=1` for 500k/1M), on copies of the Phase 8 synthetic catalogs (upgraded to
schema 10 on open), Debug build, 32 logical CPUs, warm cache, SSD, 2026-11-21. Import target: an empty library in its own folder. Wall-clock
times of the whole operation. Conflicts: 1 % of the items edited differently on both sides. Memory: peak working set of the test process
and the managed heap after a full collection (before → after the operation).

### 21.1 Results

| Scenario | 10k | 100k | 500k | 1M |
|---|---:|---:|---:|---:|
| Open + upgrade to schema 10 | 0.16 s | 0.95 s | 4.7 s | 14.3 s |
| Export preview (whole catalog) | 0.12 s | 0.84 s | 4.9 s | 14.9 s |
| Export, default categories (write + read-back verification) | 0.52 s | 4.1 s | 16.5 s | 52.0 s |
| — package size | 403 KiB | 4.0 MiB | 19.7 MiB | 39.3 MiB |
| Partial export by the most common tag (≈ 11 % of items): preview / export | 0.06 / 0.13 s | 0.36 / 0.90 s | 4.6 / 7.4 s | 10.9 / 16.8 s |
| Partial export of favorites (≈ 2 %): preview / export | 7 / 32 ms | 0.13 / 0.27 s | 0.70 / 1.5 s | 1.4 / 2.6 s |
| Full validation pass (checksum, structure, references) | 0.08 s | 0.37 s | 1.9 s | 7.1 s |
| Import: copy + validate + analyse (empty catalog) | 0.72 s | 6.7 s | 15.2 s | 67.1 s |
| Import: apply (new items with tags, memberships, search documents) | 4.5 s | 72 s | 305 s | 1,023 s |
| — throughput / longest batch of 500 / median batch | 2,200/s · 0.28 s · 0.23 s | 1,380/s · 0.58 s · 0.37 s | 1,630/s · 1.3 s · 0.29 s | 970/s · 1.2 s · 0.52 s |
| Re-import of the same package: analysis / apply (all unchanged) | 0.49 / 0.57 s | 5.8 / 9.5 s | 28 / 36 s | 53 / 85 s |
| Conflict detection (analysis) — conflicts found | 0.43 s — 99 | 5.9 s — 995 | 16.9 s — 4,982 | 43.9 s — 9,959 |
| Conflict page of 100 (first / last, keyset) | ≤ 1 ms | ≤ 1 ms | ≤ 2 ms | ≤ 1 ms |
| Resolve all conflicts (one statement) | 3 ms | 4 ms | 16 ms | 13 ms |
| Apply after resolution | 0.73 s | 7.8 s | 24.9 s | 57.9 s |
| Peak working set / managed heap after | 139 MiB / 3 MiB | 135 MiB / 3 MiB | 126 MiB / 3 MiB | 139 MiB / 3 MiB |

(The partial-export row is from the run after the fix in §21.2; the other rows are from the full run before it, whose unfiltered paths the
fix does not touch.)

- **Bounded memory:** the working set does not grow with the catalog (≈ 130–140 MiB at every size, as in Phase 14) and the managed heap
  stays at 3 MiB: export streams records, the reader streams lines, analysis and apply work in batches of 500, conflicts are read in pages.
- **Transactions are short:** the longest apply batch at 1M took 1.2 s (median 0.5 s); searches and other writers interleave between
  batches. A first import of 1M items takes 17 minutes, dominated by writing the search document of every new item in the same
  transaction (ARCHITECTURE §6 — catalog and index always agree); it is a one-time cost and can be cancelled and resumed.
- **Analysis is linear:** 1M items analysed in 53–67 s (≈ 15,000–19,000 items/s), conflicts are found at the same speed.

### 21.2 Findings fixed during the measurements
| Finding | Cause | Fix | Before → after |
|---|---|---|---|
| Export grew faster than the catalog (100k preview 3.2 s, export 8.1 s) | paging `id > after ORDER BY id LIMIT 500` over a query the planner drove by another index, re-sorted per page | the unfiltered selection walks the primary-key index (`INDEXED BY`, ADR-062 practice) | 100k export 8.1 → 3.7 s, preview 3.2 → 1.1 s |
| Partial export quadratic (1M, tag filter: preview 520 s, export 999 s) | the Phase 12 filter query was evaluated again for every page | the filtered selection is computed once by one statement into a temporary id spool (16 bytes per item, deleted on close) and both passes page from it | 1M: preview 520 → 10.9 s, export 999 → 16.8 s |

### 21.3 Network (loopback harness, not a LAN)
All transfer timings are from the loopback relay of `FileTransferTests` (`TcpRelay`): a 20 MiB transfer cut after 12 MiB resumes from the
last 8 MiB checkpoint (less than 20 MiB crosses the resumed connection); 40 ms latency per 16 KiB segment and a 4 MiB/s limit complete
with monotonic progress; the real-app walk moved 2 GiB over loopback TLS, cancelled and resumed. These are local-harness results — no
measurement on a real network or a second device exists yet (DEVICE_SYNC.md §9). Packet loss cannot be simulated below TCP on loopback.

### 21.4 Phase 8 catalog benchmark, `main` vs. this branch (back to back, 100k)
`CatalogBenchmarks` at 100k on `main` `fc5fbca` (detached worktree) and on this branch, run one after the other: every row equal within
noise (text search "common word" count 79.4 → 80.2 ms, tag-name search count 51.1 → 53.0 ms, common-tag filter count 39.3 → 40.2 ms,
folder count 21.1 → 21.5 ms, keyset pages 0.4–0.5 ms on both). Phase 16 changes no catalog query; the tombstone triggers add one primary-key
delete per inserted item and one insert per deleted item. Both runs were slower than the Phase 14 record of §20.3 on the same machine
(machine state, not code: `main` itself measured the same).

## 22. Phase 17 (plugin architecture and SDK)

Measured 2026-11-21 (UTC) with `PluginBenchmarks` (opt-in): Debug build, this development PC (32 logical CPUs, SSD, warm cache), the real
restricted host (`ArchiveX.PluginHost.exe` in an AppContainer), the two example plugins and the Phase 8 synthetic catalogs.

```powershell
$env:ARCHIVEX_BENCH = "1"; $env:ARCHIVEX_STRESS = "1"; $env:ARCHIVEX_PERF_OUT = "$env:TEMP\archivex-perf17.txt"; dotnet test --project tests\ArchiveX.Plugins.Tests\ArchiveX.Plugins.Tests.csproj -- --filter-class "*PluginBenchmarks"
```

### 22.1 Platform costs

| Scenario | Result |
|---|---|
| Start-up recovery + discovery, no plugins | 3.5 ms |
| Start-up recovery + discovery, 20 disabled + 5 invalid plugins | 13.9 ms (no host started, no plugin code loaded) |
| Manifest parse + validate | 17.8 µs each (10,000 in 178 ms) |
| Package inspection with per-file SHA-256 (example package) | 0.17 ms each |
| Enable (integrity check + first host start + initialize + shutdown; includes the one-time copy of the host binaries) | 258 ms |
| Session start (verify files, AppContainer start, Hello, Initialize), ×10 | p50 82 ms, p95 85 ms, max 85 ms |
| Classify round trip, 1 item (×200) | p50 0.09 ms, p95 0.13 ms (first call 19 ms: JIT in the host) |
| Classify round trip, 500 items (×50) | p50 3.1 ms, p95 3.4 ms; host peak working set 51 MiB |
| Disable with an open session → host process exited | 14 ms |
| First successful run after a host crash (50 items, end to end) | 110 ms (fresh host, no restart storm) |

Plugin discovery does not load code, so start-up is unaffected by installed plugins (≈ 10 ms for 25 registered ones); hosts start only
when the user enables, runs or exports.

### 22.2 Extension points on large catalogs

Classifier: example A with the tag permission (pages of 500, every answer validated, labels stored as a pending run, then made current
in one transaction). Exporter: example B to a CSV file with tags. "Catalog first page" is an ordinary `QueryItemsAsync` (100 items) before
and after the run — plugin data must not slow the catalog.

| Catalog | Classifier run | Items/s | Test-process peak WS | Label summary (top 12) | Labels of one item | Catalog page before → after | CSV export | Export items/s |
|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 10k | 0.37 s | 26,761 | 137 MiB | 12.8 ms | 0.1 ms | 8.1 → 0.5 ms | 0.17 s (1 MiB) | 56,871 |
| 100k | 2.7 s | 36,695 | 130 MiB | 148 ms | 0.1 ms | 1.5 → 0.6 ms | 0.82 s (13 MiB) | 121,626 |
| 500k | 14.0 s | 35,718 | 130 MiB | 758 ms | 0.5 ms | 5.2 → 0.7 ms | 3.0 s (66 MiB) | 164,963 |
| 1M | 26.0 s | 38,496 | 139 MiB | 1,523 ms | 0.1 ms | 0.9 → 0.7 ms | 5.4 s (133 MiB) | 185,689 |

(The "before" catalog page includes the first query of a freshly opened library; "after" is warm.)

- Both extension points are linear in the catalog size with constant memory (keyset pages over the primary key; managed heap 3 MiB
  before and after at every size): the whole catalog is never handed to a plugin or held in memory.
- The label summary groups all labels of the plugin's current run (≈ 4 per item) and takes 1.5 s at 1M; it runs off the UI thread when
  the Plugins page shows a plugin. Labels of one item use `IX_PluginLabels_Item` (sub-millisecond at every size).
- Ordinary catalog queries are unaffected (no plugin table joins the item queries).

### 22.3 Resource limits (enforced)

| Resource | Limit |
|---|---|
| Concurrent plugin hosts | 2 (sessions per plugin: 1) |
| Host memory | 512 MiB commit per process (job), GC heap ¾ of it |
| Deadlines | start 15 s, initialize 10 s, call 30 s, cancel grace 2 s |
| IPC | request 16 MiB, answer 32 MiB, JSON depth 8 |
| Items per request | 500 |
| Labels | 16 per item, 64 characters each |
| Export text | 4 Mi characters per answer, 256 Mi per export |
| Plugin data folder | 256 MiB (checked after each session; over it → quarantined) |
| Packages | 64 MiB file, 64 MiB uncompressed, 32 MiB per entry, 256 entries |
| Failures | 3 within 10 minutes → quarantined; no automatic retry |

Not measured: HDD or cold cache, an installed MSIX, CPU-heavy third-party plugins (CPU time is bounded only by the deadlines).

## 23. Phase 18 (accessibility and localization)

Phase 18 changes no catalog query, scan or thumbnail path; what it adds on the UI path is a composed accessible name per realized row
(two cached resource strings and one `string.Format`), a picker focus hook and a throttled announcement after a search. Measured
2026-11-22 on the same machine, Release, 1M-record synthetic catalog (template `catalog-g2-1000000.db`), `main` (`6477eac`, separate
worktree) and the Phase 18 branch back to back, two runs each.

**View models (`ViewModelBenchmarks`, all cores, p50 ms):**

| Scenario at 1M | `main` run 1 / 2 | Phase 18 run 1 / 2 |
|---|---:|---:|
| Dashboard: full load | 278.3 / 277.0 | 281.7 / 279.0 |
| All Files: first page shown | 39.5 / 42.2 | 40.7 / 40.0 |
| All Files: first page + total count | 37.1 / 39.3 | 37.4 / 39.0 |
| Search (common word): first page shown | 448.9 / 441.7 | 449.5 / 462.3 |
| Back navigation: restore and scroll to row 900 | 31.7 / 31.6 | 31.6 / 32.2 |
| Recovery page load | 25.5 / 25.3 | 25.6 / 25.4 |
| Peak working set (MiB) | 160 / 159 | 161 / 157 |

**Real app, frame times while scrolling the 1M catalog (`ARCHIVEX_FRAME_PROBE`, 900 frames each):**

| Build | List p50 / p95 / max ms | Grid p50 / p95 / max ms | Frames > 33 ms |
|---|---|---|---:|
| Phase 18 (run a) | 5.6 / 7.9 / 18.1 | 5.5 / 7.7 / 16.7 | 0 |
| `main` (run a) | 5.6 / 8.2 / 17.8 | 5.5 / 7.7 / 17.7 | 0 |
| Phase 18 (run b) | 5.6 / 8.2 / 18.2 | 5.5 / 7.5 / 14.9 | 0 |
| `main` (run b) | 5.6 / 8.1 / 18.5 | 5.5 / 7.8 / 17.4 | 0 |

**UI Automation tree at 1M (Phase 18, All Files):** a full descendant walk of the window returned 418 elements in 71 ms; the list
exposed 51 realized rows — virtualization keeps the automation tree small regardless of catalog size.

**Reading:** equal within run-to-run noise on every scenario; no regression accepted or hidden. Startup with the 1M catalog was about
7.0 s for both builds (window shown); the first run of each data folder was longer because the copied template was migrated.
Not measured: Narrator running during the benchmarks; announcement cost under a screen reader; frame times at 200 % text or 175 %
display scale.

## 24. Phase 19 (advanced file operations)

Phase 19 changes no catalog query, scan or thumbnail path. It adds two tables (schema 12), a job kind, and per-file journal transactions
while an operation runs. Measured 2026-11-28 on the development machine (Windows 11, NVMe SSD, 12 logical CPUs, Defender real-time
protection on, Debug build unless stated).

**File-operation throughput (`FileOperationBenchmarks`, ARCHIVEX_BENCH=1; synthetic files in the test directory):**

| Workload | Result |
|---|---|
| One 512 MiB file: copy with verification (stream + SHA-256, flush, independent re-read, rename, journal) | 2.4 s (≈ 211 MiB/s of source) |
| Same file: cross-volume move (forced: copy, verify, commit, simulated Recycle Bin, catalog) | 2.2 s (≈ 231 MiB/s) |
| 2,000 × 4 KiB files: plan | 191 ms |
| 2,000 × 4 KiB files: copy with verification | 15.1 s (7.5 ms per file) |
| 2,000 same-volume moves (rename by handle, catalog and search updated) | 1.9 s (1.0 ms per file) |

The source of the large file was just written, so its first read may come from the file cache; the verification re-read of the copy is
the uncached part. Small-file cost is dominated by the per-file flush to disk (`FlushFileBuffers`) and the independent re-read; journal
transactions are already grouped (≤ 64 rows per transaction, ADR-145). Before grouping, 10,000 same-volume moves took 64 s; with groups
20–22 s.

**Acceptance batches (ARCHIVEX_STRESS=1, `PreviewEqualsResult*Tests`):** 10,000 synthetic files, plan 1.0 s each; copy with Keep both
82.7 s (10,000 copies, every row as previewed); same-volume move with Skip 21.8 s (9,450 moved, 550 skipped exactly as previewed). The
default suite runs the same check on 1,000 files.

**Regression check (`ViewModelBenchmarks`, 100,000-record synthetic catalog, `main` `a3cb379` and the Phase 19 branch back to back, two
runs each, Debug, p50 ms):**

| Scenario at 100k | `main` run 1 / 2 | Phase 19 run 1 / 2 |
|---|---:|---:|
| Dashboard: full load | 30.8 / 29.5 | 32.1 / 29.0 |
| All Files: first page shown | 5.6 / 5.6 | 6.4 / 4.7 |
| All Files: first page + total count | 4.6 / 4.8 | 4.1 / 3.1 |
| Search (common word): first page shown | 58.2 / 59.6 | 56.4 / 57.3 |
| Back navigation: restore and scroll to row 900 | 11.6 / 12.0 | 13.0 / 12.0 |
| Recovery page load | 2.1 / 1.8 | 2.2 / 2.3 |
| Peak working set (MiB) | 135 / 133 | 136 / 138 |

**Reading:** equal within run-to-run noise. The Phase 19 runs open the schema-11 template, so the schema-12 migration (with its
pre-migration backup) ran first; the Recovery page then lists that backup. Not measured in Phase 19: the 1M-record catalog (its template
was no longer on the machine and was not regenerated), Release-build view-model timings, frame times while scrolling, HDD or network
throughput, a real second physical volume.

## 25. Phase 20 (power tools)

Development machine as in §24 (Windows 11, NVMe, Debug build, Defender on, interactive desktop session, other work possible): numbers
are wall-clock from the acceptance test itself (`Stopwatch` around planning and execution), not a controlled benchmark.

| Workload | Run 1 | Run 2 | Notes |
|---|---|---|---|
| Bulk rename, 10,000 files in one folder, 101 collisions (`ARCHIVEX_STRESS=1`): planning | 1.02 s | 1.05 s | includes candidate loading, related-file lookup in the folder, disk probes of every target, catalog collision query |
| … execution (10,000 rows, 9,899 renames) | 9.18 s | 8.97 s | ≈ 0.9 ms per rename: identity probe, handle rename, group commit of 64 rows with catalog and search reindex |
| Bulk rename, 1,000 files (default suite) | < 2 s total | | |

Compared with Phase 19 same-volume moves (§24: 10,000 in 21.8 s): renames in one folder are cheaper because the destination folder is
the source folder (no per-row folder probe of another source). Undo planning reads the journal in pages of 2,000 rows and probes each
file once; it was not measured separately at 10,000 rows (the undo tests use up to 100 files: well under a second). The Operations page
loads the last 200 operations with two count queries each (bounded; `IX_FileOperationItems_Outcome`). No query of the library list,
search or dashboard changed in Phase 20; the Phase 8 benchmarks were not re-run (no code on those paths changed).
