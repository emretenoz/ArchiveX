# Releasing ArchiveX

Current planned release: **1.1.1** (package version `1.1.1.0`; About text fix. 1.1.0: folder exclusions, ADR-171, schema 17. 1.0.0 was released on 2026-12-14, ADR-170;
LAN transfer hidden until the two-PC test). Before it: 0.2.0-preview (`0.2.0.0`, development bump during the Check #2
remediation, CHECK2-018). The last distributed preview was 0.1.0-preview (`0.1.0.0`); the examples below still use its numbers. Preview builds are not production-ready;
a working package does not change that.

## 1. Version policy

One source of truth: `Directory.Build.props`.

| Property | 0.1.0-preview | Meaning |
|---|---|---|
| `ArchiveXVersionPrefix` | `0.1.0` | Major.Minor.Patch. Each part 0…65535 (MSIX limit), no leading zeros |
| `ArchiveXVersionSuffix` | `preview` | SemVer pre-release label; empty for a final release |
| `ArchiveXPackageRevision` | `0` | MSIX fourth field |

Derived, never set anywhere else (tests enforce it):

| Consumer | Value | Example |
|---|---|---|
| `InformationalVersion` (About page, logs, diagnostics) | prefix[-suffix][+commit] | `0.1.0-preview+67deb2fd` |
| `AssemblyVersion` | prefix.0 | `0.1.0.0` |
| `FileVersion` | prefix.revision | `0.1.0.0` |
| MSIX `Identity/@Version` | prefix.revision | `0.1.0.0` |
| Release artifacts | `ArchiveX_<package version>_x64_<signing>.msix` in `artifacts\<informational version>\` | |

Rules:
- MSIX cannot express pre-release labels, and Windows orders packages only by the four numbers. Therefore **every build
  shipped to anyone must have a higher package version than the previous one**. A final `0.1.0` after `0.1.0-preview`
  needs either `ArchiveXPackageRevision=1` (package `0.1.0.1`) or the next patch (`0.1.1`). Never reuse a package
  version for different bits.
- SemVer ordering is used inside the app (`AppVersion`): `0.1.0-preview < 0.1.0 < 0.1.1-preview`.
- Version overrides on the command line (`-VersionPrefix`, `-VersionSuffix`, `-PackageRevision` of
  `Build-ArchiveXRelease.ps1`) exist for controlled test fixtures (for example the upgrade fixture `0.0.9`). They are
  validated and recorded as `versionOverridden: true` in `release-manifest.json`; do not use them for releases.
- The commit id comes from `git` (`SourceRevisionId`); the release script refuses to run outside a git checkout and
  records whether the working tree had uncommitted changes. Release builds must come from a clean, committed tree.

## 2. Release pipeline

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\release\Build-ArchiveXRelease.ps1 [-SigningThumbprint <thumbprint>]
```
Produces `artifacts\<version>\`:
- `ArchiveX_<pkg>_x64_<unsigned|dev-signed|signed>.msix`
- `RELEASE_NOTES.md` (copied from `docs/release-notes/<version>.md`)
- `release-manifest.json` (versions, commit, dirty flag, SDK, publisher, package family name, signing kind, test totals,
  artifact sizes and SHA-256)
- `SHA256SUMS.txt` (`sha256sum` format; also covers `release-manifest.json`)

Checklist for an actual release: `docs/RELEASE_CHECKLIST.md`. Packaging details and signing: `docs/PACKAGING.md`.

## 3. Release notes

Each version gets `docs/release-notes/<version>.md`, written from the actual commits (`git log <previous>..HEAD`) and
`docs/PROGRESS.md`, never from plans. A test requires notes for the version in `Directory.Build.props`.

## 4. Update strategy

### What exists now (0.1.0-preview)
- **No automatic update check and no updater.** ArchiveX makes no internet calls (its only network use is the opt-in LAN transfer between paired devices). The About section says so instead of
  showing an invented "up to date".
- Updating = installing a newer package (double-click the `.msix` or `Add-AppxPackage`). Windows replaces the program
  files in place; the library in `%LOCALAPPDATA%\ArchiveX` is outside the package and is not touched by the installer.
- Windows refuses to install a **lower** package version over a higher one unless explicitly forced
  (`-ForceUpdateFromAnyVersion`); that is the platform's downgrade protection.

### Safety on the data side (implemented, ADR-056)
At every start, before the database is opened, `DataCompatibilityService` reads `<data root>\archivex-data.json`
(written after every successful open: last and highest ArchiveX version, schema version, data format, history).

| Situation | Result |
|---|---|
| New data folder | Created normally |
| Library without a record (pre-Phase-7 data, or record deleted/damaged) | Opened; record created. The migration runner's schema check still applies |
| Same version | Opened |
| Newer ArchiveX than ever used here | Opened; pending migrations run after a verified backup (`library\backups\`) |
| Older ArchiveX, same schema and data format | Opened ("compatible downgrade"), logged, shown in About |
| Older ArchiveX, newer schema **or** newer data format | **Not opened, nothing changed** — not even a scheduled restore. The dashboard explains which version wrote the data and which version is needed |

Independently, `MigrationRunner` never modifies a database whose schema is newer than the build knows, or whose applied
scripts differ from the shipped ones (checksums).

Update failures are explained: a refused data folder shows the reason on the dashboard and in Settings → About; a failed
migration leaves the pre-migration backup in `library\backups\`; package installation errors come from Windows with an
HRESULT and an activity id (`Get-AppPackageLog -ActivityID …`).

### Future update paths (not implemented; need a trustworthy channel first)
1. **App Installer file** (`.appinstaller`) hosted over HTTPS with a production-signed package: Windows checks for
   updates itself (on launch or periodically) and verifies the signature; no updater code in ArchiveX.
2. **Microsoft Store** (requires the `unvirtualizedResources` justification) or **winget** manifest pointing to a
   signed release asset.
3. Optional in-app "check for updates" only after 1 or 2 exist: it must verify the publisher signature and a
   checksum from a trusted source, must never download silently, and must never apply an update itself.
None of these is used while packages are development-signed.
