# Plugin security model (Phase 17)

Status: implemented on branch `phase-17-plugin-architecture-sdk`. Decisions: ADR-128 … ADR-135 in [DECISIONS.md](DECISIONS.md).
Developer guide: [PLUGIN_SDK.md](PLUGIN_SDK.md). Threat model of the rest of ArchiveX: [SECURITY.md](SECURITY.md).

ArchiveX can run code that someone else wrote. This document says exactly what protects you from that code, at which level each protection
works, and what it does **not** protect against. It avoids the word "sandboxed" without qualification on purpose: the protections below
are real and tested, but they are not absolute.

## 1. Summary

| Question | Answer |
|---|---|
| Can a plugin run without my approval? | No. Installing never runs plugin code; a plugin is disabled until you enable it with the permissions you choose. |
| Where does plugin code run? | Only in `ArchiveX.PluginHost.exe`, a separate process started in its own **AppContainer with no capabilities**, inside a job object. Never inside ArchiveX. |
| Can it read my files, the catalog or the vault? | Not by itself: Windows refuses (tested). It only sees the item metadata ArchiveX sends it under the permissions you granted. |
| Can it use the network? | No outbound or loopback connection is possible from the host (tested); DNS name resolution is not separately verified (§8). |
| Can it change my files or catalog? | No. It returns answers; ArchiveX validates them and stores only plugin labels (separate from your tags) or writes an export to the file you chose. |
| Can a crashing or hanging plugin damage my library? | No. ArchiveX ends the host at a deadline; a failed run keeps the previous labels and writes nothing partial (tested with real crashes and hangs). |
| Who made the plugin? | ArchiveX does not know. Packages are not signed; the publisher name is the plugin's own claim and is shown as unverified. |

## 2. Trust model and execution modes

| Mode | Status | Trust |
|---|---|---|
| **Out of process, AppContainer** | the only mode | Every plugin, including the two examples, is treated as untrusted third-party code. |
| In process ("trusted") | evaluated, **not implemented** (ADR-130) | Would run plugin code with ArchiveX's full authority. An interface boundary is not a security boundary for in-process .NET code (reflection, P/Invoke, file and network APIs remain available), so this mode could only be offered as "full trust", and ArchiveX has no first-party plugin that would need it. |

Because there is no in-process mode, no permission in this document depends on a plugin choosing to respect an interface.

## 3. Identity and provenance

| Concept | What it is | Verified? |
|---|---|---|
| Plugin id | Manifest `id` (`lower.case-name`); unique per installation; ids starting with `archivex` are refused | Format only |
| Plugin version | Manifest `version` (SemVer); updates must be newer | Format and ordering |
| Publisher | Manifest `publisher` text | **No** — shown as "stated by the plugin, not verified" |
| Package integrity | SHA-256 of the package and of every installed file | Yes: checked at install and before **every** start; a changed file stops the plugin (`IntegrityFailed`) |
| Authorship / signature | — | **No signing infrastructure exists** (no trust store, no certificate checks). Integrity detects change, not origin. |
| User trust decision | Your explicit install approval, then your explicit enable with grants | Recorded in `plugins\registry.json` |

## 4. Permissions and where they are enforced

Contract 1.0 has four permissions. There is no full-access, file-content, path, GPS, network or database permission.

| Permission | What the plugin can receive or do | Can it modify anything? |
|---|---|---|
| `catalog.items.read` | id, name, extension, ArchiveX's kind, size, added/modified time, favorite flag of the items in the run or export the user started | No |
| `catalog.tags.read` (optional in the examples) | additionally the tag names on those items | No |
| `labels.write` | return labels that ArchiveX stores as this plugin's labels | Only its own labels (separate tables, removable) |
| `export.write` | return text that ArchiveX writes to the file the user picked | Only that file, written by ArchiveX |

Enforcement points (all in the ArchiveX process):

| Point | Level | What it checks |
|---|---|---|
| Manifest parser | contract-level validation | known permissions only; each extension's needed permissions declared as required |
| `PluginService.EnableAsync` | application authorization | grants ⊆ declared and ⊇ required; trial start in the restricted host |
| `PluginGate.Check` at session open **and** at every call | application authorization | installed, enabled, not quarantined/awaiting approval, compatible, extension declared, permission declared **and** granted |
| `PluginGate.Restrict` | application authorization | removes tags without `catalog.tags.read`; paths, content, descriptions and GPS are never part of `CatalogItem` |
| `PluginOutputValidator` | contract-level validation | answers bounded and well-formed before anything is stored or written |
| AppContainer + job | **OS-enforced** | the host cannot reach around the SDK: no file, network, process or desktop access beyond the grants below |

