# ArchiveX security model and threat analysis

Status: Phase 9 (2026-11-17), extended through Phase 17 (§19 plugins, 2026-11-22). Living document — update it with every change to a trust boundary.
Related: [PRIVACY.md](PRIVACY.md) (what data exists and where), ARCHITECTURE §8 and §10.7, ADR-067 … ADR-073.

ArchiveX is a single-user, local, offline desktop application. It is **not a sandbox**: it runs with the full rights of the
signed-in Windows user (MSIX `runFullTrust`, `asInvoker`), decodes files with Windows components inside its own process
(ADR-037, ADR-073), and protects data with ordinary file-system permissions. What it promises is narrower and is listed
below together with the tests that check it. Nothing here claims ArchiveX is free of vulnerabilities.

---

## 1. Assets

| Asset | Why it matters |
|---|---|
| Referenced files (the user's own folders) | Originals. ArchiveX must never change, move or delete them. |
| Managed vault (`blobs/`, `quarantine/`) | Possibly the only copy after an import. Content-addressed, verified, read-only. |
| Library database (`library\archivex.db`, backups, preserved databases) | Catalog, tags, collections, history. |
| Metadata and names | File and folder names, tags, descriptions, paths: personal information. |
| Diagnostics and logs | Can reveal names and folder structure if they leave the machine. |
| The user's session | Code execution as the user (for example by launching a disguised script) is the worst outcome. |

## 2. Attackers and failure sources considered (in scope)

1. **A malicious or malformed file** placed in a referenced folder or imported: hostile image/PDF/media/text content, lying
   size fields, huge metadata, invalid encodings, misleading names (bidi overrides, wrong extensions, device names).
2. **A hostile folder structure**: junctions, symbolic links and mount points inside referenced folders; names that collide
   with ArchiveX's own folder names; very deep or very long paths.
3. **Another party with write access to a folder ArchiveX reads or writes** — a shared/synced folder (OneDrive, Dropbox), a
   network share, or a secondary NTFS drive (Windows grants *Authenticated Users* "Modify" on new folders there by default) —
   who can rename files, swap a folder for a junction, or plant files, **including while an operation runs**.
4. **Crashes, power loss, full disks, locked or read-only files, offline drives** (reliability failures that must not turn
   into data loss or unsafe recovery).
5. **The user sharing a diagnostic report** with someone else.

**Out of scope (non-goals, milestone Phase 9):** an administrator; malware already running as the same user (it can do
anything ArchiveX can); anti-malware scanning; plugin sandboxing (Phase 17); network attackers (ArchiveX had no network
features until Phase 16 — the opt-in LAN boundary and its network attackers are analysed in §18); physical theft of an unlocked
machine. Encryption at rest is assessed in §8, not implemented.

## 3. Trust boundaries and controls

| # | Boundary | Untrusted input crossing it | Controls (component) | Tests |
|---|---|---|---|---|
| B1 | User folders → scanner | names, attributes, links, cloud placeholders | Read-only directory listing; links never followed; placeholders never hydrated; root validated by `PathPolicy`; overlap with vault/data checked **as written and as resolved** (junction, `subst`, 8.3) | `FolderScannerTests`, `OwnedFolderSecurityTests.An_alias_of_the_vault…`, `Unsafe_folder_paths_are_refused_at_registration` |
| B2 | File → importer → vault | source path, bytes, link status, Mark-of-the-Web | `PathPolicy` on the source; links refused; vault containment as written and as resolved; `OwnedDirectory` for staging/blobs/quarantine; copy → flush → independent SHA-256 re-read → rename **by handle** into a pinned folder; zone number recorded (never URLs) | `ManagedImporterTests`, `OwnedFolderSecurityTests` (junction before/during import, quarantine, device paths, ADS, aliases), `ExternalOpenSecurityTests.Mark_of_the_web…` |
| B3 | File → decoders (preview, thumbnails, facts, analysis) | file contents and metadata | **Since Phase 13.1 image and media decoding runs in the restricted decoder worker (§15, docs/MEDIA_WORKER.md)** (PDF included); user-started playback stays in-process; content-signature detection; size and pixel limits before decoding; downsampling; timeouts; cancellation; read-only shared opens; changed-during-read detection; tag text clipped (1024 chars) | Preview test suite, `MalformedCorpusTests` |
| B4 | ArchiveX → Windows shell ("Open with") | the path that Windows will launch | Click required; decision **at launch time** on the launched path's extension, the shown name and the bytes (`LaunchPolicy`, PE detection), plus `AssocIsDangerous`; vault blobs never handed out (read-only copy in an owned folder, Mark-of-the-Web restored) | `ExternalOpenSecurityTests` |
| B5 | Database and state files → ArchiveX | catalog rows, journal rows, restore marker, settings, data-version marker, smart filters | Parameterized SQL only; FTS text reduced to quoted terms; typed `System.Text.Json` (no polymorphic types); journal staging paths deleted only in the exact form ArchiveX creates; restore marker must name a regular `.db` in the backups folder; state files over 1 MiB are not parsed; newer schemas refused untouched (ADR-056) | `SearchTests`, `FilterQueryTests`, `PersistentInputSecurityTests`, `OwnedFolderSecurityTests.Recovery_…`, `…restore_marker…`, `JsonSettingsStoreTests` |
| B6 | ArchiveX-owned folders ↔ other writers | junctions and files planted in `vault\…`, `cache\…`, `library\backups`, `library\preserved` | `OwnedDirectory`: real folders only below the anchor, folder chain pinned (no rename/replace while in use), delete/rename by handle with a final-path parent check | `OwnedDirectoryTests`, `OwnedFolderSecurityTests` |
| B7 | Names and metadata → UI | bidi overrides, control characters, malformed UTF-16, huge values | `UntrustedText.ForDisplay` for every displayed item/tag/collection/source/location name and fact; user-entered tag and collection names refuse such characters | `UntrustedTextTests` |
| B8 | ArchiveX → diagnostic report | paths, names, hashes, secrets in error texts | Redacted by default (ADR-052, ADR-068): known roots → placeholders, nothing user-named below them, other paths → `<path>`, hashes → `<hash>`, user name → `<user>`, secrets always masked; written only where the user picks; never uploaded | `RedactionTests`, `DiagnosticsPrivacyTests`, `CleanupAndDiagnosticsTests` |
| B9 | Environment → ArchiveX | `ARCHIVEX_DATA_DIR` | Validated by `PathPolicy`; an unusable value fails start-up instead of falling back to the real profile | — (documented; changing process environment in tests is global) |
| B10 | Package → system | MSIX identity, capabilities | `runFullTrust` + `unvirtualizedResources` only; no protocol or file-type activation, no broad file-system capability, no elevation; development certificate local and non-exportable (ADR-057) | `ReleaseConfigurationTests` |
| B11 | Decoder worker → ArchiveX (Phase 13.1) | every byte the worker sends back (it may be compromised) | Private anonymous pipes (no named endpoint), Hello with protocol version and process id, framed protocol with fixed limits, closed operation set, fixed DTO types, every picture checked (edge, pixels, exact length, total), text cleaned again, category decided by ArchiveX; any violation ends the worker | `WorkerContainmentTests`, `IsolatedProviderTests` |

There is **no** network code, local IPC (pipes, sockets, COM servers) other than the private anonymous pipes to ArchiveX's own decoder worker (B11), URI handler, command-line parsing, plugin loading or
dynamic code execution in ArchiveX (verified by search for the relevant APIs in Phase 9). **Phase 16 exception:** the opt-in LAN
transport (`ArchiveX.Infrastructure.Sync.Lan`, boundaries B12–B15 in §18) opens TCP sockets — a listener only during a user-started
receiving session, outgoing connections only for a user's pairing or send. Nothing else in ArchiveX uses the network.

## 4. STRIDE summary

| Threat | Where | Status |
|---|---|---|
| **S**poofing | Misleading file names (bidi overrides, double extensions) | Display neutralized (B7); launch decided on the real path (B4) |
| **T**ampering | Originals | Never opened for writing; immutability test over every read-side feature |
| | Vault/cache/backup folders swapped for links | Refused (B6) |
| | Database/state files edited by another party | Treated as data (B5); restore and journal paths validated |
| **R**epudiation | — | Activity history is a convenience log, not an audit trail; not a security control |
| **I**nformation disclosure | Diagnostic exports | Redaction (B8) |
| | Logs | Local only; contain paths and names (PRIVACY.md §3) |
| | Mark-of-the-Web URLs | Never stored (zone number only) |
| **D**enial of service | Malformed/huge files and metadata | Bounds, timeouts, cancellation, clipped text, capped state files (B3, B5) |
| | Decoder crash | Can still terminate the process (ADR-037/073); the catalog is unaffected |
| **E**levation of privilege | Launching a disguised program/script | Refused (B4); `AssocIsDangerous` as a second opinion |
| | ArchiveX itself | Never requests administrator rights |

## 5. Filesystem entry points (acceptance criterion 2)

Every operation that writes, moves or deletes goes through `PathPolicy` (lexical rules) and `OwnedDirectory`
(handle-based ownership). Read-only operations validate with `PathPolicy` and follow the link policy in §6.

| Entry point | Writes / deletes | Validation | Link policy |
|---|---|---|---|
| Folder registration | none (catalog only) | `PathPolicy`; overlap with data, vault and other sources as written and resolved | root may be a link chosen by the user |
| Scan | none (catalog only) | root from the catalog | links below the root never followed; placeholders not hydrated |
| Import (source) | none on the source | `PathPolicy`; not a link; outside the vault (written and resolved) | link refused; cloud placeholder read (user-initiated) |
| Copy into vault | staging file, blob, quarantine move | `OwnedDirectory` (`staging`, `blobs\ab\cd`, `quarantine`) | any reparse point below the vault root refused |
| Vault relocation | creates the folder | `PathPolicy`; not a drive/share root; not overlapping data folders (except the default vault), sources (resolved) | anchor may be a link |
| Open with | "open" copy for vault items | `LaunchPolicy` + content + `AssocIsDangerous` at launch; copy via `OwnedDirectory` (`cache\open\<guid>`) | file-level links are never resolved as available (preview `Link` status) |
| Import recovery | staging files | exact staging name form; pinned `staging` | staging that is a link: nothing deleted, reported |
| Temporary-data cleanup | staging files, open copies | re-validated per item, by handle | link folders skipped; a GUID folder swapped for a link is not entered |
| Thumbnail cache store / trim / clear | cache entry files | key format + `OwnedDirectory` bucket | bucket that is a link refused |
| Database backup | `*.db.partial`, `*.db`, manifest | `PathPolicy`; backups folder pinned; partial removed by handle; rename by handle (Phase 10) | `library\backups` that is a link refused; not listed, not restored from (Phase 10) |
| Backup retention / partial cleanup (Phase 10) | deletes old backups + manifests, stale partials | re-planned at deletion; only `.db`/partial names directly in the backups folder; size must match; protected backup re-validated | by handle in the pinned folder; a link folder is never used |
| Blob restore from a user copy (Phase 10) | staging file, blob, quarantine move | copy folder: `PathPolicy`, must not overlap the vault (resolved); candidate accepted only by SHA-256; writes as "copy into vault" | links in the copy folder not followed; vault rules as above |
| Damage acceptance (Phase 10) | copy of the database files into `preserved\damaged-<UTC>` | `OwnedDirectory` (`CreateNew`) | link refused |
| Library markers (Phase 10) | `session.json`, `database-health.json`, `restore-journal.json`, outcome | written via `OwnedDirectory` (temp + rename); read with a size cap; contents treated as data | `library` that is a link refused |
| Restore (start-up) | moves live DB into `preserved\…`, copies backup in | marker path: regular `.db` inside backups (written and resolved), not a link; folders pinned; moves by handle | link refused |
| Diagnostics export | report file | `PathPolicy`; not a folder; temp file + rename | destination chosen by the user |

## 6. Reparse-point policy (ADR-067)

- **Below an ArchiveX anchor** (data folder, vault folder) every folder ArchiveX writes into must be a real directory. A
  junction, symbolic link, mount point or other reparse point there is refused with an explained error
  (`UnsafePathException`, import failure `UnsafePath`), never followed and never "repaired".
- **The anchor itself** may be a junction: that is the user's decision (for example a vault on another drive).
- **Deletion** is by handle with `FILE_FLAG_OPEN_REPARSE_POINT`: a link is removed as a link; its target is never touched.
- **Pinning**: folders of an `OwnedDirectory` are opened with `FILE_LIST_DIRECTORY` and without `FILE_SHARE_DELETE`; while
  ArchiveX uses them they cannot be renamed, deleted or replaced. (Attribute-only handles do not pin — verified.)
- **Referenced folders** are read, never written: links are not followed by the scanner; previews report a link as `Link` and
  do not read it; cloud placeholders are reported as online-only (ADR-040).

Canonicalization is not a defence against races on its own; the guarantees above come from handles. The remaining races
are listed in §9.

## 7. Findings (Phase 9 review)

Severity: impact × exploitability for the in-scope attackers of §2. *Code-level findings* were reproduced by a test that
failed before the fix (where marked ✔) or by direct analysis of the code.

| ID | Severity | Finding | Fix | Regression tests |
|---|---|---|---|---|
| F-01 | **High** | "Open with" decided from the item's name while Windows launches by the path's extension. A referenced file renamed in place (same size and time → same item) from `report.txt` to `report.bat` was started as a batch file; text-only scripts were not caught by content detection. Needs write access to a referenced folder plus one click. ✔ | Decision at launch time on launched path + shown name + bytes; larger block list; `AssocIsDangerous` | `ExternalOpenSecurityTests` |
| F-02 | Medium | ArchiveX-owned folders were written and deleted by path. A junction planted (or swapped in during an operation) in `vault\staging`, `vault\blobs\…`, `quarantine`, `cache\open\<guid>`, `cache\thumbnails\xx` or `library\backups` redirected writes, moves and deletes elsewhere; cleaning a swapped "open with" folder deleted every top-level file of the target and cleared its read-only flag. Needs write access to the data or vault folder (secondary drive, share). | `OwnedDirectory` everywhere ArchiveX writes or deletes | `OwnedDirectoryTests`, `OwnedFolderSecurityTests` |
| F-03 | Medium (privacy) | Redacted diagnostics replaced only the known root: folder and file names below a referenced folder or the profile, and blob hashes, were exported — contrary to ADR-052. The existing test missed it because it compared escaped JSON. ✔ | Collapse below placeholders, hashes, other path spellings (ADR-068) | `RedactionTests`, `DiagnosticsPrivacyTests` |
| F-04 | Medium | Importing copies only the main stream, dropping Mark-of-the-Web; "open with" copies of downloaded documents opened without SmartScreen / Protected View. | Zone number recorded at import, written back on the copy (ADR-070) | `ExternalOpenSecurityTests.Mark_of_the_web…` |
| F-05 | Low | Title/artist/album from tags inside files were stored and displayed at any length. | Clipped to 1024 characters; displayed through `UntrustedText` | `MalformedCorpusTests` |
| F-06 | Low | `settings.json`, `archivex-data.json` and restore markers were read whole into memory. | Files over 1 MiB are quarantined or ignored | `JsonSettingsStoreTests.An_oversized…` |
| F-07 | Low | Journal staging paths were deleted when they merely ended in `.partial` under `staging` (including stream names); the restore marker's backup path was not re-checked at start-up. | Exact staging-name form; marker must name a regular `.db` in the backups folder (written and resolved) | `OwnedFolderSecurityTests.Recovery_…`, `…restore_marker…` |
| F-08 | Low | Overlap checks were lexical: a junction/`subst`/8.3 alias of the vault or data folder could be registered as a referenced folder, and a vault blob could be "imported" through an alias. | Resolved overlap and containment | `OwnedFolderSecurityTests` |
| F-09 | Low | Names with bidi overrides or control characters were displayed as-is (spoofing) and accepted for tags/collections. | Display neutralization; validation of user-entered names (ADR-071) | `UntrustedTextTests` |
| F-10 | Low | Device paths (`\\.\`, `\\?\GLOBALROOT`), alternate data streams and reserved names were accepted at import, registration, vault relocation and export. | `PathPolicy` | `PathPolicyTests`, `OwnedFolderSecurityTests`, `DiagnosticsPrivacyTests` |
| T-1 | Info (tests) | `TestDirectory` cleared read-only flags recursively through junctions — a test helper could have touched files outside its folder once link tests existed. | Links skipped | — |

**Reviewed and not vulnerable** (no change needed): SQL is parameterized everywhere; the only spliced fragments are constants
and allow-listed column names (analyzer CA2100 hits in `SqliteHelpers`/`StatementCache` are the central helpers; every call
site was reviewed); FTS input is reduced to quoted alphanumeric prefix terms (≤ 16 terms, ≤ 256 characters); JSON uses
typed `System.Text.Json` contracts without type-name handling; no `BinaryFormatter`, reflection loading or dynamic code; no
network, IPC, URI or command-line surface; PDF passwords are never stored or logged; logs contain no file contents or secrets;
shell calls other than "Open with" are `explorer.exe` with a single argument or a constant HTTPS URL.

**Static analysis and dependencies (2026-11-17).** The build enforces `latest-recommended` analyzers with warnings as errors. A
one-off `latest-all` pass found, in security/reliability categories, only CA2100 (reviewed above), CA2000 (three ownership
transfers, false positives), CA5392 (fixed in `MainWindow`; the other hit is generated Windows App SDK code) and CA1031
(intentional catch-alls at UI boundaries). `dotnet list package --vulnerable --include-transitive` reported no known vulnerable
package. Newer patch versions exist (Windows App SDK 2.6.5, SDK BuildTools, xunit.v3 4.0.3) and major 11.0 versions of the
Microsoft.Extensions/Data.Sqlite packages; none fixes a published vulnerability, so none was upgraded in this phase (a clean
scan does not mean the dependencies are free of vulnerabilities).

## 8. Encryption (assessment only — ADR-072)

Not implemented. BitLocker (or another full-volume encryption) is the recommended protection for data at rest; app-level vault
encryption is deferred with a design sketch and its costs in ADR-072. Incomplete encryption would be worse than none.

## 9. Residual risks and limitations (accepted, documented)

1. **Decoders.** Since Phase 13.1 WIC, Windows.Data.Pdf, Media Foundation and shell property handlers run for previews, thumbnails,
   facts and media analysis in the restricted decoder worker (§15, ADR-097 as updated, ADR-099). Remaining: (1.1) the worker runs at Low integrity
   in a job without child processes, but it can still **read** files the user can read (no AppContainer, ADR-101), so code
   execution in the worker could read and, through the pipe, try to confuse ArchiveX (B11 validates every answer); (1.2) user-started
   playback (Media Foundation, `MediaPlayerElement`) still parses the original file inside ArchiveX (ADR-102); (1.3) on a
   system where Windows refuses the low-integrity token the worker runs at the user's level (recorded, still in the job).
2. **Launch block list**: an unusual extension with a code-running handler that neither the list nor `AssocIsDangerous`
   knows could still be launched after a click. Windows SmartScreen and the handler's own protections remain. The independent
   audit probed `AssocIsDangerous` on Windows 11 and added the types neither side refused that connect to, or run commands
   chosen by, the file's author (`.rdp`, `.wsb`, `.iqy`/`.dqy`/`.oqy`/`.rqy`, `.xla`/`.xlam`/`.ppa`/`.ppam`). Macro-enabled
   documents (`.docm`, `.xlsm`…), HTML/SVG and project files (`.sln`, `.csproj`) are still handed to their applications, which
   apply their own protections (Protected View and macro blocking depend on the Mark-of-the-Web).
3. **Swap between check and launch**: someone with write access to a referenced folder can replace a file's *content*
   between ArchiveX's check and `ShellExecute` (the extension cannot change without a rename, which changes the path).
4. **Reads through links in referenced paths**: if a folder *inside* a referenced path is later replaced by a junction,
   previews read through it. Reads only; nothing is written. The next scan reports the change.
5. **Network shares**: handle-based guarantees depend on the server honouring share modes and rename/delete-by-handle
   semantics; deletions fall back to `FileDispositionInfo` where the extended form is not supported.
6. **Thumbnail LRU touch** updates the write time of `<64 hex>.axt` files by path (metadata only).
7. **Logs** keep full paths and file names for 14 files / 20 MB each (PRIVACY.md); they never leave the machine on their own.
8. **No encryption at rest** (§8); the database, vault and cache are protected by the user's Windows account permissions.
9. **Mark-of-the-Web** is recorded only for files imported from Phase 9 on; earlier vault items have no recorded zone.
10. **`ARCHIVEX_DATA_DIR`** is honoured in Release builds (needed for isolated checks); anyone who can set the user's
    environment is already the same user.
11. **Microsoft Defender** blocks reading files named with a right-to-left override and an executable extension; the test
    corpus therefore uses a non-executable disguised name (environment note, not an ArchiveX control).

## 10. Operational assumptions

- One Windows user per data folder; the data folder lives in `%LOCALAPPDATA%` (private to the user) unless redirected.
- One ArchiveX process per data folder, enforced by `DataFolderLock` (`archivex.lock` in the data folder, independent audit
  AUD-003). The lock file is never written to or deleted; a folder or link of that name is refused and ArchiveX does not start.
  A data folder on a share that does not honour share modes is not protected by it.
- If the data folder or vault is placed where other users can write (secondary drive root, share), ArchiveX refuses links it
  finds there but cannot stop other users from deleting or corrupting files they have permission to change; integrity
  verification will report such damage.
- The development signing certificate stays in the local certificate store and outside the repository (ADR-057); `.pfx`,
  `.cer`, `.pvk`, `.snk` and packages are ignored by Git.

## 11. User-visible behaviour changes in Phase 9

- "Open with the default app" may refuse files it opened before (renamed scripts, programs with document names, disk images,
  Python/Ruby/Perl/shell scripts, Office add-ins).
- Importing a symbolic link, a device path or a stream path is refused (`UnsafePath`); so is any import while a vault folder is
  a link.
- Registering a folder that is an alias of the vault or data folder is refused; the vault cannot be a drive root or be placed
  among ArchiveX's data folders (except the default location).
- Tag and collection names with control or text-direction override characters are refused; such characters in file names are
  shown as "�".
- Redacted diagnostic reports no longer contain folder/file names below referenced folders or the profile, nor hashes.
- "Open with" copies of downloaded files carry their Mark-of-the-Web again.

## 12. Recovery and security (Phase 10)

Recovery runs early (at start-up) and with ArchiveX's full rights, so it is held to the same rules as everything else — not
trusted because of when it runs:
- **Recovery records are data.** `restore-pending.json`, `restore-journal.json`, `database-health.json`, `session.json` and backup
  manifests are size-capped, parsed defensively and validated before use. A restore journal is acted upon only when it names an
  ArchiveX `before-restore-<UTC>` folder; otherwise nothing is moved (and the library stays closed rather than being recreated
  empty). A manifest only describes a backup; restorability is always decided by validating the file itself.
- **No writes through links.** Backups, partial-file cleanup, retention, the restore and the damaged-database copy go through
  `OwnedDirectory`; a backups folder that is a link is neither listed nor restored from (ADR-078). The blob restore reads the
  user's copy without following links and writes only through the vault rules of §5.
- **No arbitrary deletion.** Retention and cleanup delete only names of their own form, directly inside the backups folder, after
  re-planning; the newest verified backup is re-validated first. Nothing outside ArchiveX's folders is deleted by any recovery path.
- **A damaged database is never written** (ADR-076), and recovery never repairs data automatically.
- **Diagnostics stay redacted:** the new recovery section carries counts and redacted messages only.
- Tests: `RecoverySecurityTests` (junction as backups folder, traversal/device/system paths in a scheduled restore, retention and
  partial-cleanup name rules, redaction of recovery diagnostics), `BackupRestoreTests` (untrusted journal), `BlobRestoreTests`
  (links in the copy folder, vault as source).

## 13. Search and content indexing (Phase 12)
- **Query injection.** Typed conditions are parsed into a `SearchExpression` (ADR-086); no typed text becomes SQL or FTS syntax.
  The compiler splices only fixed column names, operators and the constant extension lists; every value is a bound parameter.
  Full-text values pass the Phase 4 sanitizer (letters and digits, each term quoted); the trigram phrase doubles quotes and is not
  used for text containing NUL. Tests feed SQL/FTS metacharacters, NUL, 1,000,000-character and 5,000-term input through every
  text field (`CompoundSearchTests`, `PersistentInputSecurityTests`).
- **Resource limits.** 2,000 typed characters, 32 conditions, 8 levels, 4 levels of smart-collection references (cycles refused
  when saved, matching nothing when found in tampered data); stored JSON is read with a maximum depth; every query is cancellable
  (SQLite interrupt). Similar-file queries read at most 300 candidates per reason.
- **Tampered saved searches** (version, unknown field, wrong comparison/value, mixed node kinds, empty groups, deep nesting) are
  refused as `FormatException`; the collection list and other searches keep working (`SavedSearchTests`).
- **Untrusted document content** (ADR-088): only plain-text formats, decoded and never interpreted; ≤ 8 MiB, ≤ 200,000
  characters, 10 s per file, one file at a time; read-only with full sharing; changed-while-read detected; cloud placeholders,
  links and offline copies never opened (the Phase 5 source resolver). Control, bidi, zero-width and private-use characters are
  removed before storing, and snippets are neutralized again for display (`UntrustedText`). Referenced originals are never written.
- **Information exposure.** Extracted text is personal data stored in the catalog (PRIVACY §2a); it is excluded from logs, job
  errors, activity text and diagnostics.

## 14. Media analysis (Phase 13)
- **Input**: every media file is untrusted. Embedded metadata is parsed by ArchiveX's own bounded readers (ADR-092): offsets and
  lengths bounds-checked against the block, at most 1 MiB per block and 4,096 visited entries per file, IFD loop detection,
  refusal of impossible counts, 256-character text with control characters removed, XML with DTD processing prohibited and no
  resolver (a billion-laughs packet is refused: `MediaAnalyzerTests`). Nothing embedded is executed, rendered or followed.
- **Decoding**: only WIC and Media Foundation, as for previews; the declared file size (≤ 512 MiB) and pixel count (≤ 300 MP) are
  checked before any pixel is decoded; fingerprints decode at 32×32; 20 s per file; cancellation.
- **Files**: opened once per analysis, read-only with full sharing; never written; links, offline and cloud-only copies are never
  opened; a file whose size or time changed during the read records nothing (`A_file_replaced_during_analysis_records_nothing`).
  Path handling goes through the Phase 9 resolver (`PreviewSourceResolver`) unchanged.
- **Hostile corpus**: decompression-bomb PNG (40,000² declared), truncated JPEG, garbage GIF/WebP/MP4/FLAC/Ogg/WAV, looping EXIF,
  a 65,000² GIF frame, malformed ID3 sizes — the job completes with an explained state per file and no crash
  (`A_hostile_corpus_completes_with_an_explained_state_per_file`).
- **AUD-017 (multi-frame limit bypass)**: fixed (ADR-096). Before Phase 13 an animated image ≤ 32 MiB was handed to XAML after
  checking only frame 0; now every frame, the GIF canvas and the frame count are checked and above any limit the still frame is
  shown. Regression tests: `AnimationLimitTests` (a 60,000² second frame; a 65,000² canvas). The effect inside XAML of the old
  behaviour was not reproduced in the real app, so the original impact remains unmeasured.
- **Privacy of results**: see PRIVACY §2b — coordinates only after opt-in, never in logs, job errors or diagnostic reports.
- **Residual**: since Phase 13.1 analysis decodes in the restricted worker (§15); see §9 item 1 for what remains.
- **Phase 13.2 additions** (ADR-104…106), all inside the worker: three more managed walkers with the same bounds (Matroska EBML:
  vint checks, element sizes against the parent, unknown sizes end the walk, ≤ 1 MiB per master element, SeekHead targets checked
  against the segment, at most 8 followed; ASF: object lengths against the header, header ≤ 1 MiB, descriptor lengths checked;
  HEIF: `iloc` field sizes 0/4/8 only, ≤ 16 extents and ≤ 1 MiB per item, `idat` ranges checked). Hostile variants of each
  (oversized and zero-length elements, lying sizes and counts, offsets past the end, tag floods, a SeekHead into another element) end
  with an explained state and read nothing outside the item (`ContainerTagTests`). Video poster frames use the Media Foundation
  Source Reader over ArchiveX's handle (no path, no shell): software decoding only, the decoder's frame size checked against the image
  limits and the buffer length against stride × height before copying; damaged videos fail without ending ArchiveX
  (`VideoPosterTests`). The new code uses `unsafe` COM vtable calls in `VideoFrames.cs` only (pointer use reviewed: every out
  pointer is pinned, every interface released in `finally`).
- **UI fix found in the Phase 13.2 walk**: images bound through an x:Bind function kept the previous picture when the new value was null
  (details pane, recycled rows, preview poster) — a confidentiality-relevant mix-up (one file's picture shown next to another file's
  name). Now bound through a converter; `XamlBindingRulesTests` forbids the old pattern.

## 15. Decoder worker (Phase 13.1)
Design and limits: [MEDIA_WORKER.md](MEDIA_WORKER.md). Security review of the change:

| Threat | Control | Evidence |
| --- | --- | --- |
| Hostile file crashes or hangs a codec | Codec runs in `ArchiveX.MediaWorker.exe`; crash → request fails, file recorded *Damaged/decoder-crashed*; hang → worker ended at deadline + 5 s | `A_crashing_worker_…`, `A_hanging_worker_…`, `A_decoder_crash_during_analysis_…`, `A_decoder_that_hangs_on_a_thumbnail_…` |
| Codec memory exhaustion | Job per-process commit limit 1.5 GiB; worker dies, ArchiveX unaffected | `The_memory_limit_stops_…` |
| Restart storm from a folder of hostile files | Breaker: 6 failures/60 s → 30 s pause, no new workers while paused | `Repeated_failures_pause_decoding_…` |
| Compromised worker writes to user files / starts programs | Low integrity (no write-up), child-process policy, job active-process limit | `The_worker_runs_at_low_integrity_…` (token RID, write denied, `whoami.exe` refused) |
| Compromised worker reads user files | **Not prevented** (no AppContainer; ADR-101) | residual §9 1.1 |
| Compromised worker attacks ArchiveX through the pipe | B11: framed, bounded, closed operation set, request ids, fixed DTOs, picture checks, text re-cleaned, enum ranges; violation ends the worker | protocol-violation theory (9 cases), `An_unknown_operation_…` |
| Another process impersonates or connects to the worker | Anonymous pipes only, handles inherited by explicit list, Hello with process id | by construction |
| Worker binary swapped (planted DLL/exe) | Executable resolved next to ArchiveX (MSIX: read-only `WindowsApps`); refused if it is a reparse point; `ImageLoadNoRemote`, extension points disabled | `AcquireAsync` check |
| Path/handle confusion (TOCTOU) | ArchiveX opens with `OPEN_REPARSE_POINT`, refuses links, offline and recall files; worker gets a read-only duplicate; shell path operations re-check the handle's final path; size/time re-checked after the answer | `A_file_replaced_by_a_link_…` (skipped without symlink privilege), `An_offline_cloud_placeholder_…`, `A_file_changed_since_…` |
| Orphaned workers after an ArchiveX crash | `KILL_ON_JOB_CLOSE` | `Disposing_the_pool_ends_every_worker` |
| Debugger/profiler attach to the worker via .NET diagnostics | `DOTNET_EnableDiagnostics=0` in a minimal environment | environment report test |
| Test host shipped by mistake | Not referenced by the app; package check forbids `ArchiveX.MediaWorker.TestHost*` | `Test-ArchiveXPackage.ps1` |
| Privacy | Logs and statistics carry no paths or names; the worker has no network code and no database | code review, `ArchitectureTests` |

No new finding of severity medium or higher remained open after the review; the residual items are §9 1.1–1.3.

## 16. Multi-storage (Phase 15)

Removable drives and network shares widen the filesystem entry points of §5; the trust boundary does not move: every registered
folder is untrusted storage, read for metadata only, and nothing on it is ever written by ArchiveX.

| Threat | Mitigation | Evidence |
|---|---|---|
| Another device gets the drive letter of a registered folder; a scan would catalogue it as new items and mark the real files missing | Identity check before every scan (volume serial + root folder file ID, ADR-107); mismatch → state IdentityMismatch, files Offline, nothing scanned until the user confirms | `Another_device_at_the_registered_path_is_never_scanned_until_the_user_confirms`, `A_recreated_folder_…` |
| A drive or share disappears during a scan; partial walk misread as deletions | Disconnect errors confirmed by a bounded probe; root re-checked before reconciliation; Offline, never Missing | `Disconnecting_during_a_scan_…`, `A_real_drive_mapping_vanishing_mid_walk_…` |
| The same place registered twice (subst, mapped drive, `\host\C$`, mount point) leading to duplicate items or a source overlapping ArchiveX's own folders | Overlap by lexical form, resolved path now, stored resolved path, (serial, folder ID) chains (ADR-109); the vault/data-folder check of Phase 9 also uses the resolved form | `The_same_folder_through_a_subst_drive_…`, `…_loopback_share_…`, `An_alias_is_refused_even_while_…` |
| A hung share blocks the UI or exhausts threads | Probes bounded by class timeouts (15 s network), one in-flight call per folder, never on the UI thread | `A_hung_device_is_reported_as_timed_out_…`, `UiThreadDisciplineTests` |
| Credentials or tokens leak through catalog, logs or exports | ArchiveX never asks for, stores or passes credentials (Windows authenticates); no share is mapped or connected; diagnostics redact roots and UNC names (§11.7) and export no identity facts | code review; `RedactionTests` |
| Automatic re-association attaches a look-alike volume | Automatic only when Verified; anything else is a candidate that needs a confirmation (default Cancel) | `A_drive_letter_change_reassociates_…`, `SourcesStorageViewModelTests` |
| Remote content changes between check and read | Unchanged rules: scans read metadata; previews and analysis re-check size/time and decode in the restricted worker (Phase 13.1), whatever the storage | Phase 5/13.1 tests |
| Phase 9 path rules bypassed through new entry points (relocation, candidate paths) | Relocation passes `PathPolicy` and the same overlap checks as registration; candidate paths come from Windows volume enumeration and are only offered | `BeginRelocationAsync`, tests above |

Residual: a server that reports no volume serial gives no identity (its path is trusted as before Phase 15); FAT volumes cloned with
the same serial are indistinguishable (MULTI_STORAGE.md §10). Unplugging a real USB device was simulated (session-local mapping
removal and scripted probes), not performed.

## 17. Automation engine (Phase 14)

Automation adds a way to change many catalog records at once, and three ways for ArchiveX to start work by itself (triggers,
schedules, folder watching). The trust boundary does not move: rules change catalog metadata only, and the only thing automation can
do to storage is ask for an ordinary folder scan.

| Threat | Mitigation | Evidence |
|---|---|---|
| A rule (or a hostile stored rule) moves, renames, deletes or edits files, runs a program, opens a URL | The action model has six metadata kinds only (tag, manual collection, favorite; ADR-112); the store applies them through six fixed statements and their inverses; no automation code uses file, directory, process, shell or network APIs (source scan) | `Only_metadata_actions_exist`, `Automation_code_has_no_file_process_or_network_capability`, `Rules_and_undo_never_touch_a_file` (bytes, times and attributes of every file — originals, vault, cache — unchanged after runs and undos of every kind) |
| A malformed, newer or tampered `definition_json` / `rules_json` executes unknown behaviour or crashes the app | Strict versioned JSON (unknown properties refused, depth 16, 64 KiB CHECK), the Phase 12 stored-filter validator for conditions, enum checks for actions; unreadable rules are listed as invalid and never run; a run with unreadable frozen rules fails permanently without writing | `A_hostile_or_malformed_stored_rule_is_shown_as_invalid_and_never_runs` (10 payloads), `A_run_with_unreadable_frozen_rules_fails_without_changing_anything`, schema CHECK tests |
| SQL or FTS injection through rule names, tag names or condition text | Conditions are compiled by the Phase 12 compiler (parameters only, sanitized FTS terms); names are stored and shown as data | `Text_in_names_and_conditions_is_data_not_sql` |
| Automation bypasses Phase 15 source validation (scans an unverified replacement disk, marks offline files missing) | Watchers only on verified Available fixed folders; schedules skip unreachable/mismatched sources; both only enqueue `FolderScan`, whose identity check runs first; a watcher event never writes the catalog | `Only_verified_available_fixed_folders_are_watchable`, `An_unavailable_folder_is_not_watched_and_a_delete_hint_marks_nothing_missing`, Phase 15 scanner tests |
| A burst of file-system events exhausts memory or triggers a scan storm | Events are counted, not queued; one scan per folder after 5 s quiet / 60 s max, ≥ 30 s apart; ≤ 64 watchers; registration back-off | `A_burst_of_events_is_coalesced_into_one_scan_after_the_folder_is_quiet`, benchmark (1,000,000 events) |
| A run applies a change twice, or an undo overwrites a user's later edit | Cursor committed with each batch; conditional apply (stale) and conditional undo (kept, reported) | `AutomationRecoveryTests` (real process kills), `Undo_is_idempotent_and_never_overwrites_later_changes` |
| Work runs while the user believes ArchiveX is closed | No Windows service, scheduled task or background process; schedules run only while ArchiveX runs | packaging check (no new executable), code review |

Residual: a user who can write the library database can store any rule — the same trust as for the rest of the catalog (rules still
cannot leave the six metadata actions). Folder watching keeps one directory handle open per watched fixed folder while ArchiveX runs.

## 18. Device sync and the opt-in LAN boundary (Phase 16)

Phase 16 adds the first network feature (ADR-124 … ADR-126) and a new file-based input (portable packages, ADR-120). New assets: the
device identity and LAN key (`<data>\device\`), pairings, received packages and staged transfers. New boundaries:

| # | Boundary | Untrusted input | Controls | Tests |
|---|---|---|---|---|
| B12 | Package file → importer | every byte of an `.axmeta` (it may be hand-made) | private owned copy (links refused), full strict validation before any change (sizes declared and actual, order, duplicates, references, types, value rules shared with user input, folder-relative paths only), version check first, SHA-256 re-checked before apply, smart filters parsed by the Phase 12 reader (data, never code), parameterized SQL only | `PortableMetadataTests` (8 damaged/malformed kinds, newer versions, own package), `Schema10MigrationTests` |
| B13 | LAN peer → ArchiveX (receiving) | TCP connections, TLS handshakes, frames | listener only during a user-started session; ≤ 4 connections; TLS 1.2/1.3 with mutual keys; unpinned keys refused outside a pairing window (≤ 3 attempts); frames ≤ 256 KiB + 64 with timeouts; allowlist of two offers after `Hello`; fixed-field JSON | `LanSecurityTests` |
| B14 | Paired peer → inbox / destination folder | metadata packages; file offers and bytes | inbox: size and count limits, free-space check, owned folder, SHA-256, package origin must equal the peer; files: receiver approval with destination, plain names, plan checksum, staging in an owned folder, offsets checked, SHA-256 before finalize, rename by handle without replacing, never into the data folder | `FileTransferTests`, `LanSecurityTests` |
| B15 | ArchiveX → LAN peer (sending) | the peer's identity | connection only to a typed address, key pin checked before any data, sender files opened by handle without following links | `A_device_presenting_another_key_than_the_pinned_one_is_refused` |

§3's statement "there is no network code" no longer holds: `ArchiveX.Infrastructure.Sync.Lan` opens TCP sockets, and only there. No other
component gained network access; the Phase 14 automation source scan still finds none in automation code.

### 18.1 Threats and controls

| Threat | Control (or accepted residual risk) | Evidence |
|---|---|---|
| **Rogue LAN peer** connects while receiving | Handshake refused unless its key is pinned, or the session allows pairing and attempts remain; even then only the pairing exchange runs; any other frame closes the connection | `An_unpaired_device_cannot_open_a_session_or_deliver_anything`, `Incompatible_versions_oversized_and_unknown_frames_…` |
| **Device impersonation** (another machine at the paired address) | Peer key must equal the pinned SHA-256 of its public key on both sides; device id in `Hello` must match the pinned entry | `A_device_presenting_another_key_than_the_pinned_one_is_refused` |
| **Man in the middle** during pairing | Commitment + nonces + both key pins → 6-digit code shown on both devices; both users must confirm; ≤ 3 attempts per session. Residual: 10⁻⁶ guessing chance per attempt; users who confirm without comparing defeat it (UI says so) | `Pairing_needs_matching_codes_confirmed_on_both_devices`, `A_declined_pairing_…`, `Pairing_is_refused_…too_many_attempts` |
| **Man in the middle** after pairing | TLS with pinned keys on both sides; no fallback, no unauthenticated mode, `RequireEncryption` | tests above; `Metadata_sent_over_the_LAN_is_encrypted…` (relay capture contains TLS records only, no package bytes or names) |
| **Replay** of captured traffic or offers | TLS session keys and record sequence numbers; random transfer and package ids; a completed transfer or an already received package offered again is refused | `A_completed_transfer_offered_again_is_refused_…` |
| **Malicious manifest / records** | Strict reader and validator (B12); nothing changes before a complete pass | `A_damaged_or_malformed_package_is_refused_before_anything_changes` |
| **Path traversal** (relative paths, file names in offers, staging names) | Package paths must be plain relative paths and are only joined with a user-mapped registered root and checked with `PathPolicy.IsWithin`; offer names must be plain names (`PathPolicy.IsSafeName`, no `.archivex-` prefix); staging and finalize through `OwnedDirectory` | malformed-package case `path-traversal`; receiver name validation |
| **Unauthorized file requests** | No protocol operation reads a file or lists a folder on the receiving or sending side; the sender sends only files its user planned and approved | protocol allowlist; `Without_approval_nothing_is_written_…` |
| **Remote request silently authorizes file operations** | Every offer — new or resumed — needs the receiving user's approval and destination; offers are declined when the page is closed | `Without_approval_nothing_is_written_…`, `DeviceSyncViewModelTests` |
| **Oversized messages / zip bombs** | Frame limit before allocation; package manifest/record/entry limits on declared and actual sizes; inbox ≤ 20 × 2 GiB with free-space check | `Incompatible_versions_oversized_…`, PORTABLE_FORMAT.md §4 |
| **Resource exhaustion** (connections, slow peers, idle sockets) | ≤ 4 connections (extra closed at once), handshake 15 s, per-frame timeouts, session expiry; one operation per connection | `A_peer_that_sends_nothing_is_disconnected_…` |
| **Transfer interruption / crash** | Journal per file, flush-then-record offsets, resume, start-up recovery; unverified data never leaves staging | `An_interrupted_transfer_resumes_…`, `A_receiver_killed_at_any_stage_…` (5 stages) |
| **Checksum mismatch** (changed source, damaged data) | SHA-256 of the staged bytes on disk must equal the plan; mismatch → discarded, reported; changed sources skipped by the sender | `Bytes_that_do_not_match_the_planned_hash_…`, `A_source_changed_after_planning_…` |
| **Malformed protocol frames** | Unknown type, wrong order, bad JSON, out-of-range values → connection closed; the listener keeps serving others | `Incompatible_versions_oversized_and_unknown_frames_…` |
| **Pairing-code brute force** | One code per exchange, both users confirm, ≤ 3 attempts per session, session time-limited | `Pairing_is_refused_…too_many_attempts` |
| **Network exposure after disabling LAN** | Disabling stops the listener and closes every connection; no socket while disabled or idle; identity reset and shutdown close everything | `With_LAN_transfer_disabled_or_idle_…`, `Starting_every_service_of_the_composition_…`, real-app walk (OS socket table) |
| **Sensitive metadata leakage** | Private categories off by default and counted in the preview; folder-relative paths; packages written only where the user chooses; LAN payloads only to paired devices over TLS; no telemetry; logs contain ids and counts, never names or paths of package contents | `Default_categories_leave_out_…`, PRIVACY.md |
| **Copied data folder** acting as a second instance of a device | DPAPI-bound identity → copied state blocks sync; own-identity packages and same-identity peers refused | `A_copied_identity_is_detected_and_blocks_LAN_transfer`, `A_package_from_this_device_is_refused` |
| **Tampered device folder** (pairings, key) | DPAPI-protected files: tampering makes them unreadable → nothing trusted, key replaced | `PairingStore`/`LanKeyStore` behaviour; residual below |
| **Destination swap** (junction placed in the destination during a transfer) | Destination opened as an owned folder (pinned chain, no links below), staging and rename by handle | Phase 9 `OwnedDirectory` tests |

### 18.2 Residual risks (accepted)

* Malware running as the same Windows user can read DPAPI-protected keys and act as the device — out of scope since Phase 9.
* File packages are not signed; anyone can hand-craft one with any claimed origin. The review shows the origin as claimed; the import
  still needs review and decisions, and never touches files.
* A compromised **paired** device can offer packages and files at will while a session runs; both still need review and approval.
* No two-physical-device test yet; behaviour of real Wi-Fi networks, firewalls of third parties and public networks is untested.
* The default device label is the computer name (visible to paired devices and in packages) until the user changes it.
* TLS implementation and cipher choice are Windows SChannel's (TLS 1.2 or 1.3, as negotiated); weak ciphers are whatever the OS still
  enables for TLS 1.2.

## 19. Plugins: a new trust boundary (Phase 17)

Phase 17 lets ArchiveX run code written by others (ADR-128 … ADR-135). The full model, with every control's level and the residual risks,
is in [PLUGIN_SECURITY.md](PLUGIN_SECURITY.md); this section maps it into the threat model. New assets: the plugin registry
(`plugins\registry.json`, grants and file hashes), installed plugin code, each plugin's data folder, plugin labels in the catalog.

| # | Boundary | Untrusted input | Controls | Tests |
|---|---|---|---|---|
| B16 | Package file → installer | every byte of an `.axplugin` and its manifest | private copy before inspection; ZIP walked with counted sizes (entry, total, ratio, count, depth); conservative entry names; allowed file types; SDK copy refused; strict manifest v1 (64 KiB, depth 8, no unknown/duplicate fields, typed values, safe display text, reserved ids); SHA-256 per file re-checked after extraction and before every start; no code runs | `PackageTests`, `ManifestTests`, `LifecycleTests` |
| B17 | Plugin host process → ArchiveX | frames, JSON, labels, export text from code ArchiveX does not trust | anonymous pipes; Hello with real process id; closed operation set; size limits before allocation; fixed DTOs; request ids; deadlines and process termination; `PluginOutputValidator` before anything is stored or written; parameterized SQL only | `FailureIsolationTests`, `GateTests` |
| B18 | Plugin code → the PC | arbitrary .NET and native code inside the host | per-plugin AppContainer with no capabilities (no network, no user files, catalog, vault, registry file or other plugins' data), Low integrity, job object (memory, kill on close, UI limits), child processes blocked, minimal environment, no diagnostics endpoint | `ContainmentTests` (token and job read from outside; probes from inside) |
| B19 | ArchiveX → plugin (what it is given) | — | `PluginGate`: enabled, compatible, extension declared, each permission declared **and** granted, at session open and every call; `CatalogItem` never carries paths, content, descriptions or GPS; tags only with `catalog.tags.read` | `ContainmentTests`, `GateTests`, `ExamplePluginTests` |

### 19.1 Threats and controls

| Threat | Control (level) or residual risk | Evidence |
|---|---|---|
| **Malicious package** (traversal, absolute/drive paths, ADS, device names, links) | Entry-name rules, extraction only into a new staging folder with a path check, tree verification refusing reparse points (contract validation) | `Unsafe_entry_names_are_refused`, `A_junction_inside_an_installed_folder_is_refused` |
| **Decompression bomb / oversized package** | Sizes counted while decompressing; ratio, entry, total and count limits (contract validation) | `Decompression_bombs_are_refused…`, `Packages_that_expand_beyond…` |
| **Hostile manifest** (huge, deep, duplicate fields, unknown fields, type confusion, CLR type names) | Strict bounded parser; nothing is instantiated in ArchiveX from a manifest (contract validation) | `ManifestTests` |
| **DLL loading risks / dependency confusion** | Entry assembly must be a root file of the package; dependencies resolve only from the plugin's folder; the SDK always from the host and never from a package (refused); native DLLs by name not resolved from the package; host runs in the AppContainer (OS) | `A_package_carrying_the_sdk_is_refused`, host load context |
| **Plugin impersonation** (claims to be first-party or another publisher) | `archivex*` ids reserved; publisher shown as unverified claim; no signing infrastructure (**residual:** authorship is not verified) | `Ids_that_look_first_party_are_refused` |
| **Update substitution** (a different package as "update") | Same id only, newer version only, preview shows the change, grants never grow, integrity re-checked; the old version stays on failure | `Duplicate_ids_are_updates_only…`, `A_failed_update_leaves_the_installed_version_untouched…` |
| **Permission escalation** | Gate at the boundary; enable requires all required and only declared grants; tampered grant lists cannot make undeclared calls (application authorization) and the OS limits what the code can reach anyway | `Each_refusal_reason_is_reported`, `A_declared_but_ungranted_permission_is_refused…`, `An_undeclared_extension_is_refused…` |
| **Unauthorized catalog / file access** | No connection or SQL handed out; AppContainer denies the database, data root and user files (OS) | `The_plugin_cannot_read_user_files_the_catalog_or_other_data_folders` |
| **Network exfiltration** | No network capability (OS). **Residual:** DNS name resolution not separately verified (PLUGIN_SECURITY.md §8) | `The_plugin_has_no_network_access` |
| **Crash, hang, memory exhaustion, protocol abuse** | Process isolation, deadlines, job memory and GC heap limits, frame limits; runs discard partial results (process-level containment) | `FailureIsolationTests` |
| **Crash storms** | Quarantine after 3 failures in 10 minutes; no automatic restart; runs are not retried | `Repeated_failures_quarantine_the_plugin` |
| **Oversized IPC payloads** | Announced length checked before allocation; process ended | `Misbehaving_plugins_are_contained(huge)` |
| **TOCTOU** (package swapped after preview, files changed after install) | Private copy + SHA-256 at extraction; per-file hashes verified before every start | `A_package_swapped_after_inspection_is_not_extracted`, `Files_changed_after_installation_stop_the_plugin_from_running` |
| **Shared runtime authority** (one plugin reading another's data) | One AppContainer SID per plugin; data folders granted only to their own SID (OS) | read of another plugin's state file denied |
| **Sensitive logging** | Logs and failure history carry codes only; plugin exception messages are never stored; non-code details become `redacted` | `Plugin_exception_text_never_reaches_the_failure_history`, `Failure_details_are_redacted_to_tokens` |
| **Plugin-data removal deleting user data** | Removal deletes only the plugin's code folder, its data folder, its labels and its profile; never items or files | `Removal_keeps_data_on_request_and_never_touches_user_items`, `Removing_one_plugin_with_data…` |
| **In-process authority** | Not applicable: no in-process plugin mode exists (ADR-130) | architecture test: the app loads no plugin assembly |

The level of each protection is stated in PLUGIN_SECURITY.md §4–§5; contract validation and application authorization are not presented as
operating-system isolation, and vice versa. Packaged (MSIX) plugin behavior was not exercised in Phase 17 (no package was installed).

## 20. Accessibility and localization (Phase 18)

Phase 18 adds no new trust boundary and no new input from outside the PC. What it touches:

| Concern | Control | Tests |
|---|---|---|
| Accessible names carry user data to assistive technology | Only what is visible anyway (file, tag, collection, device names); no keys, tokens, passwords or LAN secrets in any name or help text; untrusted names keep `UntrustedText.ForDisplay` (bidi and control characters shown as markers), also inside composed names | `AccessibilityPresentationTests.Untrusted_names_in_accessible_labels_cannot_reorder_text` |
| Translated format strings crash or garble messages | Format items must match exactly between languages; every value formats with hostile arguments (braces, quotes, RTL text, long text); no bidi/invisible characters in resources | `LocalizationQualityTests` |
| Keyboard or screen-reader path skips a safety step | Same dialogs and gates for every input: consequential confirmations default to Cancel; plugin install shows identity and permissions and enables nothing; permission dialog locks required permissions; sync import needs a decision per conflict; shortcuts are ignored while a dialog is open; picker paths are only what the user typed | keyboard walk (ACCESSIBILITY.md §5), existing dialog and gate tests |
| Announcements leak data into logs | The announced text is never logged (activity, kind and length only) | code review; walk log |
| Development-only tooling in a release | Axe.Windows lives only in `tools/` (not in the solution, never packaged); the pseudo-localization build refuses `ArchiveXPackage=true`; the release package check is unchanged | release run (PROGRESS.md) |

Residual: messages of some internal exceptions are shown untranslated (LOCALIZATION.md §9) — a usability gap, not a disclosure (they
contain no paths or secrets beyond what the user selected).

## 21. File operations: ArchiveX changes user files (Phase 19, ADR-143 … ADR-148)

Phase 19 is the first phase in which ArchiveX moves user files and sends them to the Recycle Bin. The boundary:

- **Authorization.** Only a plan the user previewed and approved runs; the job executes exactly the stored rows (an unapproved or
  discarded plan is refused). Nothing is triggered by a scan, a watcher event, an automation rule, a plugin or a sync package.
- **No overwrite, no permanent delete.** Renames never replace; staging files are created new; the file-system contract
  (`IFileOperationFileSystem`) has no overwrite, recursive delete or delete of a user file — only the Recycle Bin, and only on local fixed
  drives (removable and network drives keep the original). The one permanent delete, `DeleteOwnFile`, refuses links and any file whose id
  is not the one ArchiveX recorded for its own staging file or verified copy.
- **Identity, not paths.** Probes, opens, renames and roll-back deletes use handles opened with `FILE_FLAG_OPEN_REPARSE_POINT` and compare
  file ids read through them; a destination link/junction is refused; source links are skipped; cloud placeholders are not recalled;
  destinations inside the data folder or vault are refused as written and resolved. Residual time-of-check/time-of-use windows are
  listed in FILE_OPERATIONS §8 (staging created by path; the shell's Recycle Bin call takes a path).
- **Verification before removal.** A source is removed only after its copy verified by SHA-256 on an independent re-read and both the copy
  (file id) and the source (size, write time, file id) were re-checked. Duplicate clean-up re-hashes both copies right before removal.
- **Plugins, automation, sync** cannot reach the file-operation types (architecture test `FileOperationBoundaryTests`); automation keeps
  its six metadata actions; the plugin host gains nothing.
- **Mark-of-the-Web** travels with copies (zone ≥ Internet is written to the copy), so a copied download does not lose its origin.
- **Tests never use the real Recycle Bin** and refuse paths outside their temporary directory.

## 22. Power tools (Phase 20, ADR-151 … ADR-154)

- **No new trust boundary.** Rename and undo are file operations of §21: only the UI's plan → preview → approve flow reaches them; the
  executor and its no-replace, identity-checked, handle-based rename are unchanged. Plugins, automation rules and device sync reference
  none of the Phase 20 types (architecture test); rules keep their six metadata actions; plugin labels cannot select, authorize or
  start a rename, move or delete.
- **Templates are data.** A closed token set with validated arguments; date formats can produce only digits and `- _ .` and spaces;
  literal text refuses `\ / : * ? " < > |` and control characters; every resulting name passes the path policy (reserved device names,
  trailing dot/space, 255-character components, total length). A name can therefore never contain a separator, a stream or a traversal.
- **Undo never trusts stored paths alone.** It is a new plan whose rows are made only for a file with the recorded file id, size and
  write time that is still catalogued at the operation's path, whose old name is free; the executor checks again before each rename.
  A file replaced, edited or moved since is left alone (tests: replaced with same size and time, edited, moved away, old name taken,
  changed after the undo preview). Newer data is never overwritten.
- **Imported presets cannot carry code.** Strict reader: unknown properties, unknown versions, comments, oversize (256 KB) and deep
  documents are refused as a whole; enumerations are closed lists; destinations must pass the path policy and are re-validated by the
  planner when used; applying a preset only fills a dialog. Tests try `$type`, `script`, `onRun`, `{exec:…}`, device paths, `replace`
  conflict policies, SQL-like strings and traversal paths.
- **Remaining windows** are those of §21 / ADR-147 (staging by path, shell Recycle Bin by path); Phase 20 adds none (a rename is one
  handle-based call). Case-only renames rely on NTFS case-insensitive name comparison; on a case-sensitive directory the planner's
  collision checks are conservative (they treat names differing only in case as the same).

## Check #2 remediation (2026-11-28)
Security-relevant fixes, each enforced at the backend boundary: plugin export type allow-list and Mark-of-the-Web (CHECK2-002);
plugin gate re-check after waiting for a host (CHECK2-009) and no inherited grants across publishers (CHECK2-010); LAN transfer-offer
size bounds (CHECK2-008); Mark-of-the-Web on vault copy-outs and LAN-received files (CHECK2-006); device-namespace prefixes in any
separator mix and Unicode spaces kept in names (CHECK2-021, CHECK2-022); no executable extension by rename (CHECK2-023); bidi
neutralisation in file-operation previews (CHECK2-017). Round 2 (same day): sync base claims checked against an export ledger (CHECK2-007, schema 14); worker and plugin host fail closed
(CHECK2-012, CHECK2-028, ADR-160); a received file must match the item it joins (CHECK2-019); LAN session limits (CHECK2-026); reserved
device names refused as plugin ids; diagnostic redaction of relative paths and quoted names (CHECK2-030). See [CHECK_2_REMEDIATION.md](audits/CHECK_2_REMEDIATION.md).

## Folder exclusions and protected locations (ADR-171)

A registered folder may now contain ArchiveX's own folders and Windows' folders (for example `C:\`). This replaces the earlier rule
that registration refused any overlap with the data folder or vault; a folder *inside* them is still refused.

| Threat | Mitigation | Evidence |
|---|---|---|
| ArchiveX catalogues its own database, vault or plugin sandboxes | Always left out by the scanner and the watcher; not a setting | `FolderExclusionScanTests` |
| A file operation changes a Windows or application file | Planner refuses; the executor's file system asks again before every write, including resume and roll back | `ProtectedFolderOperationTests`, `PathProtectionTests` |
| Protection bypassed through a junction, `subst`, 8.3 name or loopback share | Written path, resolved path and folder identity chain are all checked | `PathProtectionTests` |
| Another folder takes an excluded folder's path and is treated as excluded, or its content is indexed | Exclusions carry the folder's file id; a different folder is left unscanned until confirmed | `FolderExclusionScanTests.Another_folder_at_an_excluded_path_…` |
| Excluding a folder loses files or metadata | Catalog only; items are marked, not deleted | `FolderExclusionTests` |
| Vault or export written into a system folder | Refused | `ProtectedWritePathTests` |

Residual: LAN receive does not use this policy yet (separate issue). Volumes without file ids (FAT, some shares) are decided by the
resolved path. Only the running Windows installation's folders are critical.
