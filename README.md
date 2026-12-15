# ArchiveX

**A local-first archive and digital asset manager for Windows.** ArchiveX keeps one searchable catalog of your files —
whether you copy them into its verified vault or leave them where they are — and never sends anything to the cloud.

Windows 10 (2004) / Windows 11 · x64 · C# / .NET 10 · WinUI 3 · SQLite

> **Version 1.1.1.** Roadmap Phases 0–20 and the Check #2 audit fixes are in `main`. The package is signed with a
> **development certificate**, so Windows asks you to trust that certificate once before installing (see
> [Install](#install)). LAN transfer between devices is hidden in 1.0 and comes in a later version. There is no automatic
> update channel. Keep copies of anything important elsewhere.

<p align="center">
  <img src="docs/images/phase-13-library-media.png" alt="ArchiveX library with the details pane showing media facts of a synthetic photo" width="860">
</p>

## Contents
[Key features](#key-features) · [Screenshots](#screenshots) · [Requirements](#requirements) · [Install](#install) · [Getting started](#getting-started) ·
[How ArchiveX works](#how-archivex-works) · [Privacy and security](#privacy-and-security) · [Development status](#development-status) ·
[Testing](#testing) · [Architecture](#architecture) · [Documentation](#documentation) · [Known limitations](#known-limitations) ·
[License](#license)

## Key features
Everything listed here is implemented and covered by automated tests. Planned work is listed under
[Development status](#development-status).

**Two kinds of storage, one catalog**
- **Managed vault** — imported files are copied into a content-addressed store, verified with SHA-256 and staged so an
  interrupted import never leaves a half-written file.
- **Referenced folders** — existing folders are indexed in place and **only read**; ArchiveX changes files there only through an
  operation you previewed and approved (copy, move, duplicate clean-up, and — with power tools on — rename and undo), and never
  deletes one permanently.
- Availability tracking (offline drives, missing files, cloud placeholders that are never downloaded without your consent).
- **Several storage locations (Phase 15)** — referenced folders on internal and external disks, USB drives and memory cards, and
  Windows network shares (UNC paths or mapped drives). Each folder has a recorded identity (volume serial + folder ID): an unplugged
  drive or silent share makes its files *offline*, never deleted; a drive that comes back — also under another drive letter — is
  recognised and reconciled; a different device at the old letter is never scanned. Scans can be paused and survive disconnects;
  renamed-and-moved files keep their tags on NTFS. See [docs/MULTI_STORAGE.md](docs/MULTI_STORAGE.md).
- **Automation (Phase 14)** — rules that tag items, put them in collections or mark favourites, written in the advanced search
  language; dry runs that show exactly what would change; run history with undo that never overwrites your later changes; optional
  runs after imports and folder scans; scheduled scans and optional folder watching while ArchiveX is open. Rules only change catalog
  metadata — never files. See [docs/AUTOMATION_ENGINE.md](docs/AUTOMATION_ENGINE.md).
- **Device sync and portability (Phase 16)** — export catalog metadata (names, descriptions, favourites, tags, collections, saved
  searches; private categories only when you choose them) to an `.axmeta` file and import it on another PC with a full review: every
  change and conflict is shown, nothing is decided by timestamps, and nothing changes until you resolve the conflicts and apply.
  Optional LAN transfer (hidden in 1.0, comes in a later version; off by default, nothing listens until you start receiving): devices pair with a six-digit code shown on both
  screens, connections are TLS-encrypted with pinned keys, and files are copied only after both users approve, verified with SHA-256,
  resumable and never overwriting anything. See [docs/DEVICE_SYNC.md](docs/DEVICE_SYNC.md).
- **Plugins (Phase 17)** — install plugin packages (`.axplugin`) from a local file; installing runs nothing, and a plugin stays
  disabled until you enable it with the permissions you choose (each explained in plain words). Two extension points: *metadata
  classifiers* (labels stored separately from your tags; a run replaces earlier labels only if it completes) and *metadata exporters*
  (a file you choose, written by ArchiveX). Every plugin runs in its own restricted Windows process (an AppContainer with no network
  access and no access to your files, the catalog or the vault); crashes and hangs end that process, not ArchiveX. Publishers are
  **not verified** (packages are unsigned). No marketplace, no downloads, no automatic updates. Two example plugins and an SDK guide:
  [docs/PLUGIN_SDK.md](docs/PLUGIN_SDK.md), security model: [docs/PLUGIN_SECURITY.md](docs/PLUGIN_SECURITY.md).

**Organize and find**
- Tags, nested collections, favourites, descriptions, trash with restore.
- Fast search over names, paths, tags, collections and descriptions (SQLite FTS5 plus a trigram index for "name contains").
- An advanced search language in English and Turkish: `type:image width>=3000 taken:2024 -tag:taslak`, `(rapor OR fatura) size>1MB`,
  `duration:1m..5m artist:"…"` — AND / OR / NOT, grouping, ranges.
- **Saved searches** as smart collections, and "similar files" with clearly labelled reasons.
- Optional, off-by-default **content indexing** of plain-text documents (local only, bounded, removable).

**Previews and media**
- Previews and thumbnails for images (JPEG, PNG, GIF, BMP, TIFF, ICO; WebP/HEIF with the Windows codecs), PDF, audio/video
  facts and playback, and text/source code — decoded with components that ship with Windows.
- **Media intelligence (Phase 13, no AI)**: technical facts, EXIF/XMP/IPTC and audio tags, capture time, camera and lens,
  visual fingerprints (pHash/dHash), "looks similar" and burst groups, media search fields, embedded album covers and video poster
  frames as thumbnails (vault copies included), duration/size badges on list and grid rows, MKV/WebM, WMV/WMA and HEIF metadata —
  all computed locally. See [docs/MEDIA_INTELLIGENCE.md](docs/MEDIA_INTELLIGENCE.md).

**Reliability**
- A persistent background job engine (scans, imports, verification, duplicate analysis, indexing, media analysis) with
  progress, pause/resume, cancellation and recovery after a crash or restart.
- Exact duplicate detection by SHA-256, vault verification, an Integrity Center and activity history.
- Verified catalog backups, staged restore with journaling, damaged-database detection, disk-full handling.
- Redacted diagnostic reports that you export yourself.

**File operations and power tools (Phases 19–20)**
- Copy, move and duplicate clean-up through a stored, previewed and approved plan with a per-file journal: SHA-256 verified copies,
  originals only ever to the Windows Recycle Bin, resume or roll back after a crash. See [docs/FILE_OPERATIONS.md](docs/FILE_OPERATIONS.md).
- **Power tools** (off by default, Settings → Power tools): bulk rename with naming templates (`{name}`, `{n:3}`, `{taken:yyyy-MM-dd}`,
  `{folder}` …), find/replace and letter case, RAW + JPEG pairs and sidecars kept together, every collision found before anything
  changes; undo and redo of renames and same-drive moves while the files are unchanged (each a previewed operation); reusable presets
  with strictly validated import/export. Operations without a reversal path say so and need an explicit acknowledgement.

**Desktop experience**
- WinUI 3 interface in English and Turkish, light and dark themes, virtualized list and grid views for large libraries,
  keyboard shortcuts, multi-selection and batch actions, drag and drop into the library and onto collections.
- **Accessibility (Phase 18)** — every page works with the keyboard alone; controls, list rows and dialogs have meaningful
  screen-reader names in both languages; search results and status messages are announced; focus stays where you are after dialogs,
  file pickers and shortcuts; Windows high-contrast themes, larger text and reduced animation are followed. Verification status:
  [docs/ACCESSIBILITY.md](docs/ACCESSIBILITY.md).

## Screenshots
All screenshots show synthetic test data in an isolated data folder.

| Library and media details (Phase 13) | Media analysis settings (Phase 13) |
|---|---|
| <img src="docs/images/phase-13-library-media.png" alt="Library list with media facts in the details pane" width="420"> | <img src="docs/images/phase-13-media-settings.png" alt="Settings section for media analysis and location storage" width="420"> |

| Advanced search conditions (Phase 12, Turkish UI) | UI overhaul before/after (Phase 11) |
|---|---|
| <img src="docs/images/phase-12-conditions-tr.png" alt="Advanced search conditions in the Turkish interface" width="420"> | <img src="docs/images/phase-11-before-after.png" alt="Library page before and after the Phase 11 redesign" width="420"> |

## Requirements
| | |
|---|---|
| Operating system | Windows 11 x64 (developed and tested); Windows 10 x64 version 2004 (build 19041) or later is the minimum target but not yet tested |
| .NET SDK | 10.0.400 or a later 10.0 feature band (pinned in [`global.json`](global.json)) |
| Windows App SDK | 2.6.4, restored from NuGet and **self-contained** in the app — no separate runtime install |
| Visual Studio | not required (the Windows SDK build tools come from NuGet) |
| First build | internet access for the NuGet restore; afterwards everything works offline |
| Optional codecs | WebP, HEIF/HEIC, AVIF, HEVC, VP9 and some Ogg decoding need the corresponding Microsoft Store extensions; without them those files are reported as "not supported on this PC". ArchiveX never downloads codecs |
| Packaging (optional) | Windows PowerShell 5.1 and `git` for the release script ([docs/PACKAGING.md](docs/PACKAGING.md)) |

## Install
1. Download the `.msix` package and `ArchiveX-Development.cer` from the release on the
   [Releases](https://github.com/emretenoz/ArchiveX/releases) page.
2. Trust the development certificate once per PC, in PowerShell **run as administrator**:
   ```powershell
   Import-Certificate -FilePath ".\ArchiveX-Development.cer" -CertStoreLocation Cert:\LocalMachine\TrustedPeople
   ```
   This lets Windows install packages signed with this certificate on your PC. Only do it if you trust the source.
3. Double-click `ArchiveX_1.1.1.0_x64_dev-signed.msix`, or run `Add-AppxPackage -Path ".\ArchiveX_1.1.1.0_x64_dev-signed.msix"`.
4. Start **ArchiveX** from the Start menu.

Upgrading, uninstalling and the data ArchiveX keeps: [docs/INSTALLATION.md](docs/INSTALLATION.md).

## Getting started
To build from source, clone and build:
```powershell
git clone https://github.com/emretenoz/ArchiveX.git
cd ArchiveX
dotnet build ArchiveX.sln
```

Run with an **isolated data folder** (recommended while developing — your real `%LOCALAPPDATA%\ArchiveX` is never touched):
```powershell
$env:ARCHIVEX_DATA_DIR = "$env:TEMP\ArchiveX.Dev"; & "src\ArchiveX.App\bin\x64\Debug\net10.0-windows10.0.19041.0\win-x64\ArchiveX.exe"
```

Without `ARCHIVEX_DATA_DIR` the app keeps its data in `%LOCALAPPDATA%\ArchiveX`. Each data folder can be open in one
ArchiveX process at a time. More build options, the MSIX package and the release pipeline: [docs/BUILD.md](docs/BUILD.md),
[docs/PACKAGING.md](docs/PACKAGING.md), [docs/INSTALLATION.md](docs/INSTALLATION.md).

## How ArchiveX works
- **Catalog.** Every file is a *library item* with its own id, name, description, tags and collections, plus one or more
  *locations*: a vault blob (`blob:<sha256>`) and/or referenced paths. The catalog is a SQLite database
  (`<data>\library\archivex.db`, WAL mode) with versioned, additive migrations; a newer catalog is never opened by an older build.
- **Managed vault vs. referenced folders.** Importing copies bytes into the vault through a staging area and records the hash;
  the vault is the only place ArchiveX writes file contents. Referenced folders are scanned (incrementally) and read; changes on
  disk are detected by size and time (and, on NTFS, file IDs). Each folder's storage is checked with bounded waits (5–15 s by
  storage type) and watched while ArchiveX runs; nothing is scanned unless the storage is the registered one.
- **Search and discovery.** Names, paths, tags, collections and descriptions are indexed with FTS5; structured conditions compile
  to parameterized SQL; saved searches store the condition tree. Similar-file discovery uses recorded facts only (hashes, names,
  sizes, folders, picture fingerprints) and never opens a file.
- **Optional content extraction.** When you turn it on, plain-text files are read (bounded, read-only) and their text is indexed.
- **Media metadata.** A background job reads technical facts, embedded metadata and fingerprints of image, video and audio files
  with bounded parsers and the Windows decoders, and stores them in the catalog for search and grouping. GPS coordinates are
  stored only if you opt in.
- **Backups.** Catalog backups contain the database only (names, paths, tags, facts, extracted text and media records while they
  are stored) — **not your files**. Back up your vault and folders with your usual backup tool. Details:
  [docs/BACKUP_RECOVERY.md](docs/BACKUP_RECOVERY.md).

## Privacy and security
- **Local-first and offline.** No account, telemetry, analytics, crash upload or cloud processing. Nothing leaves your computer
  unless you export a diagnostic report or a metadata package, copy files yourself, or use the opt-in LAN transfer (Phase 16, hidden
  in 1.0: off by default; while off ArchiveX opens no network port; only paired devices, TLS-encrypted, every file transfer approved on both sides).
  Details: [docs/PRIVACY.md](docs/PRIVACY.md), [docs/SECURITY.md](docs/SECURITY.md) Â§18.
- **Read-only reference folders.** Referenced files are never modified, moved or deleted. Previews and analysis open files
  read-only with sharing, and cloud placeholders are never downloaded without your explicit consent.
- **Network shares.** ArchiveX uses Windows file access only: it never asks for or stores share passwords, never maps or connects a
  share, and only checks shares you registered.
- **Your choices.** Content indexing is off by default. Media analysis is on by default but can be turned off and its records
  removed; storing GPS coordinates is a separate opt-in (off by default). Logs, job errors and diagnostic reports never contain
  document text or embedded media metadata.
- **Defensive handling of untrusted files.** Content-based type detection, size and pixel limits checked before decoding,
  downsampled decoding, timeouts, bounded metadata parsers, no execution of embedded content, path validation and link
  handling for ArchiveX's own folders, launch checks before "open with". Images, audio/video and PDF are decoded in a separate restricted helper process
  (`ArchiveX.MediaWorker.exe`: low integrity, job object, no child processes, read-only file handles, bounded protocol); a codec
  crash or hang ends that helper, not ArchiveX ([docs/MEDIA_WORKER.md](docs/MEDIA_WORKER.md)). Playback you start yourself still
  runs inside ArchiveX.
- **Plugins.** None is installed or downloaded by ArchiveX. An enabled plugin receives only basic metadata of the items you run it on
  (name, type, size, dates, favourite; tag names only if you allow it) — never file contents, paths, descriptions or locations — and
  runs in an AppContainer without network or file access. This is operating-system isolation with documented limits (it can read what
  any AppContainer may read, such as system folders; DNS resolution was not separately verified), not a guarantee against every attack:
  install plugins only from sources you trust. Details: [docs/PLUGIN_SECURITY.md](docs/PLUGIN_SECURITY.md).
- ArchiveX has **not** been through an external security certification. Threat model and residual risks:
  [docs/SECURITY.md](docs/SECURITY.md); data handling: [docs/PRIVACY.md](docs/PRIVACY.md).

## Development status
Development follows a phased roadmap ([docs/MILESTONES.md](docs/MILESTONES.md)); progress and verification evidence are logged
in [docs/PROGRESS.md](docs/PROGRESS.md).

| Phases | Area | Status |
|---|---|---|
| 0–8 | Foundation, shell, catalog, hybrid storage, search and organization, previews, reliability, MSIX packaging, performance | done |
| 9–12 | Security and privacy, recovery 2.0, UI/UX overhaul, advanced search and discovery | done (merged into `main`) |
| 13, 13.1 | Media intelligence (non-AI), decoder isolation (restricted worker process) | done (merged into `main`) |
| 13.2 | Media completion: video poster frames for vault copies, duration/size badges, MKV/WebM, WMV/WMA and HEIF metadata | done (merged into `main`) |
| 15 | Multi-storage: removable drives, network shares, storage identity, offline/reconnect, drive-letter changes, pausable scans | done, partially complete (merged into `main`; built before Phase 14 by decision) |
| 14 | Automation: rules (metadata only), dry runs, undo, import/scan triggers, scheduled scans, folder watching | done (merged into `main`, CI passed; built after Phase 15) |
| 16 | Device sync and portability: portable metadata format, export/import with conflict review, opt-in LAN pairing and verified, resumable file transfers | partially complete (merged into `main`, CI passed); LAN transfer is hidden in 1.0 until the two-device test is done |
| 17 | Plugins: versioned SDK, manifest and package validation, AppContainer plugin host, permissions, lifecycle, two extension points, two example plugins | done (merged into `main`, CI passed) |
| 18 | Accessibility and localization: keyboard and focus, screen-reader names and announcements, high contrast, text and display scaling, reduced motion, en/tr review, pseudo-localization, upgrade-safe language preference | partially complete (merged into `main`, CI passed): 200 % display scaling verified only at 175 % (test display limit) |
| 19 | Advanced file operations: planned and previewed copy, move (rename or copy → SHA-256 verify → Recycle Bin) and duplicate clean-up, per-file journal with resume and roll-back, comparison, background hashing | partially complete (merged into `main`, no CI run for the merge): manual check with removable storage outstanding |
| 20 | Power tools: bulk rename with templates and related files, undo/redo command model, validated presets with import/export, multi-step workflows, workspaces, cross-collection operations, off-by-default switch | done (merged into `main`, CI passed) |
| Check #2 | Independent final audit and release readiness | audit done and fixes merged into `main`; manual checks on Windows outstanding |
| 21 | Local AI features | planned, after Check #2 only |

Version 1.1.0 adds folder exclusions (a whole drive can be registered); 1.0.0 was the first stable release. LAN transfer returns after the two-device test.

## Testing
```powershell
dotnet test --solution ArchiveX.sln
```
For 1.0.0 the suite had 2,695 tests (0 failed, 46 skipped in the last CI run before release; see [docs/PROGRESS.md](docs/PROGRESS.md) for the
record of each run). Some tests are environment-specific and skip themselves (for example symbolic
links need Developer Mode, WebP/HEIF need the optional codecs). Benchmarks and stress tests are opt-in:
```powershell
$env:ARCHIVEX_BENCH = "1"; dotnet test --project tests\ArchiveX.Integration.Tests\ArchiveX.Integration.Tests.csproj -- --filter-class "*MediaBenchmarks"
```
Methodology and results: [docs/PERFORMANCE.md](docs/PERFORMANCE.md). Full release validation (clean Release build with warnings
as errors, all tests, MSIX build and checks): `scripts\release\Build-ArchiveXRelease.ps1` ([docs/RELEASE.md](docs/RELEASE.md)).

## Architecture
```
src/ArchiveX.Domain          entities, value objects, search expression model (no dependencies)
src/ArchiveX.Application     use cases and ports: catalog, jobs, search, media analysis, recovery, diagnostics
src/ArchiveX.Infrastructure  SQLite catalog, migrations, settings, logging, job store, backups
src/ArchiveX.Storage         managed vault, hashing, staged import, verification
src/ArchiveX.Indexing        referenced-folder scanning (native listing with file IDs, checkpoints)
src/ArchiveX.Preview         type detection, previews, thumbnails, content and media analysis (Windows decoders)
src/ArchiveX.MediaWorker    restricted decoder worker process (WIC, Media Foundation, PDF run here)
src/ArchiveX.Presentation    view models (no WinUI), tested against real services
src/ArchiveX.App             WinUI 3 app, composition root, views
```
Layer rules are enforced by tests. Details: [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md); decisions: [docs/DECISIONS.md](docs/DECISIONS.md).

## Documentation
| Topic | Document |
|---|---|
| Roadmap and acceptance criteria | [docs/MILESTONES.md](docs/MILESTONES.md) |
| Progress log and verification evidence | [docs/PROGRESS.md](docs/PROGRESS.md) |
| Architecture | [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) |
| Architecture decisions (ADRs) | [docs/DECISIONS.md](docs/DECISIONS.md) |
| Search and discovery | [docs/SEARCH_DISCOVERY.md](docs/SEARCH_DISCOVERY.md) |
| Media intelligence | [docs/MEDIA_INTELLIGENCE.md](docs/MEDIA_INTELLIGENCE.md) |
| Multi-storage (drives, shares, identity, offline) | [docs/MULTI_STORAGE.md](docs/MULTI_STORAGE.md) |
| Automation (rules, dry runs, undo, schedules, watching) | [docs/AUTOMATION_ENGINE.md](docs/AUTOMATION_ENGINE.md) |
| Device sync, LAN transfer, portable format | [docs/DEVICE_SYNC.md](docs/DEVICE_SYNC.md), [docs/PORTABLE_FORMAT.md](docs/PORTABLE_FORMAT.md) |
| Decoder worker (isolation) | [docs/MEDIA_WORKER.md](docs/MEDIA_WORKER.md) |
| Plugins: SDK guide and manifest specification, security model | [docs/PLUGIN_SDK.md](docs/PLUGIN_SDK.md), [docs/PLUGIN_SECURITY.md](docs/PLUGIN_SECURITY.md) |
| UI and interaction | [docs/UI_UX.md](docs/UI_UX.md) |
| Accessibility checklist and results; localization guide | [docs/ACCESSIBILITY.md](docs/ACCESSIBILITY.md), [docs/LOCALIZATION.md](docs/LOCALIZATION.md) |
| Performance | [docs/PERFORMANCE.md](docs/PERFORMANCE.md) |
| Security | [docs/SECURITY.md](docs/SECURITY.md) |
| Privacy | [docs/PRIVACY.md](docs/PRIVACY.md) |
| Backup and recovery | [docs/BACKUP_RECOVERY.md](docs/BACKUP_RECOVERY.md) |
| File operations (copy, move, clean-up, rename, undo, presets; guarantees and limits) | [docs/FILE_OPERATIONS.md](docs/FILE_OPERATIONS.md) |
| Build, packaging, installation, release | [docs/BUILD.md](docs/BUILD.md), [docs/PACKAGING.md](docs/PACKAGING.md), [docs/INSTALLATION.md](docs/INSTALLATION.md), [docs/RELEASE.md](docs/RELEASE.md), [docs/RELEASE_CHECKLIST.md](docs/RELEASE_CHECKLIST.md) |
| Dependencies and licences of third-party packages | [docs/DEPENDENCIES.md](docs/DEPENDENCIES.md) |
| Coding standards | [docs/CODING_STANDARDS.md](docs/CODING_STANDARDS.md) |
| Independent audit (after Phase 10); Check #2 handoff | [docs/audits/FABLE_5_2_POST_PHASE_10.md](docs/audits/FABLE_5_2_POST_PHASE_10.md), [docs/audits/CHECK_2_HANDOFF.md](docs/audits/CHECK_2_HANDOFF.md) |

## Known limitations
- **Release 1.0.0**: signed with a development certificate, not a trusted publisher certificate; no automatic updates; LAN
  transfer is hidden until it has been tested on two PCs; Windows 10 and clean-VM installs are not yet tested.
- **Optional codecs**: WebP, HEIF/HEIC, AVIF, HEVC and others depend on Microsoft Store extensions being installed.
- **Content extraction** covers plain-text formats only (no PDF/Office text, no OCR).
- **Decoder isolation**: the helper process can still read files your account can read (no AppContainer); playback runs
  inside ArchiveX; the helper has not yet been exercised inside an installed MSIX.
- **Media analysis**: compressed PNG XMP, XMP sidecar files and Matroska cover attachments are not read; no map display;
  visual similarity does not match mirrored, rotated or heavily cropped copies; videos whose codec Windows lacks get no poster;
  measurements so far use synthetic files.
- Dragging files from the real File Explorer into the library is verified by tests and the drop planner, not yet end to end.
- **Multi-storage**: one managed vault only (no transfers between drives); no cloud providers, FTP or WebDAV; no synchronisation
  (Phase 16); HDD and cold-cache numbers not measured; unplugging a real USB device was simulated, not performed; automatic
  re-association after a letter change needs a real volume (subst and mapped drives are relocated by hand).
- **Plugins**: packages are unsigned and publishers unverified; only two extension points (classifier labels, metadata export) — no
  search, automation or media plugins yet; plugin labels are shown on the Plugins page, not yet in the item details or in search; the
  AppContainer host has not yet been exercised inside an installed MSIX; CPU time of a plugin is bounded only by per-call deadlines.
- Backups cover the catalog only, not file contents.
- **File operations**: undo covers renames and same-drive moves only (not copies, Recycle Bin clean-ups or cross-drive moves); rename
  only within a file's own folder; never Replace; the Recycle Bin is used only on local
  fixed drives (elsewhere a moved file's original is kept); cross-volume moves were verified through the loopback share and on one
  volume, not with a real USB disk or second physical drive. Details: [docs/FILE_OPERATIONS.md](docs/FILE_OPERATIONS.md).
- **Accessibility and languages**: English and Turkish only; no right-to-left language (assessed, ADR-141). Keyboard, screen-reader
  (Narrator, five core flows), high-contrast and 200 % text checks were done on one machine; 200 % *display* scaling was not available
  there (checked at 175 %). Error texts of some internal checks are still English in the Turkish UI. No accessibility certification is
  claimed. Details: [docs/ACCESSIBILITY.md](docs/ACCESSIBILITY.md), [docs/LOCALIZATION.md](docs/LOCALIZATION.md).

## License
Copyright (C) 2026 Emre Tenöz

ArchiveX is free software: you can redistribute it and/or modify it under the terms of the GNU General Public License as
published by the Free Software Foundation, version 3 of the License. It is distributed in the hope that it will be useful, but
WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
[LICENSE](LICENSE) file for the full text.

Third-party packages keep their own licenses; see [docs/DEPENDENCIES.md](docs/DEPENDENCIES.md).