Refused calls throw `PluginPermissionException` (reason shown in the UI), are logged without plugin text and are recorded as
`PermissionDenied`. Revoking a permission or disabling a plugin ends its host process at once; a call in progress fails as "disabled".

## 5. Operating-system restrictions of the host process

Applied by `PluginHostLauncher` (Infrastructure) and verified by `ContainmentTests` from outside (token and job read with Windows APIs)
and from inside (the fault plugin probes what Windows lets it do):

| Restriction | How | Verified |
|---|---|---|
| AppContainer, no capabilities | `CreateProcess` with `SECURITY_CAPABILITIES` (no `internetClient`, `privateNetworkClientServer`, library or device capabilities); one profile per plugin and data folder (`ArchiveX.Plugin.<hash>`) | `TokenIsAppContainer` = 1 |
| Low integrity | implied by the AppContainer token | integrity RID ≤ 0x1000 |
| File system | the plugin's SID is granted read/execute on its package folder and modify on its data folder; ALL APPLICATION PACKAGES read/execute on the public host copy (`plugins\runtime\<hash>`); nothing else under the data root | reading a user file, the catalog database, the data root, the registry and another plugin's data folder → `UnauthorizedAccessException`; writing outside its data folder → denied |
| Network | no network capability | TCP connect to a loopback listener fails; the listener sees no connection |
| Child processes | `PROC_THREAD_ATTRIBUTE_CHILD_PROCESS_POLICY` restricted | starting `whoami.exe` fails |
| Job object | kill on close, die on unhandled exception, 512 MiB commit per process, active-process limit, UI limits (clipboard, system parameters, display settings, global atoms, log-off) | host in job; ending the launcher ends the host |
| Memory | job limit plus `DOTNET_GCHeapHardLimit` (¾ of it): a runaway allocation becomes `OutOfMemoryException` in the host | fault plugin allocates until it fails; ArchiveX unaffected |
| Mitigations | extension-point DLLs disabled, no image loads from remote locations | applied at start |
| Handles and environment | exactly three inherited handles (pipes, NUL); minimal environment, `DOTNET_EnableDiagnostics=0` | by construction |
| Console | standard output is the protocol pipe; the host redirects `Console` to nothing before loading plugin code | a plugin that writes raw bytes to the pipe is ended (`ProtocolViolation`) |

## 6. Protocol and failure containment

Anonymous pipes only (no named endpoint); frames `AXPH` v1 with a closed operation set, request ids, size limits (16 MiB requests,
32 MiB answers), fixed DTO types (ADR-131). The process must identify itself with its real process id.

| Failure | Behavior | Test |
|---|---|---|
| Exception in the plugin | call fails `PluginError` (exception type name only; message dropped) | `Misbehaving_plugins_are_contained(throw)` |
| Exception during initialization | enable fails `InitializationFailed`; stays disabled; plugin text never stored | `Plugin_exception_text_never_reaches_the_failure_history` |
| Crash (`FailFast`) | `Crashed`; run discarded, previous labels intact | `A_crashing_plugin_fails_its_run_and_keeps_the_previous_labels`, mid-run variant |
| Hang (ignores cancellation) | ended at the deadline (`TimedOut`) | `A_hanging_plugin_is_ended_at_the_deadline` |
| Cancellation | Cancel frame, 2 s grace, then ended | `Cancelling_a_run_stops_a_cooperative_plugin_and_ends_an_uncooperative_one` |
| Invalid answer (unknown id, too many labels, control characters, NUL, broken surrogates) | `InvalidOutput`; nothing of it stored | theory cases, `GateTests` |
| Oversized answer / garbage on the pipe | `ProtocolViolation`; process ended before the payload is read | theory cases |
| Memory exhaustion | `OutOfMemoryException` in the host; ArchiveX unaffected | theory case `memory` |
| Repeated failures | 3 within 10 minutes → quarantined (disabled); no restart storm | `Repeated_failures_quarantine_the_plugin` |
| Data folder over 256 MiB | quarantined (`DataLimitExceeded`) | `A_plugin_exceeding_its_data_limit_is_disabled` |
| Failed export | destination unchanged; temporary file deleted | `A_failed_export_never_replaces_the_destination…` |
| ArchiveX exits or crashes | the job handle closes; Windows ends every host | `Ending_the_launcher_ends_every_host_process` |

