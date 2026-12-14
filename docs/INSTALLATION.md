# Installing, upgrading and uninstalling ArchiveX

Applies to **ArchiveX 1.1.0** (package `1.1.0.0`, file `ArchiveX_1.1.0.0_x64_dev-signed.msix` when development-signed), to 1.0.0, to **ArchiveX 0.1.0-preview** (package `0.1.0.0`, x64) and the steps also to **0.2.0-preview** (package `0.2.0.0`,
Check #2 remediation build; file name `ArchiveX_0.2.0.0_x64_dev-signed.msix`). The verification in §6 was performed for
0.1.0-preview only: 0.2.0-preview has **not** been installed on any machine yet. Preview software: keep your own backups.

## 1. Requirements and unsupported environments

| | |
|---|---|
| Supported | Windows 11 x64 (verified); Windows 10 x64 version 2004 (build 19041) or later (declared, **not tested**) |
| Not supported | Windows 10 before 2004, 32-bit Windows, Arm64 devices (no Arm64 package; x64 emulation untested), Windows Server, Windows S mode (sideloaded packages are blocked), devices whose policy blocks sideloading |
| Rights | No administrator rights to install the package itself (per user). Trusting the development certificate needs an administrator once |

## 2. Install (development-signed)

1.1.0 (like the earlier releases) is signed with the **development** certificate `CN=ArchiveX Development`. Windows installs it only on a
machine that trusts that certificate (`docs/PACKAGING.md` §3).

1. Trust the development certificate (elevated PowerShell, once per machine):
   ```powershell
   Import-Certificate -FilePath "<path>\ArchiveX-Development.cer" -CertStoreLocation Cert:\LocalMachine\TrustedPeople
   ```
2. Install: double-click `ArchiveX_1.1.0.0_x64_dev-signed.msix`, or
   ```powershell
   Add-AppxPackage -Path ".\ArchiveX_1.1.0.0_x64_dev-signed.msix"
   ```
3. Start **ArchiveX** from the Start menu.

Optionally verify the download first (from the artifact folder):
```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\release\Test-ArchiveXReleaseArtifacts.ps1 -Directory <artifact folder>
```

Typical errors: `0x800B0109` / "untrusted root" → step 1 missing; `0x80073D2B` → the package is unsigned (CI artifacts
are unsigned by design); `0x80073D06` → a newer ArchiveX is already installed (see §4).

## 3. Where ArchiveX keeps data (guarantees)

| Location | Content | Owner | Removed by uninstall? |
|---|---|---|---|
| `C:\Program Files\WindowsApps\ArchiveX_<version>_x64__b9jdka5tj480g\` | Program files (read-only, managed by Windows) | Windows | **Yes** |
| `%LOCALAPPDATA%\Packages\ArchiveX_b9jdka5tj480g\` | Windows' per-package state (package settings such as the language override, registry hives). No library data | Windows | **Yes** |
| `%LOCALAPPDATA%\ArchiveX\` (or `ARCHIVEX_DATA_DIR`) | `settings.json`, `archivex-data.json`, `library\archivex.db` (+ WAL), `library\backups\`, `library\preserved\`, `logs\`, `cache\thumbnails\`, `cache\open\` | You | **No** |
| Managed vault — `%LOCALAPPDATA%\ArchiveX\vault\` by default, or the folder you chose in Settings | `blobs\` (your imported files, read-only), `staging\`, `quarantine\` | You | **No** |
| Referenced folders | Your own files; ArchiveX only reads them | You | **No** (never touched) |
| Import originals | The files you imported from; never modified or deleted by ArchiveX | You | **No** |

Why the library survives: the package declares `desktop6:FileSystemWriteVirtualization=disabled`, so ArchiveX writes to the
real `%LOCALAPPDATA%\ArchiveX`, not into the package's private folder that Windows deletes (ADR-055). Packaged and
unpackaged builds use the same data folder.

Limitations of these guarantees:
- They hold for the Windows uninstall of the package. Deleting `%LOCALAPPDATA%\ArchiveX` yourself, resetting Windows,
  "Reset" in Settings → Apps for ArchiveX (resets only the package folder, which holds no library data — not verified),
  or a disk failure are outside them. ArchiveX keeps no copy of the vault anywhere else: **back up the vault yourself.**
- The thumbnail cache and `cache\open` are derived data and may be deleted by ArchiveX at any time.
- Logs are kept 14 days. Database backups are never deleted by ArchiveX.

## 4. Upgrade

Install the newer `.msix` over the old one (double-click or `Add-AppxPackage`). Windows replaces the program files; the
library stays where it is. At the next start ArchiveX:
1. reads `archivex-data.json` and recognises the upgrade (shown in Settings → About → Library data);
2. backs up the database to `library\backups\` before any schema migration, then migrates;
3. records the new version.

Close ArchiveX before upgrading (Windows may otherwise ask to close it).

**Downgrades:** Windows refuses an older package while a newer one is installed (`0x80073D06`). If you uninstall and
install an older version, ArchiveX opens the library only if it still understands its schema and data format; otherwise it
leaves everything unchanged and tells you which version is needed (ADR-056).

**Development → production:** a future production-signed ArchiveX will have a different package identity (another
publisher). Windows treats it as a different app; uninstall the development package and install the production one. The
library in `%LOCALAPPDATA%\ArchiveX` is used by both.

## 5. Uninstall

Settings → Apps → Installed apps → ArchiveX → Uninstall, or:
```powershell
Get-AppxPackage ArchiveX | Remove-AppxPackage
```
Windows removes the program files, the Start menu entry and `%LOCALAPPDATA%\Packages\ArchiveX_b9jdka5tj480g\`.
**Your library is kept** (table in §3). Reinstalling ArchiveX opens it again.

### Manual cleanup (only if you really want to delete your library)
This is permanent. Check first that you do not need the vault: it contains the only ArchiveX copy of every imported file.
1. Open the data folder (Settings → Data and diagnostics → Open data folder) and note the vault location shown under
   Settings → Managed vault (it can be outside the data folder).
2. Copy anything you want to keep.
3. Delete the vault folder and `%LOCALAPPDATA%\ArchiveX` yourself. Vault files are read-only by design; Explorer asks
   for confirmation.
ArchiveX has no "delete my library" button and the uninstaller never deletes it.

Remove the development certificate trust when you no longer test ArchiveX (`docs/PACKAGING.md` §3).

## 6. Installation verification performed for 0.1.0-preview

**Environment: the developer's Windows 11 Pro machine (10.0.26300, Turkish UI), not a clean VM.** No clean Windows VM or
Windows Sandbox was available (Sandbox is not installed and enabling it needs administrator rights and a restart). Results
below are a development-machine installation test, not a clean-machine test. All data was synthetic and lived in
disposable folders (`%TEMP%\ArchiveX.Phase7\…`, `%LOCALAPPDATA%\ArchiveX.Phase7.Retention`); `%LOCALAPPDATA%\ArchiveX` was
not used. Details and evidence: `docs/PROGRESS.md` (Phase 7).

| # | Check | Result |
|---|---|---|
| 1 | Package installs | ✅ `Add-AppxPackage` (dev-signed, trusted certificate), `SignatureKind=Developer` |
| 2 | Start menu entry | ✅ `Get-StartApps`: `ArchiveX` → `ArchiveX_b9jdka5tj480g!App`; removed at uninstall |
| 3 | Application launches | ✅ installed executable runs with package identity (`ArchiveX_0.1.0.0_x64__b9jdka5tj480g` in the log and About). Activation through the Start menu tile itself was **not** exercised (it would have created data in the real `%LOCALAPPDATA%\ArchiveX`) |
| 4 | Database initializes | ✅ schema 4, data record written |
| 5 | Settings persist | ✅ theme changed to Light, still Light after restart |
| 6 | Managed storage | ✅ vault created under the data root; blobs read-only |
| 7 | Referenced folder registration | ✅ folder picker → scan job: 18 files |
| 8 | Import | ✅ 2 files imported through the file picker; originals byte-identical with unchanged timestamps |
| 9 | Search | ✅ |
| 10 | Preview | ✅ text preview; thumbnails generated |
| 11 | Background jobs | ✅ scan, import, maintenance jobs completed (log, Background Tasks) |
| 12 | Restart | ✅ catalog (20 items) and settings intact; "SameVersion" |
| — | Data outside the package | ✅ files written under `%LOCALAPPDATA%\ArchiveX.Phase7.Retention`; nothing under the package's `LocalCache` |
| — | Upgrade 0.0.9 → 0.1.0 | ✅ see `docs/PROGRESS.md`; counts, job ids and all file hashes unchanged |
| — | Package downgrade | ✅ refused by Windows (`0x80073D06`) |
| — | Newer-schema library | ✅ not opened; database hash and timestamp unchanged; explanation shown |
| — | Uninstall | ✅ program, Start entry and package folder removed; 47/47 data files unchanged (hash + attributes) |
| — | Reinstall | ✅ library reopened (20 items, same vault) |

## Check #2 remediation note (2026-11-28)
Package builds now carry the .NET runtime (ADR-157, CHECK2-003): no separate .NET installation is needed. This is verified on the
build machine (package contents, the packaged worker starting from the bundled runtime) but **not yet on a clean Windows 10/11 VM**,
which remains a release prerequisite. See [CHECK_2_REMEDIATION.md](audits/CHECK_2_REMEDIATION.md).
