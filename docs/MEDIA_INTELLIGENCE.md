# Media intelligence (Phase 13, non-AI)

Status: implemented on branch `phase-13-media-intelligence` (2026-11-18, merged); completed in Phase 13.2 (2026-11-20). Decisions: ADR-091…098, ADR-104…106
(`docs/DECISIONS.md`). Numbers: `docs/PERFORMANCE.md` §16. Everything here is deterministic local processing: no AI model,
no neural network, no inference API, no network call, no model download (milestone non-goal; dependency review in §11).

## 1. What it does
- **Media analysis** (Settings → *Media analysis*, on by default) reads, for every image, video and audio item: technical facts,
  embedded metadata and — for pictures — two perceptual fingerprints. Results are stored in the catalog (`MediaInfo`, schema 7)
  and used by search, smart collections, the details pane and *Find similar files*.
- It runs as a persistent background job (*Background tasks* → *Media analysis*): after each folder scan or import, at start-up,
  and on request (*Analyse now*, *Analyse all again*). It is incremental: a file whose bytes were analysed before is skipped.
- **Grouping**: pictures that look alike form *similar groups*; pictures from the same camera taken seconds apart form *bursts*.
- **Covers and poster frames**: an audio file's embedded cover becomes its thumbnail, and every video gets a poster frame decoded from the
  stream (Phase 13.2, ADR-104) — also for vault copies (Phase 5 showed shell pictures for referenced files only).

## 2. Supported formats (what this build actually does)
Format detection is by content (ADR-038); the extension only selects which items are candidates (`FileKind` image/video/audio).

| Format | Technical facts | Embedded metadata read by ArchiveX | Fingerprint | Needs |
|---|---|---|---|---|
| JPEG | WIC: size, frames | EXIF (APP1), XMP (APP1), IPTC-IIM (APP13), ICC profile name, bit depth (SOF) | yes | built in |
| PNG | WIC | EXIF (`eXIf`), XMP (`iTXt`, uncompressed), ICC name (`iCCP`), bit depth and alpha (`IHDR`, `tRNS`) | yes | built in |
| GIF | WIC: size, frame count | bit depth (global table) | first frame | built in |
| BMP, ICO | WIC | bit depth (BMP) | yes | built in |
| TIFF (and TIFF-based camera raw) | WIC | EXIF from IFDs in the first 1 MiB | yes | raw decoding needs the Raw Image Extension; raw files were **not tested** |
| WebP | WIC | EXIF, XMP, alpha (`VP8X`) | yes | Web Media Extensions (else *not supported*) |
| HEIF/HEIC/AVIF | WIC | EXIF and XMP items (`iinf`/`iloc`, file offsets or `idat`; Phase 13.2) — read even when the codec is missing | yes | pixels need the HEIF / AV1 extensions (else *not supported*, metadata kept) |
| MP3 | Media Foundation | ID3v2.2/2.3/2.4 (incl. unsynchronisation), ID3v1, cover (APIC) | — | built in |
| WAV | Media Foundation | RIFF `LIST/INFO`, `id3 ` chunk | — | built in |
| FLAC | Media Foundation | STREAMINFO (rate, channels, duration), Vorbis comments, PICTURE | — | built in (Windows 10+) |
| Ogg Vorbis / Opus | Media Foundation if a decoder is installed | identification header, Vorbis comments / OpusTags, duration from the last page | — | container facts always; stream facts need a codec |
| MP4, M4A, MOV, 3GP | Media Foundation | `mvhd` duration and creation time, track rotation and size (`tkhd`), track kinds, iTunes tags (`ilst`), QuickTime keys (make, model, creation date with offset, ISO 6709 location), cover (`covr`) | — | H.264/AAC built in; HEVC, VP9, AV1 need extensions |
| MKV/WebM | Media Foundation | `Info` (duration, title, UTC date), `Tracks` (kinds, codec ids, size, rate, channels), `Tags` (title, artist, album, genre, date, part number; through the `SeekHead` when written after the clusters) — Phase 13.2 | — | per codec |
| WMV/WMA (ASF) | Media Foundation | File Properties (duration minus preroll, creation date), stream kinds, Content Description (title, author), WM/AlbumTitle, WM/AlbumArtist, WM/Genre, WM/Year, WM/TrackNumber, WM/Picture presence — Phase 13.2 | — | built in |
| AVI | Media Foundation | RIFF INFO | — | per codec |

When Windows has no decoder the item is recorded as **Not supported on this PC** with the reason; nothing is guessed and no codec
is downloaded. When the stream cannot be decoded but the container's tags could be read, the item is *Analysed* with the note
"only container facts and tags" (`NoStreamFacts`).

