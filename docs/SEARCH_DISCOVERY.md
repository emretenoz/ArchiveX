# Search and discovery (Phase 12)

Status: implemented on branch `phase-12-advanced-search-discovery` (2026-11-18). Decisions: ADR-086 (query model), ADR-087
(trigram index), ADR-088 (content indexing), ADR-089 (similar files), ADR-090 (batched rebuild, folder counts). Numbers:
`docs/PERFORMANCE.md` §15.

## 1. Where to find it
- **Search box** (unchanged since Phase 4): words are matched as word prefixes in names, extensions, paths, descriptions, tags,
  collections and — when content indexing is on — extracted document text, or as a substring of the name. Never interpreted as
  syntax.
- **Conditions** (filter panel → *Conditions*): the search language below, combined with AND with the search box and the other
  filters. Enter applies at once, Esc clears; while the text is invalid an explanation is shown and the list keeps its previous
  results.
- **Saved searches** are smart collections (ADR-033): *Save as smart collection…* stores the search box text, filters and
  conditions; *Update smart collection* stores the current state; rename and delete (with confirmation) on the Collections page.
  Smart collections have their own icon and refuse manual members (also by drag and drop).
- **Details pane**: *Matched in: name, document text…* with a highlighted excerpt of the selected file's own text; *Find
  similar files*.
- **Settings → Document text search**: the opt-in for content indexing, its status and actions.

## 2. Search language
| Write | Meaning |
|---|---|
| `rapor 2025` | both words (each searches like the search box) |
| `rapor OR fatura`, `rapor VEYA fatura` | either |
| `-taslak`, `NOT taslak`, `DEĞİL taslak` | without |
| `rapor (pdf OR docx)` | grouping; AND binds tighter than OR |
| `"yıllık rapor"` | a value with spaces; `""` inside quotes is a quote |

Keywords count only in capitals (`AND/VE`, `OR/VEYA`, `NOT/DEĞİL`), so `rock or roll` is three words.

| Field (English / Turkish) | Values | Meaning |
|---|---|---|
| `name:` / `ad:` `isim:` | text | the name contains it (case-insensitive by invariant rules: `ı`/`İ` are distinct letters here, AUD-027) |
| `ext:` / `uzantı:` | `pdf`, `.PDF` | the extension equals it |
| `type:` / `tür:` | image/resim, video, audio/ses, document/belge, archive/arşiv, other/diğer | file kind from the extension |
| `path:` / `yol:` | text | a referenced copy's path contains it |
| `size` / `boyut` | `size>10MB`, `size<=500KB`, `size:1MB..2GB` (inclusive), `size:0` | bytes, 1 KB = 1024 B, `1,5GB` accepted |
| `added` / `eklenme` `tarih` | `added:2025`, `added:2025-03`, `added:2025-03-14`, `added>=2025-01-01`, `added<2026`, `added:2025-01..2025-03`, `added:30d` / `30g` | local calendar dates; `>X` = after X, `<=X` = up to the end of X; `Nd` = last N days (stays relative in saved searches) |
| `tag:` / `etiket:` | name | has the tag |
| `collection:` / `koleksiyon:` `in:` | name | member of the collection (a smart collection: matches its filter) |
| `under:` / `altında:` | name | member of the collection or any subcollection |
| `folder:` / `klasör:` `source:` | name or full path | has a copy in the registered folder |
| `storage:` / `depo:` | managed/kasa, referenced/referans, both/ikisi | has that kind of copy |
| `favorite:` / `favori:` | yes/evet, no/hayır | |
| `availability:` / `erişim:` `durum:` | available, missing, offline, inaccessible, unknown, deleted (Turkish equivalents) | combined availability |
| `content:` / `içerik:` | words | extracted document text only (prefix match per word) |
| `description:` / `açıklama:` | words | description only |
| `text:` / `metin:` | words | the same as a plain word |

Limits: 2,000 characters typed, 32 conditions, 8 levels of grouping, 256 characters per value. Unknown field names
(`tga:x`) are reported; a single letter before `:` (a drive, `C:\…`) is ordinary text.

## 3. Semantics (exact)
- Conditions combine with every other filter by AND; trashed items are listed only in Trash.
- Plain words / `text:`: full-text prefix match over all columns **or** name substring — identical to the search box.
- `name:` substring of the upper-invariant name; with the trigram table (ADR-087) for ≥ 3 characters, otherwise a scan of the name
  index — the same rows either way.
- `content:` / `description:`: full-text prefix match restricted to that column (diacritics folded, `ı`→`i`).
- References are stored by id: renaming a tag, collection or folder keeps saved searches working; a deleted one matches nothing
  and is shown as "(deleted)".
- A saved search may include another smart collection (`collection:"Belgeler"`): evaluated in place, at most 4 levels; saving a
  cycle is refused.
- Sort orders: name, date added, size, relevance (bm25; with conditions only, relevance falls back to name order). Keyset paging
  for every sort (stable under inserts).

## 4. Content indexing
- **Off by default.** Turn it on in Settings → Document text search. Everything runs on this PC; no AI, OCR, cloud or network.
- **Supported formats:** `.txt .text .md .markdown .json .csv .tsv .log .xml .yaml .yml .ini .toml .rst .srt .vtt`. Text is decoded
  (BOM, UTF-8, UTF-16, else the Windows code page of the current culture) and never parsed, rendered or executed; markup and
  scripts are just characters. **Not supported:** PDF (no text extractor is available without a new dependency), Office documents,
  images (no OCR), archives.
