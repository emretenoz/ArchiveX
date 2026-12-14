# Device sync and portability (Phase 16)

Status: implemented on branch `phase-16-device-sync-portability` (2026-11-21). Decisions: ADR-119 … ADR-127. Format:
[PORTABLE_FORMAT.md](PORTABLE_FORMAT.md). Threats: [SECURITY.md §18](SECURITY.md). Data leaving the device: [PRIVACY.md](PRIVACY.md).

ArchiveX moves **metadata** and, separately, **files** between the user's own Windows PCs. There is no cloud service, account, relay,
discovery broadcast, telemetry or background synchronization. Everything is started, previewed and approved by the user, and every step
can be cancelled and recovered.

| Workflow | What moves | What it never does |
|---|---|---|
| **Export metadata** (file) | An `.axmeta` package the user saves anywhere | Copy, open or change a library file; send anything over a network |
| **Import metadata** (file or LAN inbox) | Changes to this catalog, after review and conflict decisions | Copy files; scan or register a folder of the other PC; delete anything permanently |
| **LAN transfer** (opt-in) | A metadata package into the receiver's inbox; pairing | Listen while off; accept unpaired keys outside a pairing window; read files on request |
| **Transfer files** (LAN, opt-in) | Copies of the selected files, after both users approve | Delete or move a source; overwrite a file; present unverified bytes as a file |

## 1. Identities (ADR-119)

| Identity | What it is | Where |
|---|---|---|
| Device identity | 128 random bits (OS CSPRNG) + user-editable label + export sequence | `<data>\device\identity.json` |
| LAN key | ECDSA P-256 key + self-signed certificate; peers pin the SHA-256 of its public key | `<data>\device\lan-key.bin` (DPAPI) |
| Pairings | Paired devices: id, label, pinned key, date | `<data>\device\pairings.json` (DPAPI) |
| Catalog item/tag/collection ids | Logical record ids (UUIDv7), kept across devices | catalog |
| Storage identity (Phase 15) | Volume serial/GUID, folder file id | catalog (`Sources`) |

No hardware, serial number, MAC address or account is used. The identity file holds a *binding*: 32 random bytes protected with DPAPI for
the current Windows user, plus their hash with the id. When the data folder is copied to another PC or account, DPAPI cannot unprotect the
binding: the identity is reported as **copied**, and export, import, pairing and receiving stay blocked until the user creates a new
identity (the old id is kept as *previous*; the LAN key and pairings are discarded). A package whose origin is this device or one of its
previous identities is refused (it is either the device's own export or a copied installation). The device folder is not part of catalog
backups, so a restore never brings back an old identity or a revoked pairing. Reinstalling with the same data folder keeps the identity;
a new data folder is a new device.

## 2. Export (ADR-122)

1. Scope (whole catalog, favorites, a collection with its sub-collections, a tag) — the Phase 12 query model; plus explicit selections in
   the API.
2. Categories: descriptions, favorites, tags, collections, smart collections, folder-relative locations, deletions (default on); full
   folder paths, media facts, photo locations, extracted text (default off, marked *private*).
3. Exclusions: folders, file types, collections (with sub-collections), unavailable items — counted in the preview.
4. Preview: item, tag, collection and folder counts, items left out, privacy notes (how many items carry extracted text or GPS), the
   statement that no file is copied.
5. Export → temporary file → read back and validated completely → renamed into place (no overwrite unless the user confirmed it in the
   save dialog). Cancellable at every page of 500 items.

Dependency expansion adds **definitions only**: the tags and manual collections the selected items use, the ancestors of those
collections (so the hierarchy stays intact), and the tags/collections that smart collections refer to. It never adds items. Items, tags or
collections created while an export runs are limited to the definitions already written, so a package is always self-consistent.

## 3. Import (ADR-121, ADR-123)

1. The chosen file is copied into ArchiveX's own `sync\imports\` folder (owned-folder rules, links refused) and validated completely; the
   review and the apply use only this private, hashed copy (a file changed after the review cannot be applied).
2. Analysis (no catalog change): every record is matched and compared; conflicts are stored with the local and incoming values.
3. Review: counts (matched, new, changed, identical, older, merged, deletions offered, unusable), the folders of the other device with a
   mapping choice, options, and the conflicts in pages of 100, filterable by kind.
4. Every conflict needs a decision — keep this device's value, use the incoming value, keep both (tags and collections), or skip (asked
   again next time). Bulk decisions apply to all conflicts of the shown kind. Changing mappings or options analyses again.