## 3. Recorded facts
Pictures: displayed width/height (orientation applied), EXIF orientation, frame count, bit depth, alpha, colour-profile name,
capture time (+ offset, + sub-seconds), camera make/model, lens, exposure time, f-number, ISO, focal length (+ 35 mm
equivalent), location, title, keywords. Video: duration, displayed size (rotation applied), rotation, frame rate, bit rate,
codecs, audio-track presence, capture time, make/model, location. Audio: duration, sample rate, channels, bit rate, codec,
title, artist, album, genre, track/total, year, cover presence.

- **Missing, unsupported, failed** are distinct: a missing value is `NULL` (never 0 or a guess); the record's state says
  *Analysed*, *Not supported on this PC*, *Damaged*, *Too large* or *Took too long*, with a path-free reason code; an item without
  a record is *Not analysed yet* (`media:pending`).
- **Provenance**: the capture-time source is kept (EXIF original/digitized, XMP, IPTC, video container UTC, QuickTime tag); issues
  are kept as flags (malformed, truncated, limit reached, extension mismatch, no fingerprint, no stream facts).
- **Time semantics**: EXIF times are the camera's wall clock; they are stored and compared as wall-clock values (no time-zone
  conversion), with the offset when the file states one (EXIF 2.31 `OffsetTimeOriginal`, XMP, QuickTime). `mvhd` creation times are
  UTC by specification and labelled so.
- **Never read**: serial numbers, owner/artist names in EXIF, maker notes, descriptions/captions, XMP creator, IPTC by-line.
- **Never written**: ArchiveX does not write metadata into files (milestone non-goal); embedded tags are kept apart from the user's
  description and tags.

## 4. Defensive parsing
Every file is untrusted. Metadata is read by small managed structure walkers (`src/ArchiveX.Preview/Media/Metadata`): every
offset and length is bounds-checked, at most 1 MiB per block and 4,096 entries per file are visited, IFD loops are detected,
impossible counts are refused, text is clipped to 256 characters with control characters removed and a NUL ending the text, XML
is parsed with DTDs prohibited and no resolver. Pixels and streams are decoded only by Windows (WIC, Media Foundation) with the
Phase 5 limits: files over 512 MiB and images declaring over 300 megapixels are refused **before** decoding; fingerprints use a
32×32 downsampled decode; 20 s per file; the file is opened once, read-only with full sharing; if its size or time changed during
the read, nothing is recorded (the item is tried again). Since Phase 13.1 all of this runs inside the restricted decoder worker (ADR-099, docs/MEDIA_WORKER.md); a decoder crash
records the file as damaged ("decoder-crashed") and ends only the worker.

## 5. Perceptual fingerprints and similarity (ADR-093)
- 32×32 luma (oriented, sRGB, transparency over white) → **pHash** (8×8 lowest DCT frequencies vs. their median) and **dHash**
  (9×8 area average, left > right). Pictures with almost no detail (luma standard deviation < 2) get none.
- **Visually similar** = pHash distance ≤ 10 **and** dHash distance ≤ 16 (of 64 bits). Lookup: four 16-bit bands of the pHash are
  indexed; probing each band with the 137 values within distance 2 finds every pair within distance 11 (pigeonhole), then the exact
  rule is applied.
- **Measured** on 120 synthetic 640×480 pictures through the production analyzer (`MediaSimilarityMeasurements`, 2026-11-18):

| Transformation | Detected | Mean / max pHash distance |
|---|---|---|
| resize 50 % | 120/120 (100 %) | 0.2 / 2 |
| resize 25 % | 120/120 (100 %) | 0.3 / 2 |
| recompress JPEG q=0.5 | 120/120 (100 %) | 0.3 / 2 |
| recompress JPEG q=0.2 | 120/120 (100 %) | 0.7 / 4 |
| resize 50 % + q=0.5 | 120/120 (100 %) | 0.3 / 2 |
| centre crop 5 % | 117/120 (97.5 %) | 4.7 / 12 |
| centre crop 10 % | 87/120 (72.5 %) | 9.1 / 18 |
| centre crop 20 % | 5/120 (4.2 %) | 17.8 / 30 |
| **unrelated pairs** | **0 / 7,140 false positives** | minimum distance 14 |

  The set is synthetic (gradients and shapes); real libraries contain more near-alike unrelated pictures (dark frames, document
  scans, screenshots), so false positives there are possible. Crops beyond ~10 % are usually not found. Mirroring and rotation by
  other than EXIF orientation are not detected.
- **Labels**: *Identical content (same SHA-256)* stays the only exact result. *Looks similar* is approximate and shows the
  fingerprint likeness in %; *Same burst* is related only. Existing duplicate detection (ADR-049) is unchanged.

## 6. Grouping (ADR-095)
- Similar groups are connected components of the similarity rule (transitive: A~B and B~C put A and C in one group).
- Bursts: same camera key (make + model), camera-clock capture times chained with gaps ≤ 2 s (sub-seconds used when present).
- Recomputed at the end of every analysis job from stored values; only changed rows are written. Group values are row numbers with
  no meaning beyond "same group".

