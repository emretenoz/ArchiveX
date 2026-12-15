# Release checklist

Use for every release. Current target: **1.1.1** (About text fix; 1.1.0: folder exclusions, ADR-171; 1.0.0 released 2026-12-14, ADR-170; LAN transfer hidden until the two-PC test;
signing and distribution are the owner's decisions). Previous: 0.2.0-preview (Check #2 development build), 0.1.0-preview.
Tick items in the release PR or tracking issue, not in this file.

## Before building
- [ ] All changes merged; `git status` clean on the release commit; build from that commit only.
- [ ] Version in `Directory.Build.props` updated (prefix, label, revision) and higher than every package already shipped
      (four-part MSIX comparison, `docs/RELEASE.md` §1).
- [ ] `docs/release-notes/<version>.md` written from `git log <previous tag>..HEAD` and `docs/PROGRESS.md` (no planned work).
- [ ] New migrations: backup-before-migrate covered by tests; if the data layout changed in a way older builds would
      misread, `DataCompatibilityPolicy.CurrentDataFormatVersion` bumped (ADR-056).
- [ ] `docs/DEPENDENCIES.md` matches `Directory.Packages.props`; no package younger than ~2 weeks (ADR-003).
- [ ] Capabilities unchanged, or the change reviewed against `docs/PACKAGING.md` §1.

## Check #2 gates (from docs/audits/CHECK_2_REMEDIATION.md; all must be done before a public V1)
- [ ] Clean Windows 10 and Windows 11 VMs **without any .NET runtime**: install the package, start ArchiveX, open a thumbnail (decoder
      worker) and run a plugin (plugin host); uninstall leaves no program files (CHECK2-003, docs/audits/CHECK_2_HANDOFF.md §10).
- [ ] The About "Documentation" link opens a public page: the repository is public, or `SettingsViewModel.DocumentationUrl` points to
      the published documentation (CHECK2-031).
- [ ] Version decided and bumped (CHECK2-018, docs/audits/CHECK_2_REMEDIATION.md §8); upgrade test from every distributed package.
- [ ] Hardware checks of CHECK2-020, 024, 025 recorded (removable media, Recycle Bin edge cases, FAT/exFAT).

## Build
- [ ] `scripts\release\Build-ArchiveXRelease.ps1` (no `-SkipTests`, no version overrides) exits 0.
- [ ] Signing: development → `-SigningThumbprint <dev thumbprint>`; production → real certificate + `-TimestampUrl`
      (production signing is not set up yet).
- [ ] `release-manifest.json`: `workingTreeDirty=false`, `versionOverridden=false`, expected publisher/family name,
      test totals with 0 failures.
- [ ] `Test-ArchiveXReleaseArtifacts.ps1 -Directory artifacts\<version>` exits 0.
- [ ] CI run for the same commit is green (build + verify jobs); compare its unsigned package hash only with an unsigned local build.
- [ ] Accessibility scan of every page on the release build (scripts/accessibility/Invoke-ArchiveXAccessibilityScan.ps1, docs/ACCESSIBILITY.md): 0 errors.

## Verify the package on a test machine (synthetic data only, never a personal archive)
- [ ] Clean VM or Windows Sandbox if available; otherwise state "development machine" in the results.
- [ ] Install; Start menu entry; launch (also from the Start menu tile on a machine without real ArchiveX data).
- [ ] About shows the version, commit, package identity and signature kind; Windows App SDK version present.
- [ ] Fresh data folder: database initializes; register a folder; import; search; preview; background jobs; restart.
- [ ] Upgrade from the previous released package with a synthetic library (`InstalledUpgradeFixture` seed → snapshot →
      upgrade → verify, `docs/PROGRESS.md` Phase 7 shows the commands).
- [ ] Package downgrade refused; uninstall keeps the library (hash comparison); reinstall reopens it.
- [ ] English and Turkish UI, light and dark theme.
- [ ] File operations (Phase 19) on synthetic files: copy, same-volume move, cross-volume move to a real second drive or USB disk,
      duplicate clean-up to the Recycle Bin, a cancelled and a resumed operation, a roll-back; verify the files by hash afterwards.

## Publish (requires explicit approval; nothing in the repository does this automatically)
- [ ] Tag `v<version>` on the release commit (after approval).
- [ ] Attach `.msix`, `SHA256SUMS.txt`, `release-manifest.json`, `RELEASE_NOTES.md` to a GitHub release marked
      **pre-release** for preview versions.
- [ ] Development-signed packages are for the project's own test machines only — do not publish them for other people.

## After
- [ ] `docs/PROGRESS.md` and `docs/MILESTONES.md` updated with what was verified and what was not.
- [ ] Development certificate trust removed from machines that no longer test ArchiveX.

## Open hardening items (not done for 0.1.0-preview)
- [ ] Pin GitHub Actions to verified full commit SHAs before any job handles signing material.
- [ ] Production code-signing certificate, timestamping, protected CI environment.
- [ ] Clean-VM installation test; Windows 10 test; Arm64 decision.
- [ ] Final artwork to replace the provisional icons.
