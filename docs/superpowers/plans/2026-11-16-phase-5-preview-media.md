# Phase 5 — Preview & Media: implementation plan

Date: 2026-11-16 · Branch: `phase-5-preview-media` (from `main` @ `bf628e9`; Phase 4 was already on `main`).
Baseline: clean build (0 warnings, 0 errors), 286 tests passing.

## Key technical decisions (recorded as ADR-036…ADR-043 when implemented)

1. **Native Windows decoders, no new NuGet dependency.** `ArchiveX.Preview` retargets to
   `net10.0-windows10.0.19041.0` (same as the app) to use WinRT APIs from the Windows SDK projection:
   - images: `Windows.Graphics.Imaging.BitmapDecoder` (WIC) — scaled decode via `BitmapTransform`, EXIF orientation;
   - PDF: `Windows.Data.Pdf` (read-only renderer, no JavaScript/forms/active content; ships with Windows, no license issue);
   - audio/video: shell property system via `Windows.Storage.StorageFile` (duration, dimensions, codec, frame rate,
     channels) and shell thumbnails for video frames.
   Ports stay platform-neutral in `ArchiveX.Application` (`net10.0`).
2. **No process sandbox in Phase 5.** Decoders run in-process. Mitigations: signature-based type detection, size
   and pixel limits checked from headers before decoding, bounded decode sizes, timeouts, cancellation, read-only
   opens. Documented honestly; the "sandboxed" claim in ARCHITECTURE.md is corrected.
3. **Type detection by content signature** (`IFileTypeDetector`), extension only as a tie-breaker (text dialects).
4. **Thumbnail cache on disk only** (`<root>\cache\thumbnails`), outside the vault, keyed by content identity
   (managed: blob hash; referenced: path key + size + last write) + variant + generator version. Self-validating
   entry files (header + SHA-256 of payload), atomic temp→rename writes, LRU eviction by size limit (setting),
   negative entries for failures, cleanup confined to the cache directory. No SQLite rows for thumbnails.
5. **No migration.** Extracted media facts (dimensions, duration, pages…) are recorded in the existing `Metadata`
   key/value table under `media.*` keys with a source stamp, so the details pane can show them (marked as recorded,
   with date) while a file is offline. `content.text` is not written (full-text extraction needs the Phase 6 job engine).
6. **Cloud placeholders are never hydrated implicitly.** Thumbnails skip online-only files; a full preview asks first.
7. **Opening externally** requires a click; managed blobs are opened through a read-only temporary copy (blobs have
   no extension and must never be handed to another program for writing).

## Work order

1. Ports (`Application/Preview`): source, file type, providers, sessions, thumbnails, cache, metadata store.
2. `FileTypeDetector` + `PreviewSourceResolver` (best available location; managed first).
3. Thumbnail cache + thumbnail service (dedupe, bounded workers, cancellation, freshness).
4. Providers: image, text (encoding detection, chunked loading, syntax tokenizer), PDF (pages, zoom, password),
   media metadata, fallback.
5. `IItemMetadataStore` (Infrastructure, `Metadata` table).
6. UI: list thumbnails, richer details pane, in-page preview overlay (image/PDF/text/media/unsupported),
   settings (cache size, clear cache), en-US + tr-TR strings.
7. Tests: new `ArchiveX.Preview.Tests` (Windows TFM) with synthetic fixtures (generated JPEG/PNG/GIF/BMP/WebP,
   hand-built PDFs incl. RC4-encrypted, WAV, text in several encodings, large files).
8. Real-app verification with an isolated data dir, measurements, docs, commit (no push).