- **Limits:** 8 MiB per file (larger: skipped as "too large"), the first 200,000 characters, 10 s per file, one file at a time.
  Binary content (NUL bytes, many control characters) is skipped. Whitespace runs are collapsed; control, format (bidi, zero-width)
  and private-use characters are removed.
- **What is read:** the copy previews use — the managed vault copy first, else a referenced copy checked on disk now. Cloud
  placeholders (online-only), links and offline/missing copies are never opened. Files are opened read-only, sharing read/write/
  delete, and must be unchanged after reading; nothing is written to them.
- **When:** after you turn it on, after each folder scan and import, and at start-up (incremental: files whose bytes are unchanged
  are not read again).
- **Where it is stored:** in the library database (`Metadata` rows `content.text`, `content.state`, `content.stamp`) and its
  full-text index; therefore also in database backups made while it is stored.
- **Turning it off** stops extraction within 25 files; already extracted text stays searchable and Settings says so.
  **Remove stored text** (confirmed) turns indexing off and removes all extracted text in batches. Item records and files are never
  deleted or changed. Older backups keep the text they had.
- **Failures** never fail a search: a file that is gone, offline, online-only or locked keeps its last text and is tried again next
  time; job errors carry the item id only.

## 5. Match explanations
For the selected result while a search text or text/content condition is active: the fields where the words were found (name,
extension, path, description, tag, collection, document text) from FTS5 `highlight()` on that item's own index row, plus the name
substring test. The excerpt is cut from that item's stored text (the highlight positions are mapped back to the original letters);
it is neutralized for display (no bidi or invisible characters).

## 6. Similar files (ADR-089)
| Reason | Exactness | How |
|---|---|---|
| Identical content (same SHA-256) | exact | item hash, or a referenced copy's hash still valid for its size and write time |
| Similar name | approximate | full-text name candidates (≤ 300), then character-trigram Jaccard ≥ 0.5 of the folded name without extension and copy markers (`(2)`, `- Copy`, `kopya`) |
| Same type, similar size and date | approximate | same extension, size within 5 % (≥ 1 KiB), added within 7 days |
| In the same folder | related | direct children of a referenced copy's folder |
Each item appears once, under its strongest reason, at most 20 per reason; cancellable; no file is opened. Image/audio
similarity: §6a (Phase 13).

## 6a. Media fields and media similarity (Phase 13, ADR-091/093/095)
- Media conditions (`width`, `height`, `duration`, `fps`, `orientation`, `taken`, `camera`, `artist`, `album`, `genre`, `codec`,
  `location`, `similar`, `burst`, `media`; Turkish names `genişlik`, `yükseklik`, `süre`, `yön`, `çekim`, `kamera`, `sanatçı`,
  `tarz`, `kodek`, `konum`, `benzer`, `seri`, `medya`) read the media-analysis records; an item without a record matches none of
  them except `media:pending`. Full list, units and semantics: `docs/MEDIA_INTELLIGENCE.md` §7. They are stored in smart
  collections like every other condition (new field numbers 15–29; saved searches of Phase 4/12 are unchanged).
- `taken` compares the camera's wall-clock time (no time-zone conversion); `camera`/`artist`/`album`/`genre`/`codec` are
  "contains" tests folded like full-text search (ı/İ, diacritics, case).
- Similar files gains two reasons, checked after identical content: **Looks similar** (approximate; pHash ≤ 10 and dHash ≤ 16 bits,
  candidates from the four pHash band indexes) and **Same burst** (related: same camera, seconds apart). Still no file is opened.

## 7. Index maintenance
- New items, renames, tag/collection changes and content updates write the full-text and trigram rows in the same transaction.
- Upgrading to schema 6 queues the trigram backfill (Background tasks, maintenance priority, batches of 5,000, resumable). Until it
  finishes name search scans (same results).
- *Rebuild search index* (Integrity Center): verified backup, then both tables are recreated and refilled 1,000 items per
  transaction; pausable, resumes after a restart, verified by a full database check. Other changes wait at most one batch.
- The database check reports an unfinished rebuild and a trigram table whose row count differs from the documents.

## 8. Schema 6 (migration 0006, additive)
`ItemNameTrigram` (FTS5 trigram), `IX_FileLocations_SourceItem (source_id, item_id) WHERE kind = 2`, setting
`search.trigram.state`. Smart filter JSON version 2 (`where`). A schema-6 library is refused untouched by older builds (ADR-056).
**Version:** the package version is still `0.1.0-preview` (unchanged since Phase 7); before any package with schema ≥ 5 is
distributed the version must be increased (ADR-058; open since Phase 8, recorded in MILESTONES).

## 9. Known limitations
- `path:` is a substring test over each candidate item's referenced paths (no index): ≈ linear in the catalog size (see §15 of
  PERFORMANCE); combine it with other conditions on large catalogs.
- Name substring matching keeps invariant casing (`ı`/`İ` differ from `I`/`i`, AUD-027); full-text matching folds them.
- 1–2-character name needles scan the name index (a trigram index cannot answer them).
- No PDF/Office text, no OCR, no semantic or natural-language search (Phase 21 or later), no search history.
- The advanced conditions are typed text; there is no visual condition builder.
- Match explanations are computed for the selected item, not for every row.
- Media conditions are not explained in *Matched in* (they are structured facts, not text matches).