After every failure test the full database check (`integrity_check`, foreign keys, search index) is clean.

## 7. Catalog and data safety

- Plugins never receive a SQLite connection or SQL. Item pages are read with fixed statements; plugin answers are parameters only.
- Labels go to `PluginLabelRuns`/`PluginLabels` (schema 11): pending until the run completes, then made current in one transaction; a
  failed, cancelled or interrupted run is deleted with its rows. Core tables are never written by plugin features.
- Plugin state (installed, enabled, grants) lives outside the catalog (`plugins\registry.json`): restoring a catalog backup never enables a
  plugin or grants a permission. Importing a portable metadata package never touches plugins.
- Removal never deletes user files or catalog items; with "remove data" it deletes only `plugins\data\<id>\`, the plugin's labels and its
  AppContainer profile.

## 8. Residual risks (what is not prevented)

| Risk | Why it remains | Mitigation |
|---|---|---|
| Reading what every AppContainer may read | Windows grants ALL APPLICATION PACKAGES read access to system folders, `Program Files` (including the .NET runtime) and parts of the registry | Nothing of the user's or ArchiveX's data is there; the host copy is public code |
| DNS lookups | Name resolution goes through the system DNS client service; this was not separately tested as an exfiltration channel | No capability for outbound connections is granted; treat DNS as an unverified side channel |
| CPU and disk time | No CPU quota; a plugin can be slow until its deadline | Deadlines (30 s per call), job memory limit, data folder limit, user can disable |
| Kernel or Windows vulnerabilities | An AppContainer escape would bypass §5 | Keep Windows updated; install plugins only from trusted sources |
| Malicious but "valid" answers | A plugin may return misleading labels or a misleading export | Labels are clearly marked with the plugin id and never replace tags; exports are written only where the user chose |
| Data the user grants | A plugin sees names, sizes, dates (and tags if granted) of the items it runs on, and could encode them in its labels or export | That is what the permission means; it is explained in the approval dialog. The plugin cannot send it anywhere itself. |
| Unsigned packages | No authorship check | Shown clearly; integrity is checked before each start |
| Same-user malware | Another program running as you can modify `plugins\` like any other user data | Out of scope (as for the rest of ArchiveX, SECURITY.md) |
| Packaged (MSIX) behavior | AppContainer creation from the installed package was not exercised (no MSIX was installed in Phase 17) | The design does not depend on the package folder (host copy under the data root); to be verified before release |

## 9. Privacy

Plugins add no telemetry and no network traffic. Logs contain plugin events as codes (`Plugin failure recorded: Crashed (exit-0x…)`),
never plugin text, item names or paths. Failure history in the registry is redacted to short codes (anything else becomes `redacted`).
Diagnostics exports do not include plugin data. See [PRIVACY.md](PRIVACY.md) §2g.

## Check #2 remediation (2026-11-28)
- **Export file types (CHECK2-002):** `fileExtension` must be one of csv, tsv, txt, json, jsonl, ndjson, xml, md, yaml, yml
  (`PluginManifestParser.AllowedExportExtensions`); the export service refuses any other destination itself; the output is written with
  Mark-of-the-Web (Internet zone); the save picker shows the real extension next to the plugin's format name.
- **Revoke while waiting (CHECK2-009):** the gate is checked again after a host slot is obtained and the session registered.
- **Publisher change (CHECK2-010):** an update whose manifest names another publisher inherits no grants, starts disabled and needs
  approval; the preview names both publishers. Publishers remain unverified (unsigned).
See [CHECK_2_REMEDIATION.md](audits/CHECK_2_REMEDIATION.md).

Round 2: hardening fails closed (ADR-160); device names (nul, con.x, com1…) are invalid plugin ids; the AppContainer profile folder
counts against the 256 MiB data limit (CHECK2-028).
