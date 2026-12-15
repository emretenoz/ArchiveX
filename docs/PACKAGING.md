# Packaging ArchiveX (MSIX)

Applies to ArchiveX 0.1.0-preview and later. Decisions: ADR-054 … ADR-058 in `docs/DECISIONS.md`.

## 1. Model

| Aspect | Choice |
|---|---|
| Format | Single MSIX (no bundle), x64 only |
| Tooling | Windows App SDK single-project MSIX (`Microsoft.Windows.SDK.BuildTools.MSIX`, restored from NuGet); no Visual Studio needed |
| Opt-in | `-p:ArchiveXPackage=true`. Without it the app builds unpackaged (`WindowsPackageType=None`) as before |
| Windows App SDK | Self-contained (runtime files inside the package); no framework package dependency to install |
| Identity | Name `ArchiveX`, Application Id `App`, executable `ArchiveX.exe`, entry point `Windows.FullTrustApplication` |
| Publisher | `$(ArchiveXPackagePublisher)`; default `CN=ArchiveX Development` (development identity) |
| Version | `$(ArchiveXPackageVersion)` = `Major.Minor.Patch.Revision` from `Directory.Build.props` (see `docs/RELEASE.md`) |
| Minimum OS | Windows 10 2004 (10.0.19041.0); `MaxVersionTested` is written by the build from the TFM (10.0.19041.0) |
| Symbols | Embedded in the binaries for packaged builds (`DebugType=embedded`): no loose `.pdb` files in the package |

`src/ArchiveX.App/Package.appxmanifest` is the source of truth. The build copies it to
`src/ArchiveX.App/obj/package/Package.generated.appxmanifest` and sets `Identity/@Version` and `Identity/@Publisher`
there (`ArchiveXGeneratePackageManifest` target), so the packaged version can never drift from the assembly version.

### Declarations (least privilege)

| Declaration | Why |
|---|---|
| `rescap:runFullTrust` | Required for a Win32/WinUI desktop process |
| `rescap:unvirtualizedResources` + `desktop6:FileSystemWriteVirtualization=disabled` | Library data is written to the real `%LOCALAPPDATA%\ArchiveX`, not to the package's private `LocalCache` (which Windows deletes at uninstall) |
| Start menu tile (`uap:VisualElements`) | Display name ArchiveX, teal `#0E8C96` background, provisional logos |

Not declared: `broadFileSystemAccess` (full-trust apps already use normal user file access), `internetClient` (not
meaningful for full trust; ArchiveX makes no internet calls — its only network use is the opt-in LAN transfer between paired devices, docs/DEVICE_SYNC.md), app execution alias (Windows refuses it in packages
that are not trusted-signed; revisit for signed releases), protocol/file associations, startup tasks, services.
`scripts/release/ArchiveX.Release.psm1` (`Test-ArchiveXManifestXml`) fails verification for anything outside this list.

`unvirtualizedResources` is a restricted capability: fine for sideloading; Microsoft Store submission would need a
justification. Store distribution is out of scope for this phase.

## 2. Building a package

