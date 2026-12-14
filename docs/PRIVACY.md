# ArchiveX data handling and privacy statement

Status: current through the Check #2 remediation (2026-11-28); first written in Phase 13, extended per phase in §2a … §2h. This describes what the current code does; it is checked against the code, not a promise for
future features. Security model: [SECURITY.md](SECURITY.md).

## 1. In short

- ArchiveX works **offline**. It has no telemetry, no analytics, no crash upload and no account. Its only network code is the
  opt-in LAN transfer between devices you pair yourself (§2f; off by default, no listening socket unless you start receiving). Nothing
  leaves your computer unless you copy it somewhere yourself (for example by exporting a diagnostic report) or send it to a paired device.
- Everything ArchiveX stores is under one data folder: `%LOCALAPPDATA%\ArchiveX` (or the folder named by
  `ARCHIVEX_DATA_DIR`), plus the vault folder you chose. Installing, updating or uninstalling the package does not remove it
  (ADR-055); deleting the folders removes all ArchiveX data.
- Your referenced folders are read, never modified. ArchiveX does not add files to them.

## 2. What is stored, where and for how long

| Data | Contents | Location | Kept |
|---|---|---|---|
| Catalog database | File and folder **names and paths**, sizes, timestamps, SHA-256 hashes, tags, collections, descriptions, favourites, availability, recorded media facts (dimensions, duration, codecs, **title/artist/album** from file tags, ≤ 1024 characters each), the **Mark-of-the-Web zone number** of imported files (never the download URLs) | `library\archivex.db` (+ `-wal`, `-shm`) | Until you remove items or delete the folder |
| Activity history | Short messages naming files and folders (imports, scans, moves, restores) | database | Until the folder is deleted |
| Background jobs | Job kind, state, progress, error text (may contain paths), the files of an import batch | database | Completed jobs 90 days; failed and cancelled jobs are kept |
| Import journal | Source path and staging path of each import | database | With the catalog |
| Database backups | A full copy of the catalog (no file bytes) and a small description file (`.manifest.json`: hash, size, schema, counts, ArchiveX version — no names) | `library\backups\` | Until you delete them. ArchiveX deletes a backup only when you run the retention cleanup you configured and confirm the list (off by default; the newest verified backup and backups you placed are never removed) |
| Preserved databases | The catalog that a restore replaced; a copy of a damaged catalog you chose to keep using | `library\preserved\before-restore-…\`, `damaged-…\` | Until you delete them |
| Managed vault | Exact copies of imported files | `<vault>\blobs\…`, `quarantine\` | Until the item is removed and its blob reclaimed |
| Thumbnails | Small images derived from your files (also of referenced files) | `cache\thumbnails\` | Size-limited (setting); clearable from Settings/Recovery |
| "Open with" copies | A read-only copy of a vault file you opened with another app | `cache\open\<id>\` | Removed after one day |
| Logs | Operational events with **full paths and file names**; never file contents, passwords or tokens | `logs\archivex-YYYYMMDD.log` | 14 files, at most 20 MB each |
| Preferences | Theme, language, thumbnail-cache size | `settings.json` (+ `.bak`) | Until changed |
| Data version record | ArchiveX versions that opened the library | `archivex-data.json` | With the library |
| Extracted document text (Phase 12, **only if you turned content indexing on**) | The text of supported plain-text files (≤ 200,000 characters each), its full-text index, an outcome and a stamp (size, time, path or blob hash) per file | database (`Metadata`, `ItemSearch`) — and therefore database backups made while it is stored | Until you choose *Remove stored text* (backups made earlier keep it) |
| Media analysis records (Phase 13, on by default — can be turned off and removed) | Technical facts, capture time (+ offset), camera make/model, lens, exposure, embedded title/artist/album/genre/keywords (≤ 256 characters each), whether the file has a location, picture fingerprints and group membership. **GPS coordinates only if you turned on *Store GPS coordinates*** (off by default). Never: serial numbers, owner names, captions | database (`MediaInfo`) — and therefore database backups made while it is stored | Until you choose *Remove media records* or turn coordinate storage off (removes coordinates at once); backups made earlier keep what they had |
| Name trigram index (Phase 12) | Upper-cased item names, for fast "name contains" search | database (`ItemNameTrigram`) | Derived; rebuilt with the search index |

Windows itself may keep thumbnails of media files in its own thumbnail cache when ArchiveX asks the shell for a video frame or
album art (ARCHITECTURE §10.7). PDF passwords you type are used once and never stored or logged.

## 3. Logs versus diagnostic reports

- **Logs are local operational records.** They name files and folders because that is what you need to understand a
  failure on your own machine. They are not uploaded and are not included in diagnostic reports. *Open logs folder* in the
  Diagnostics page shows them; you can delete them at any time.
- **Diagnostic reports are meant for sharing** and are redacted by default (ADR-052, ADR-068):
  - included: versions, Windows and runtime description, database state and checks, counts (items, blobs, jobs, sources),
    sizes, free space, recent failures with their redacted error text; since Phase 10 a recovery section (backup counts and
    sizes, retention setting, recorded damage with redacted messages, last restore result with counts only — never the hashes
    of missing files or folder names);
  - replaced: known folders by `<data>`, `<vault>`, `<source-N>`, `%USERPROFILE%`; **nothing you named below them is kept**
    (only standard profile folders such as `Documents` and ArchiveX's own folder names); any other path by `<path>`; the
    Windows user name by `<user>`; hashes by `<hash>`;
  - always masked, even in the detailed export: values that look like passwords, tokens, API keys, cookies or authorization
    headers;
  - omitted unless you choose the detailed export (a warning is shown): absolute paths, activity messages.
  - The report is written only to the file you choose. ArchiveX never sends it anywhere.

## 4. Your controls

- Choose redacted (default) or detailed diagnostic exports; inspect the JSON before sharing it.
- Clear the thumbnail cache or limit its size (Settings); remove temporary data (Recovery).
- Delete backups and preserved databases from the data folder when you no longer need them.
- Remove items and then their referenced folders from the library (files on disk are untouched), or delete the whole data folder.
- Use BitLocker (or another full-disk encryption) to protect all of the above at rest (ADR-072).

## 5. What ArchiveX does not do

No telemetry or usage statistics; no remote crash reporting; no cloud sync; no advertising identifiers; no reading of
browser history or credentials; no upload of files or metadata; no download of anything at run time. Future features that
would add any network use (planned LAN transfer in Phase 16, optional model downloads in Phase 21) require an ADR, an
update of this document and explicit user action.

## 2a. Content indexing (Phase 12, ADR-088)
- **Off by default.** It starts only when you turn on *Settings → Document text search*. All reading and indexing happens on this
  PC; there is no AI, OCR, cloud service or network call.
- It reads supported plain-text files (`docs/SEARCH_DISCOVERY.md` §4) read-only, at most 8 MiB and 10 s per file, and never opens
  cloud placeholders (no download), links, or offline drives. Files are never changed.
- The text is stored in the library database so that search can find it; it is included in database backups made while it is
  stored. It is **never** written to logs, job errors (they carry item ids only), activity messages (counts only) or diagnostic
  reports (the diagnostics code does not read `Metadata`, checked by a test).
- **Turning it off** stops new extraction; text extracted earlier remains searchable and Settings shows how many files still have
  stored text. **Remove stored text** (confirmed) deletes it from the database in batches and turns indexing off; your files and
  library records are not touched. Older backups and preserved databases are not rewritten — delete them if they must not keep
  the text.

## 2b. Media analysis (Phase 13, ADR-094)
- **On by default**, local only: technical facts, embedded metadata and picture fingerprints of image, video and audio files are
  read on this PC (no AI, no cloud, no network) and stored in the library database for search and similar-file discovery. Turn it
  off in *Settings -> Media analysis*; *Remove media records* (confirmed) deletes them in batches and turns analysis off. Files,
  descriptions, tags and collections are never changed, and nothing is written into media files.
- **Locations**: by default only the fact that a file contains a location is recorded (searchable as `location:yes`); coordinates
  are stored only after you turn on *Store GPS coordinates*, are shown only in the details pane, and are deleted from the database
  as soon as you turn that setting off. Coordinates are never searchable by value.
- Serial numbers, camera owner names, maker notes, captions and descriptions embedded in files are never read.
- Embedded metadata is **never** written to logs, job errors (item ids and reason codes only), activity messages (counts only) or
  diagnostic reports (the diagnostics code does not read `MediaInfo`; a test checks both redacted and detailed exports).
- Database backups and preserved databases made while media records exist contain them (including stored coordinates); delete old
  backups if they must not keep them.

## 2c. Decoder worker (Phase 13.1, ADR-099)
- Image, audio, video and PDF decoding runs in `ArchiveX.MediaWorker.exe`, a helper process ArchiveX starts on this PC and ends
  when it is idle or when ArchiveX closes. It receives a read-only handle to the file being shown or analysed, its path and type,
  and — for an encrypted PDF the user unlocked — the password, in memory only, over a private pipe. It has no network code, no
  database and no settings, writes no files of its own (Windows' shell may use its own thumbnail cache, as before) and keeps
  nothing after a request.
- Worker failures are logged as events only ("a decoder worker ended unexpectedly"), never with paths, names or passwords.

## 2d. Multi-storage (Phase 15, ADR-107)

For each referenced folder the catalog now also stores what Windows reports about its storage: storage type (local, removable,
network…), volume serial number, the folder's file ID, the local volume GUID, file-system name, capacity and free space at the last
check, a read-only flag, the path Windows resolved the folder to, and — while a drive is disconnected or unverified — a path where it
may have been found. For files on local NTFS volumes the file ID is stored with the location (renames and moves). These facts identify
storage devices, not people; they stay in the local catalog (and in its backups) until the folder is removed and are not included in
diagnostic exports. ArchiveX never asks for, stores or logs share user names or passwords, never maps or connects network drives,
and never contacts a share that is not registered. Activity entries name a folder the way you registered it.

## 2e. Automation (Phase 14, ADR-112, ADR-115)

Rules, their run history and scheduled scans are stored in the library database: rule names, descriptions, conditions (which may name
your tags, collections or folders, stored by id) and actions; for every run the rules as they ran, times and counts; and a journal of the
changes (item id, tag or collection id, previous and new value) so a run can be undone. No file names, paths or contents are copied into
run records or the journal (the page shows current item names by joining the catalog). The history is kept until you delete the library;
ArchiveX does not prune it, because undo needs it. Activity entries for runs name the rules. Folder watching (off by default) only
counts that something changed below a registered folder; no event, file name or path from a notification is stored or logged. Nothing
is sent anywhere, and nothing runs while ArchiveX is closed.

## 2f. Device sync and LAN transfer (Phase 16, ADR-119 … ADR-126)

Nothing leaves this PC unless you export a package, send one over the LAN, or send files to a paired device. There is no cloud service,
account, relay, discovery broadcast or telemetry, and nothing is sent automatically.

| Path | What can leave the device | Who can read it |
|---|---|---|
| **Export to a file** | Item names, sizes, added times, SHA-256 content hashes when known; by default also descriptions, favorites, tags and colors, collections and memberships, smart collection filters, folder-relative paths with your folder *names*, deletion records. Only when you tick them: full folder paths of this PC, media facts (camera, lens, title, artist, album, genre, year, dimensions, duration, capture time), photo locations (GPS), extracted document text. Always: this device's random id and label (default: the computer name) | Anyone who gets the file: it is not encrypted and not signed. Store and share it like the catalog itself. |
| **Metadata over the LAN** | The same package content, to a device you paired | The paired device; TLS-encrypted on the network. It lands in that device's inbox and is imported only after review there. |
| **File transfer over the LAN** | Copies of the files you selected, their names, sizes and SHA-256 hashes, and the catalog item ids | The paired device, after its user approved the transfer; TLS-encrypted on the network. |
| **Pairing** | Device id, device label, the public LAN key | The device you are pairing with. |

Stored on this PC for sync: the device identity (`<data>\device\`: random id, label, export sequence, DPAPI-protected binding, LAN key and
paired devices with their labels and key fingerprints); in the catalog (schema 10) the last agreed values of synchronized fields as
hashes and id lists, deletion records (ids, deleted tag/collection definitions), devices you imported from (id, label, last sequence),
folder mappings, imports with their conflicts (the local and incoming values you reviewed, kept with the import record), transfers with
file names, sizes, hashes, the local paths of files you sent and the destination folder of files you received. Private copies of
packages under review (`<data>\sync\imports\`) are deleted when the import is applied or discarded; received packages stay in
`<data>\sync\inbox\` until you remove them. Logs record ids, counts and states (for example "transfer x: 14 verified"), not package
contents, item names or file names. Imported GPS coordinates are stored only if this library stores locations (Phase 13 setting); a
copied data folder's identity is disabled, not reused.

## 2g. Plugins (Phase 17, ADR-128 … ADR-135)

Plugins are off until you install one and enable it; ArchiveX ships none and downloads none.

| Data | Who sees it | Where it goes |
|---|---|---|
| Name, extension, kind, size, added/modified time and favorite flag of the items you run a plugin on | That plugin's restricted process | Its answers (labels or export text) come back to ArchiveX; the process has no network access and cannot open your files |
| Tag names on those items | Only if you granted "Read tag names" | Same |
| File contents, folder paths, descriptions, locations (GPS), other catalog data | **Never** sent to plugins | — |
| Labels a classifier returns | Shown on the Plugins page with the plugin id | Catalog tables `PluginLabelRuns`/`PluginLabels`; part of catalog backups; deleted with the plugin's data |
| An export | Written by ArchiveX to the file you choose | That file only |
| Plugin data | The plugin itself | `<data>\plugins\data\<id>\` (only that plugin can write there); kept on disable and update; deleted on request when removing |

Stored on this PC for plugins: `<data>\plugins\registry.json` (installed plugins, your permission grants, file hashes, a failure history
made of codes and times), installed packages, plugin data folders, and one AppContainer profile per plugin in your Windows profile
(deleted with the plugin's data). Logs record plugin events as codes ("Plugin failure recorded: Crashed (exit-0x…)"), never plugin
messages, item names or paths. A plugin may encode what it was given into its labels or export: grant only what you would show it.
Details and residual risks: [PLUGIN_SECURITY.md](PLUGIN_SECURITY.md).

## 2h. Accessibility and languages (Phase 18, ADR-136 … ADR-141)

- Screen readers and other UI Automation clients on this PC can read what ArchiveX shows, as for any Windows app: names of files, tags,
  collections and devices, and short announcements ("12 matches", "1 imported …"). Nothing hidden is exposed through accessibility
  properties; no secret (LAN key, pairing secret, plugin grant token) is ever in the UI.
- Announcement texts are not written to the log; the log records only that one was raised (kind and length).
- The display language is stored in `settings.json` as before; nothing is sent anywhere and no translation service is used.
- The accessibility scan tool used in development reads only the ArchiveX window's UI tree and writes its results to a folder the
  developer chooses; it is not part of the app.

## 2i. File operations (Phase 19, ADR-143 … ADR-148)

Plans and journals (`FileOperations`, `FileOperationItems`) store the source and destination paths, file ids and SHA-256 values of the
files an operation touched — the same kind of data the catalog already holds — inside the local library database and its backups. They
are not part of portable metadata packages (Device Sync exports its own tables only) and are never sent anywhere. Activity rows carry
counts only. Diagnostics exports apply the existing redaction to these paths. Nothing about file operations leaves the PC.

## 2j. Power tools (Phase 20, ADR-151 … ADR-154)

- `workflows.json` (next to `settings.json`) holds only preset names, naming templates and, for copy/move presets, a destination
  folder path the user chose. It never leaves the PC except when the user exports it to a file they pick; it is not part of
  diagnostics reports or portable sync packages.
- Rename and undo journals are the Phase 19 tables (paths, file ids, sizes, times); nothing new is collected. Naming tokens read only
  catalog facts already stored (file name, folder name, modification time, capture date and pixel size from media analysis).

## Check #2 remediation (2026-11-28)
- Diagnostic redaction now also removes relative paths (`Belgelereyanname.pdf`) and file names in quotes (`'tatil.jpg'`), not only
  absolute paths; ArchiveX's own file names (settings.json, archivex-*.log …) stay (CHECK2-030).
- The frame-time probe (`ARCHIVEX_FRAME_PROBE`, a measurement tool) is honoured only when `ARCHIVEX_DATA_DIR` is also set and the probe
  names a fully qualified `.md` file; a normal installation ignores it (CHECK2-030).
- Mark-of-the-Web is added to plugin exports, vault copy-outs and files received over LAN (CHECK2-002, CHECK2-006).
See [CHECK_2_REMEDIATION.md](audits/CHECK_2_REMEDIATION.md).