## 7. Search, smart collections, details
Fields (English / Turkish): `width`/`genişlik`, `height`/`yükseklik` (`>=1920`, `1000..2000`, `px` allowed), `duration`/`süre`
(`90`, `90s`, `5m`/`5dk`, `2h`/`2sa`, `1:30`, ranges), `fps`, `orientation`/`yön` (`landscape`/`yatay`, `portrait`/`dikey`,
`square`/`kare`), `taken`/`çekim` (dates as for `added`, but wall-clock; `taken:30d`), `camera`/`kamera`, `artist`/`sanatçı`,
`album`, `genre`/`tarz`, `codec`/`kodek` (contains; Turkish letters and diacritics folded), `location`/`konum` (yes/no only),
`similar`/`benzer`, `burst`/`seri`, `media`/`medya` (`analyzed`, `unsupported`, `damaged`, `toolarge`, `timedout`, `pending`).
They combine with every Phase 12 operator and are stored in smart collections (no format change: new field numbers only).
An item without a record matches none of them except `media:pending`. The details pane lists the stored facts, says whether they
describe the current bytes, and shows coordinates only when stored.

## 8. Privacy (ADR-094)
- Everything stays in the local catalog. Nothing is uploaded; there is no network code.
- **Coordinates are not stored by default**: only "has a location" is recorded. *Store GPS coordinates* (off by default) stores
  them for later analyses; turning it off removes every stored coordinate immediately.
- Logs and job errors contain item ids and reason codes only; diagnostic reports (redacted and detailed) never read `MediaInfo`
  (tested). Database backups contain `MediaInfo` while it is stored (documented in PRIVACY and BACKUP_RECOVERY).
- *Remove media records* (confirmed) turns analysis off and deletes all records in batches; files, descriptions, tags and
  collections are untouched. Reference folders stay read-only (analysis only reads).

## 9. Background job (JobKind 10)
Candidates in id order, pages of 48 files analysed with bounded parallelism (¼ of the logical CPUs, 1–3), results saved before
the checkpoint (after a crash a few files are read again, none skipped). Pausable, resumes after restart, cancelled within one page,
stops when analysis is turned off. Offline, missing, cloud-only and linked copies are skipped (never opened) and tried again later;
a file replaced during the read is skipped. Timeouts are recorded per file. A full drive fails the save like any catalog write
(ADR-077): the job fails with "disk full" (not retried on its own), nothing of the failed page is saved, and *Retry* after freeing space continues from the checkpoint (`MediaAnalysisFailureTests`).

## 10. Database (schema 7, ADR-091)
Migration 0007 adds `MediaInfo` (one row per item, `ON DELETE CASCADE`, CHECK constraints on ranges), 11 partial indexes (state,
width, height, duration, capture time, four pHash bands, both group columns) and two settings (`media.analysis.enabled` = 1,
`media.location.store` = 0; existing values are kept). Additive; tested from every schema 1–6; a schema-7 library is refused
untouched by schema-6 builds (ADR-056). Phase 5 `media.*` facts in `Metadata` are unchanged. **Version:** the package version is
still `0.1.0-preview`; schema 7 makes the open ADR-058 version bump more pressing before any distribution.

## 11. Dependencies
No package was added. Readers are ArchiveX code; decoding uses Windows components already used since Phase 5 (WIC, Media
Foundation). No AI component, model file or inference dependency exists (checked: `Directory.Packages.props` unchanged).

## 12. Known limitations
- Decoder isolation: done in Phase 13.1 (ADR-099); the worker can still read the user's files (no AppContainer, ADR-101).
- Poster frames: one frame (10 % in, or the middle when that is dark); no scene analysis. Videos whose codec Windows lacks get none.
- Compressed PNG XMP (`zTXt`, compressed `iTXt`) and XMP sidecar files are not read; Matroska attachments (cover art) and chapters are not read.
- Duration/size badges (Phase 13.2, ADR-105) come from stored analysis: rows loaded before an analysis finished show theirs after the next refresh.
- No map display; locations are a stored flag (and optional coordinates) only.
- Visual similarity is pHash/dHash only: mirrored, rotated or heavily cropped copies are not matched. When more than 256 pictures
  share a fingerprint band value (for example many near-black frames), grouping compares a new picture with the 256 newest of them
  only, so some similar pairs in such crowds can be missed; "Find similar files" reads at most 1,000 candidates per band.
- Measurements are on synthetic files; real-library behaviour (especially false positives) may differ. The Phase 13.2 container readers
  were tested with containers built by the tests and with videos written by the Windows encoders (MP4, WMV); files from real phones and
  cameras (HEIC, MKV, rotated MP4) were not available and were not tested (no personal files are used).