5. Apply in batches of 500 records; each batch is one transaction together with the import's cursor. Every decision is re-derived from the
   current catalog with the same planner, so a record edited after the review is left alone and reported (*changed since review*).
6. Summary; the private copy is deleted. An interrupted apply (crash, cancel, error) becomes *interrupted* and resumes from its cursor.

### Matching an incoming item

Same id → a recorded earlier match → an alias the package lists → **a mapped folder** (the user mapped the other device's folder to a
folder registered here: the catalogued path `localRoot + relative path` with the same size) → a unique identical SHA-256 (option) →
otherwise a **metadata-only entry** (option, default on). A mapping is a lookup of paths already in this catalog: nothing is scanned,
opened or registered. Metadata-only entries have no physical copy, no availability ("Unknown") and their foreign locations are kept apart
(`SyncForeignLocations`), so nothing pretends a file is present; the database check reports them as metadata-only, not as damage.
A file transferred later attaches to the same item (§6).

### Conflict model (ADR-121)

Per field (name, description, favorite, tags, manual collections) and per tag or collection definition, the importer compares the local
value, the incoming value and two bases: the value this catalog last agreed on (stored per item in `SyncItemState`, per definition in
`SyncObjectState`) and the base the exporter sent. A side equal to a known base is unchanged since an agreement, so the other side wins
without loss; if both or neither are known bases it is a conflict — never "newest timestamp wins". When both values are known bases (each
side agreed with a different device), per-item *seen* maps (device → newest package sequence incorporated) decide; otherwise it stays a
conflict. Sets (tags, collections) with a common ancestor merge element by element (an element changed on one side keeps that change;
both changing the same element is necessarily the same change). Set fields are compared only over the tags and collections the package
defines, so a partial package never removes anything outside it. An older package from the same device (lower sequence than the one that
set the base) changes nothing. Tags with the same name are matched (the color difference is shown when there is no common base).

Deletions: tombstones are written by triggers for every deletion of a tag, a collection or an item. An incoming deletion of something
unchanged here is *offered* and applied only when "Apply deletions" is on (items go to the Trash, never a permanent delete); deleted there
but changed here, or deleted here but changed there, is a conflict. Collections with children are not deleted.

Determinism: the same package, catalog state and decisions give the same result (tests: repeated import, identical libraries, reverse
order of two packages, stale packages).

## 4. LAN transfer (ADR-124)

**v1.0:** hidden from the interface and turned off (ADR-170) until the two-PC test passes. Sections 4–6 describe the feature as
built; export and import by file (sections 2–3) are available.

* Off by default (`settings.json` `LanTransferEnabled`). While off, ArchiveX opens no listening socket and makes no connection (tested with
  the OS table of listening sockets of the process). Turning it on opens nothing either.
* Receiving: the user starts a session (duration 1–60 minutes, default 10; optionally *accept pairing requests*; optionally loopback only).
  One TCP listener on a port chosen by Windows, all interfaces (IPv4 and IPv6) or loopback; at most 4 connections; it closes when the
  session expires, is stopped, LAN transfer is disabled, the identity is reset, and on shutdown. The page shows the addresses to type on
  the other device; there is **no discovery** (no broadcast, mDNS or UPnP), no port forwarding, no firewall rule (Windows may ask the user
  once whether ArchiveX may use the network).
* Incoming pairing requests and file offers are answered only while the Devices & sync page is open; otherwise they are declined.

## 5. Pairing and the secure channel (ADR-125)

Every connection is TLS 1.2/1.3 (Windows SChannel through `SslStream`), with both sides presenting their LAN key. Device keys are
self-signed and are **not** trusted through any CA: certificate chain and name errors are expected and do not authenticate anything; the
pinned key does. Outside pairing, a key that is not pinned fails the handshake on both sides.