Full pipeline (recommended, from the repository root):
```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\release\Build-ArchiveXRelease.ps1
```
Steps: version check → `dotnet build -c Release --no-incremental -warnaserror` → full test suite → MSIX → package
verification → (optional) signing → `SHA256SUMS.txt` + `release-manifest.json` → artifact verification.
Output: `artifacts\<version>\` (ignored by git). Any failure stops with exit code 1 and names the failed stage.

Only the package:
```powershell
dotnet publish src\ArchiveX.App\ArchiveX.App.csproj -c Release -p:Platform=x64 -p:ArchiveXPackage=true "-p:AppxPackageDir=$env:TEMP\ArchiveX.Package\"
```

Verify any package:
```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\release\Test-ArchiveXPackage.ps1 -Path <file.msix> [-RequireSignature]
```
It unpacks the package with `makeappx` (checks the block map), validates the manifest against the policy, requires the
core runtime files and refuses signing material, databases, settings, logs and `.pdb` files.

Verify a downloaded artifact folder (CI or local):
```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\release\Test-ArchiveXReleaseArtifacts.ps1 -Directory <folder>
```

## 3. Signing

Windows installs an MSIX only when its signature chains to a certificate the machine trusts **and** the certificate
subject equals the manifest `Publisher`. Unsigned packages that contain an application cannot be installed at all
(`0x80073D2B`, verified on this project) — `Add-AppxPackage -AllowUnsigned` only works for packages without executables.

### Development signing (what 0.1.0-preview uses)
1. Create the development certificate (current user store, private key **not exportable**, 1 year, nothing in the repo):
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\release\New-ArchiveXDevCertificate.ps1
   ```
   It exports only the public `ArchiveX-Development.cer` to `%USERPROFILE%\ArchiveX-dev-signing\`.
2. Trust it on the test machine — an administrator decision, done by a person in an elevated PowerShell:
   ```powershell
   Import-Certificate -FilePath "$env:USERPROFILE\ArchiveX-dev-signing\ArchiveX-Development.cer" -CertStoreLocation Cert:\LocalMachine\TrustedPeople
   ```
3. Build and sign: `Build-ArchiveXRelease.ps1 -SigningThumbprint <thumbprint>` (or `Sign-ArchiveXPackage.ps1 -Path … -Thumbprint …`).
   The artifact is labelled `_dev-signed`.

Limitations: a development-signed package installs only where step 2 was done; it must never be given to other people.
Development signatures are not timestamped (they stop validating when the certificate expires).

### Removing the development certificate
Elevated PowerShell (trust) and normal PowerShell (key):
```powershell
Get-ChildItem Cert:\LocalMachine\TrustedPeople | Where-Object Subject -eq 'CN=ArchiveX Development' | Remove-Item
```
```powershell
Get-ChildItem Cert:\CurrentUser\My | Where-Object Subject -eq 'CN=ArchiveX Development' | Remove-Item
```

### Production signing (future, not set up)
- Needs a real code-signing certificate (or Azure Trusted Signing) whose subject becomes `ArchiveXPackagePublisher`.
  This changes the package family name: production and development packages are different apps (both use the same
  `%LOCALAPPDATA%\ArchiveX` library, because data is not virtualized).
- Always timestamp (`-TimestampUrl`, RFC 3161).
- CI: a separate job in a protected GitHub environment with required reviewers; the certificate comes from an
  environment secret, is imported into the runner's user store for the job only, and the job has no write permission
  to the repository. Ordinary CI never needs signing keys.
- Never commit `.pfx`, `.p12`, `.pvk`, `.cer` or passwords (`.gitignore` and `ReleaseConfigurationTests` enforce this).

## 4. Package family names

| Publisher | Package family name |
|---|---|
| `CN=ArchiveX Development` | `ArchiveX_b9jdka5tj480g` |

Computed by `Get-PackageFamilyName` (scripts) and `PackageIdentity` (tests), which reproduce Windows' algorithm (checked
against Microsoft's `8wekyb3d8bbwe` and against the installed package).

## 5. Provisional branding

`scripts/new-brand-assets.ps1` draws the archive-box icon on the teal accent with System.Drawing (no fonts, no third-party
images) and writes every required size to `src/ArchiveX.App/Assets` (scale-100…400 logos, target-size icons with plated,
unplated and light-unplated variants, splash screen, `ArchiveX.ico`). The tile icon is a self-contained teal tile with
transparent corners, readable on light and dark taskbars. **This is provisional artwork**; replace the files (same names)
when final artwork exists.

## Check #2 remediation (2026-11-28)
Self-contained package builds (ADR-157): ArchiveX, `ArchiveX.MediaWorker` and `ArchiveX.PluginHost` are published with the .NET runtime
when `ArchiveXPackage=true`. `Test-ArchiveXPackage.ps1` fails a package without `coreclr.dll`, `hostfxr.dll`, `hostpolicy.dll` and
`System.Private.CoreLib.dll`, or whose runtimeconfig names a framework instead of `includedFrameworks`. Measured: 643 files,
101.3 MB (was 457 files, 65.0 MB). Runtime servicing now ships with ArchiveX updates. See [CHECK_2_REMEDIATION.md](audits/CHECK_2_REMEDIATION.md).

Version: 1.1.1 / package 1.1.1.0 (About text fix); before it 1.1.0 / 1.1.0.0 (folder exclusions, ADR-171), 1.0.0 / 1.0.0.0 (ADR-170) and 0.2.0-preview / 0.2.0.0 (CHECK2-018).
