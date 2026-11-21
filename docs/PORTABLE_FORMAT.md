# ArchiveX portable metadata format (`.axmeta`)

Status: Phase 16 (2026-11-21). Format version **1**. Decisions: ADR-120 (format), ADR-121 (sync model), ADR-122 (export scope and
privacy), ADR-123 (import), ADR-127 (version domains). Implementation: `ArchiveX.Application.Sync` (`PortablePackageWriter`,
`PortablePackageReader`, `PortablePackageValidator`, `PortableJson`). Related: [DEVICE_SYNC.md](DEVICE_SYNC.md).

A package carries **catalog metadata only**: names, descriptions, favorites, tags, collections, saved searches, optional media facts and
extracted text, folder-relative locations and the information needed to merge it safely. It never contains file contents. It is not a copy
of the SQLite database: a database copy would carry local paths, jobs, caches, histories and the schema of one build, and could not be
merged.

## 1. Container

A ZIP archive with exactly two entries (anything else is refused):

| Entry | Content |
|---|---|
| `records.jsonl` | One JSON object per line (`\n`), UTF-8, streamed by the writer and the reader (never held in memory as a whole). |
| `manifest.json` | Written last. Version, origin, sequence, counts, categories and the integrity values of `records.jsonl`. |

The writer creates `.<name>.<random>.partial` next to the destination, reads it back completely (structure, references, counts,
SHA-256) and only then renames it into place. A failed or cancelled export leaves no file behind.

## 2. Manifest

```json
{
  "format": "archivex-metadata",
  "formatVersion": 1,
  "minReaderVersion": 1,
  "packageId": "…uuid…",
  "createdUtc": 1795279169188,
  "origin": { "deviceId": "…uuid…", "label": "Office PC" },
  "sequence": 7,
  "catalogSchema": 10,
  "app": "0.1.0.0",
  "partial": false,
  "categories": ["descriptions", "favorites", "tags", "collections", "smartCollections", "locations", "tombstones"],
  "counts": { "tags": 50, "collections": 30, "sources": 1, "items": 99494, "tombstones": 0 },
  "records": { "entry": "records.jsonl", "sha256": "…64 hex…", "bytes": 4123456, "lines": 99575 }
}
```

* `origin.deviceId` / `label`: the exporting installation (ADR-119). `sequence`: strictly increasing per device (persisted in the device
  folder before it is used); used to recognise an older package from the same device.
* `partial`: true when a filter, a selection or an exclusion limited the export. **Absence from a partial package is never read as
  deletion**, and set fields (tags, collections) are compared only over the tags and collections the package defines.
* `categories`: which optional fields are present. A field whose category is absent is not compared and not changed on import.

## 3. Records

Order is fixed: all `tag`, then `col` (parents before children), `src`, `item` (ascending id), `tomb` (ascending kind+id). The order lets the
reader detect duplicates of items and tombstones without keeping their ids, and lets the importer build the tag/collection universe before
the first item.

| `t` | Fields | Notes |
|---|---|---|
| `tag` | `id`, `name`, `color?`, `base?` | Name rules as in the catalog (1–100 characters, no bidi/control characters); color `#RRGGBB`. |
| `col` | `id`, `parent?`, `name`, `desc?`, `smart`, `filter?`, `base?` | `filter` = the Phase 12 stored-filter JSON of a smart collection (data, parsed by the strict filter reader; never code). |
| `src` | `id`, `name`, `root?` | A registered folder of the exporting device. `root` only with the *folder paths* category. |
| `item` | `id`, `name`, `desc?`, `fav?`, `size`, `sha256?`, `added`, `tags[]`, `cols[]`, `loc[]`, `media?`, `content?`, `aka[]`, `base?` | `loc` = `{src, rel, size, write?}` with a **folder-relative** path (no root, drive, `..`, `.`, `:` or `/`). `aka` = ids other devices use for the same item. |
| `tomb` | `kind` (`item`/`tag`/`col`), `id`, `deleted`, `hash?` | A permanent deletion; `hash` identifies the deleted tag/collection definition. |

`base` (sync base of the exporting device, ADR-121): `{o: origin, s: sequence, seen: {device: sequence}, name?, desc?, fav?, tags?, cols?}`
— hashes for scalars, id lists for sets. Hashes are the first 128 bits of SHA-256 over a type-prefixed UTF-8 encoding (`SyncHash`); they say
"same value or not" and nothing else.

`media` (only with the *media* category): category, format, width, height, duration, capture time and offset, camera make/model, lens,
title, artist, album, genre, year; `lat`/`lon`/`alt` only with *photo locations*. `content` (only with *extracted text*): at most 1 MiB.

## 4. Limits

Manifest ≤ 1 MiB; one record ≤ 4 MiB; records ≤ 32 GiB and ≤ 50,000,000 lines; ≤ 500,000 tags, collections or folders; lists ≤ 10,000
entries; texts ≤ 10,000 characters (names 1,024; content 1 MiB); JSON depth ≤ 16. The declared and the actual sizes are both checked
(a ZIP entry that claims a small size and inflates beyond it is stopped).

## 5. Validation before anything changes

`PortablePackageReader.Open` checks the container and the manifest (version first). `PortablePackageValidator.Validate` then reads every
record once: types and required fields, value rules, order, duplicate ids, references (every tag, collection, parent and folder an item or
collection names is defined in the package, collection memberships only to manual collections), counts, byte and line totals and the
SHA-256. Any problem raises `PortablePackageException` with a `PackageProblem` and **nothing is written** (the private copy is deleted, no
import row is created).

| Situation | Behaviour (tested in `PortableMetadataTests`) |
|---|---|
| Same version | Read normally. |
| Older supported version | Read normally (version 1 is the first; future readers keep reading 1). |
| Newer version, `minReaderVersion` ≤ 1 | Read; unknown fields and unknown record kinds are skipped; the review says so. |
| Newer version, `minReaderVersion` > 1 | Refused untouched: *needs a newer ArchiveX*. |
| Missing mandatory field, wrong JSON type | Refused (`MissingField`, `InvalidField`). |
| Unknown optional field (same version) | Ignored. |
| Unknown record kind (same version) | Refused (`InvalidField`). |
| Corrupt or truncated ZIP, changed bytes | Refused (`NotAPackage`, `Truncated`, `Corrupt`, `IntegrityMismatch`). |
| Invalid reference, duplicate id, wrong order | Refused (`InvalidReference`, `DuplicateId`, `WrongOrder`). |
| Unsafe relative path (`..\..\x`, `C:\x`) | Refused (`InvalidField`). |
| A package of this very device (or a previous identity of it) | Refused (`OwnPackage`): either its own export or a copied data folder. |

## 6. Integrity is not authentication

The SHA-256 in the manifest proves that the records are complete and unchanged **since the manifest was written**; anyone who can write a
package can also write a matching manifest. A file package therefore carries no proof of who made it, and the import review shows the
origin as *claimed*. Over the LAN, the receiving device additionally requires that the package's `origin.deviceId` is the authenticated,
paired sender (DEVICE_SYNC.md §5). No package content is ever executed: smart filters are parsed into the Phase 12 query model and
validated; names go through the same rules as user input.

## 7. Compatibility guarantees

* A build that writes format *N* reads every format ≤ *N*.
* New optional fields and record kinds raise `formatVersion` but not `minReaderVersion`; older readers skip them.
* A change older readers would misinterpret raises `minReaderVersion`; older readers refuse such packages untouched.
* The portable format version is independent of the catalog schema (10 in Phase 16), the LAN protocol version (1) and the transfer
  checkpoint format (1) — ADR-127.