Pairing (initiator I connects to responder R, R's session allows pairing, at most 3 attempts per session):
1. TLS with both keys (accepted for this exchange only), `Hello` with protocol range, purpose, device id and label.
2. I sends `commit = SHA-256(nI)`; R sends `nR`; I reveals `nI`; R checks the commitment.
3. Both compute `code = SHA-256("ArchiveX-pair-v1", pinI, pinR, nI, nR, idI, idR) mod 10^6` and show it with the other key's fingerprint.
4. Each user confirms *codes match*; each side sends its decision; the key is pinned only when both confirmed.

A device in the middle has to present its own keys to both sides, so the codes differ unless it guesses (one in a million per attempt;
the commitment prevents choosing keys after seeing the nonce). Revocation removes the pin (open sessions with that device close; its next
handshake fails). *Renew LAN key* replaces the key and removes all pairings. A new identity removes both.

Sessions: after `Hello` the only operations a paired device can start are `MetaOffer` and `TransferOffer`; every other frame ends the
connection. Frames are `[length][type][payload]`, at most 256 KiB + 64 bytes, control messages are small JSON objects parsed into fixed
fields (no polymorphic deserialization). Timeouts: 15 s handshake, 60–120 s per frame, 5 minutes for a user's decision. Replay is
prevented by TLS (fresh keys per connection); offers carry random ids; a completed transfer offered again is refused.

## 6. File transfer (ADR-126)

Plan → Preview → Approve (sender) → Offer → Preview → Approve with destination (receiver) → Transfer → Verify → Finalize → Record.

* **Plan** (sender): for each selected item the copy to send (managed copy first, else an available referenced copy), checked now (links,
  cloud placeholders, offline and missing files are excluded with the reason) and hashed (SHA-256). The plan checksum binds the id, the
  files, sizes and hashes.
* **Receiver approval**: the offer shows the sender, the key fingerprint, the file list (first 20 + count), total size, name collisions
  and free space in the chosen folder, the verification policy and what cancelling means. The folder must exist, must not be a link and
  must not be ArchiveX's data folder; free space must cover the remaining bytes plus 64 MiB. A pairing never authorizes files; every offer
  (also a resume) needs approval.
* **Transfer**: one file after another, 256 KiB chunks, offsets checked; bytes go to `<destination>\.archivex-incoming-<id>\<n>.part`
  (owned folder, no links followed). Every 8 MiB the part file is flushed and the offset recorded in the journal.
* **Verify**: after the last byte the staged file is hashed from disk; only an exact SHA-256 match continues. A mismatch discards the
  bytes (the sender changed the file after planning, or the data was damaged).
* **Finalize**: rename into the destination under the first free name (`name (2).ext` …): an existing file is never overwritten.
* **Record**: the file becomes a referenced copy of the item the sender named when it exists here (for example a metadata-only entry
  from an import), otherwise a new item; the verified hash is stored for that size and time.
* Sources are never deleted or moved. A source that changed after planning (size or time) is skipped by the sender.

### Resume and recovery

The journal (`SyncTransfers`, `SyncTransferFiles`) records each file's state: Pending → Transferring → Received → Verified → Finalized →
Registered (or Failed/Skipped). A broken connection, a cancel, a full disk or a crash leaves the transfer *interrupted*; offering the same
plan again (the sender reloads it from its journal) resumes at the last flushed offset of each file — anything after it is truncated — and
skips verified files. At start-up, files that were verified are verified again, finalized and recorded; finalized files are recorded;
unverified bytes never leave the staging folder. *Discard* deletes the staged parts of an interrupted transfer.

## 7. Version domains (ADR-127)

| Domain | Version | Policy |
|---|---|---|
| Catalog schema | 10 | Additive migrations; a newer schema is refused untouched (ADR-056). |
| Portable format | 1 (`formatVersion`, `minReaderVersion`) | PORTABLE_FORMAT.md §7. |
| LAN protocol | 1 (range in `Hello`) | Highest common version; no common version → refused with a reason. |
| Transfer checkpoint | 1 | Journal rows in schema 10; a future change is a migration. |

## 8. Limits and resource bounds

Pages of 500 for export, analysis and apply (one transaction per batch); conflict pages of 100 (max 200 per request); package limits in
PORTABLE_FORMAT.md §4; inbox ≤ 20 packages, ≤ 2 GiB each; transfers ≤ 10,000 files; ≤ 4 connections; ≤ 3 pairing attempts per session;
frames ≤ 256 KiB; one transfer per connection; no retry loops (the user resumes). Measurements: PERFORMANCE.md §21.

## 9. Known limitations

* The **two-device LAN test on two physical PCs has not been performed** (no second authorized device was available). All LAN tests ran
  between two isolated installations on one PC over loopback (automated tests and the real-app walk); they are not a two-device test.
* Packet loss and Wi-Fi roaming cannot be simulated below TCP on loopback; the relay harness covers latency, bandwidth, sudden
  disconnects and restarts.
* A file package is not signed (integrity, not authenticity — PORTABLE_FORMAT.md §6).
* Metadata-only entries matched later by a scan of the same files (without a folder mapping) become a second item; map the folder before
  importing, or import again after scanning (the mapping then matches).
* Media facts and extracted text are imported only for metadata-only entries (a local copy is analysed locally).
* Smart collections that refer to a folder of the other device match nothing here (folder ids are not mapped inside filters).
* Pairing uses a typed address (no discovery). Windows Firewall may ask once for permission on a private network; on a public network
  the receiving side may be unreachable — by design ArchiveX adds no rule.
* Incoming offers need the Devices & sync page to be open.

## 10. File operations and sync (Phase 19, added 2026-11-28)

Phase 19 changes nothing in the portable format, pairing or transfers. A move keeps the item id and updates the location in place, so
metadata exported after a move still describes the same item; packages contain no file-operation journal and no new paths. A transfer's
incoming folder is not a destination file operations use on their own. The physical two-device LAN test (§9) is still open.

## Check #2 remediation (2026-11-28)
- **Export ledger (CHECK2-007, ADR-159 update, schema 14):** a package's base can no longer make an unexported local value look
  "unchanged"; such a case is a conflict.
- **Transfers:** offer sizes and their total are bounded (16 TiB, CHECK2-008); a received file joins the item the peer names only when
  its content matches (CHECK2-019); files received over the LAN carry Mark-of-the-Web (CHECK2-006).
- **Sessions (CHECK2-026):** the incoming-connection cap is reserved at accept; a repeated `FileDone` is a protocol error; revoking a
  pairing also closes sessions this device opened; unprompted inbox packages are bounded by total size (4 GiB) as well as count (20).
- Not verified between two real PCs (docs/audits/CHECK_2_HANDOFF.md §10 D). See [CHECK_2_REMEDIATION.md](audits/CHECK_2_REMEDIATION.md).
- **Field-by-field review (CHECK2-007 round 3, ADR-161, schema 15):** the review lists every change it would make without a conflict
  (record, field, value on this device, value after the import), filterable by field; applying makes exactly those changes and the
  resolved conflicts. A record edited here after the review is left alone and reported; a review that was analysed again behind the
  screen is refused and reloaded (`review_revision`).
- **Per-peer agreements (RA-03, ADR-163, schema 16):** bases and the export ledger are kept per peer device. A package from a device
  compares only against what was agreed with that device; an export vouches only for the device it was sent to over the LAN (or made
  for, `ExportRequest.Recipient`; the page has no selector for it yet). A reply to a plain file export, or a package from a device never synced with, asks (conflict). The review lists
  every field Apply writes (new records in full, smart filters, placeholder details), values whole and neutralised; Apply makes only the
  changes the page has shown and never overwrites a record edited here while the import runs.
- **Files are unauthenticated (SR-04/SR-05, ADR-164):** only a package received over the authenticated LAN session from the paired
  device that wrote it uses (and moves) the agreements with that device. A package opened from a file, whatever device id it names,
  makes every difference a conflict and moves no agreement; the review says so. Review and Apply read the same reduced record (fields
  of declared categories only), "for every conflict shown" decides only loaded conflicts, and invisible characters are made visible.
- **Hostile-peer tests (CHECK2-026 round 3):** repeated FileDone, a pairing revoked during an outgoing transfer and the inbox total are
  exercised end to end over loopback TLS (`LanAdversarialTests`); still not a two-PC test (handoff §10 D).
