# Check #2 — handoff for the independent reviewer

Prepared 2026-11-28 at the end of Phase 20 (branch `phase-20-power-tools`, fast-forwarded into `main` at `40deaba`). This is a map for an external reviewer, not an
audit: nothing here closes a finding. The milestone for the check itself is "Check #2" in [MILESTONES.md](../MILESTONES.md). The V1 UI
Redesign (fast-forwarded into `main` at `bd222ee`, ADR-155, [UI_UX.md](../UI_UX.md) §2/§2a) came after this handoff was written: it changed XAML styles and
layout only, so the code paths below are unchanged and screenshots should be taken from it.

## 1. Architecture in one page
Layers (enforced by tests, `CompositionAndArchitectureTests`): Domain → Application (use cases, ports) → Infrastructure (SQLite,
settings, sync, plugins host side) / Storage (vault, hashing, file-operation primitives) / Indexing / Preview → Presentation (view
models, no WinUI) → App (WinUI 3, composition root). Out-of-process: `ArchiveX.MediaWorker` (decoder worker, restricted token),
`ArchiveX.PluginHost` (AppContainer). Details: [ARCHITECTURE.md](../ARCHITECTURE.md) §1–§20.

## 2. Trust boundaries (where to look)
| Boundary | Code | Doc |
|---|---|---|
| User files: only through plan → preview → approve → journaled job | `Application/FileOperations`, `Storage/FileOperations`, `Infrastructure/Catalog/SqliteFileOperationStore.cs` | FILE_OPERATIONS, SECURITY §21–§22, ADR-143 … 148, 151 … 154 |
| Paths and links | `Application/Security/PathPolicy.cs`, `OwnedDirectory`, `WindowsFileOperationFileSystem` (handles with `FILE_FLAG_OPEN_REPARSE_POINT`) | SECURITY, ADR-147 |
| Decoders (untrusted media) | `ArchiveX.MediaWorker`, `Preview` | MEDIA_WORKER |
| Plugins | `ArchiveX.PluginHost`, `Application/Plugins`, `PluginGate` | PLUGIN_SECURITY |
| LAN sync (pairing, encrypted transfer) | `Infrastructure/Sync` | DEVICE_SYNC |
| Imported files (portable packages, workflow presets, settings) | `PortableFormat`, `Workflows/WorkflowConfiguration.cs`, `JsonSettingsStore` | PORTABLE_FORMAT, ADR-153 |
| Automation (metadata only) | `Application/Automation` | AUTOMATION_ENGINE |

## 3. File-operation safety model (short)
Nothing on disk changes without an approved, stored plan; the executor performs exactly the stored rows. Never overwrite (no-replace
renames, `CreateNew` staging), never delete permanently (Recycle Bin only; own staging/copies by file id + SHA-256), a source is
removed only after its copy verified by SHA-256, every row re-checked against recorded size/write time/file id before any change,
journal step written only after its effect (or before the one effect it announces), catalog change in the same transaction as the
row's final step. Recovery: resume or roll back from the journal; anything inconsistent becomes *Needs review*. Phase 20 adds bulk
rename (same journal, same rename primitive) and undo (a new plan, identity-checked, refuses changed files). The invariant table is
FILE_OPERATIONS §3; undo guarantees §17.

## 4. Reproducing the evidence
```powershell
dotnet test --solution ArchiveX.sln
powershell -ExecutionPolicy Bypass -File scripts\release\Build-ArchiveXRelease.ps1
dotnet test --project tests\ArchiveX.Integration.Tests\ArchiveX.Integration.Tests.csproj --filter-namespace "ArchiveX.Integration.Tests.FileOperations"
$env:ARCHIVEX_STRESS = "1"; dotnet test --project tests\ArchiveX.Integration.Tests\ArchiveX.Integration.Tests.csproj --filter-method "*Bulk_rename_of_a_large_batch*"
powershell -ExecutionPolicy Bypass -File scripts\walk\Invoke-PowerToolsWalk.ps1          # real app, UIA, synthetic files under %TEMP%\ArchiveX.Tests
```
Representative suites: `FileOperationRecoveryTests`, `FileOperationProcessKillTests`, `RenameProcessKillTests` (real `Process.Kill`),
`UndoTests`, `RenameTests`, `FileOperationBoundaryTests`, `Schema12/13MigrationTests`, `WorkflowConfigurationTests`, plugin isolation
tests in `ArchiveX.Plugins.Tests`, `XamlAccessibilityTests`, `LocalizationQualityTests`. All destructive tests run in
`%TEMP%\ArchiveX.Tests\<guid>` and a test file system refuses other paths; the real Recycle Bin is never used by tests.

## 5. Test-environment limits (one development PC)
One NVMe volume, no removable drive and no second physical disk; one PC (no second device); no 200 % display; no clean VM; no
installed MSIX (packages are built unsigned and verified, never installed); Defender on; timing numbers are wall-clock on a desktop
that may be in use. CI runs only on pull requests or on demand (ADR-142); Phases 19 and 20 had no CI run.

## 6. Manual validations still required (hardware or environment)
- Cross-volume move with a real removable drive and a second physical disk; unplugging during a move (Phase 15, Phase 19).
- Two-PC LAN pairing and transfer (Phase 16, MILESTONES Check #2 list).
- Plugin host and decoder worker inside an installed MSIX; plugin publisher provenance (Phase 17).
- 200 % display scaling; Narrator and keyboard-only walk of the Phase 20 dialogs (Phase 18, Phase 20).
- Narrator, keyboard-only walk, high contrast and 200 % text size of the redesigned pages (V1 UI Redesign, ACCESSIBILITY.md §12).
- Visual verification of the Turkish UI after the V1 UI Redesign (no tr-TR screenshots were taken; check the Dashboard overview strip, the Library column header and toolbar).
- Clean Windows 10 and 11 installation, upgrade from every distributed version, uninstall.
- Real Recycle Bin "too large" prompt path (`FOF_WANTNUKEWARNING`) on a real drive.

## 7. Known open items (not closed by the author)
- Residual time-of-check/time-of-use windows of file operations (FILE_OPERATIONS §8, ADR-147).
- Preview test-host exit workaround (ADR-149) hides crashes in that host's shutdown after PDF tests; large-PDF timing test is not a
  controlled benchmark (ADR-150); a Phase 16 LAN timeout test has been load-sensitive.
- Package version still `0.1.0-preview` although the catalog schema moved to 13 (must be bumped before any distribution).
- Phase 20 scope not implemented: customizable workspaces, cross-collection operations, multi-step workflows; copy/move presets are
  stored but not yet offered by the copy/move dialogs.
- Some internal error texts are English in the Turkish UI (Phase 18).
- No external security certification; the post-Phase-10 audit findings are in [FABLE_5_2_POST_PHASE_10.md](FABLE_5_2_POST_PHASE_10.md).

## 8. Important ADRs
ADR-059 (distribution), ADR-124 (LAN off by default), ADR-128 … 135 (plugins), ADR-136 … 141 (accessibility, localization), ADR-142 (CI
policy), ADR-143 … 148 (file operations), ADR-149 … 150 (test-host workarounds), ADR-151 … 154 (rename, undo, presets, progressive
disclosure), ADR-155 (V1 UI design system).

## 9. Release blockers known today
Signing with a production certificate and timestamping; version bump; clean-VM installs; the hardware validations in §6; Check #2
go/no-go itself.

## 10. Check #2 remediation — what to re-audit and what still needs an environment (added 2026-11-28)
Branch `check-2-remediation` (local, not pushed). Ledger: [CHECK_2_REMEDIATION.md](CHECK_2_REMEDIATION.md) — every finding with its
commit, test and local status; nothing there is "independently verified". Real-app walk: `scripts\walk\Invoke-Check2RemediationWalk.ps1`
(UI Automation patterns and window captures only; isolated data under `%TEMP%\ArchiveX.Tests`). Probes from the audit now live as
regression tests (`*Check2*Tests`, `ExportLedgerTests`, `Schema14MigrationTests`, `RecycleBinPolicyTests`, …).

**Round 3 (2026-11-29):** CHECK2-007's review now lists every change with both values and apply makes only reviewed changes
(`ImportReviewTests`, `Schema15MigrationTests`, schema 15); the three CHECK2-026 items that were review-only have hostile-peer tests
(`LanAdversarialTests`); the two load-dependent test failures have product root-cause fixes (WER crash-report queuing in the worker,
plugin host teardown wait and bounded folder-deletion retry); a latent migration-runner defect found on the way (a failing statement after
`ALTER TABLE` was skipped) is fixed (ADR-162). These change nothing in the environment checks below; D now also covers the new review on
a real second PC (import over the LAN, edit on the receiving PC after the review, apply: the edited record is left alone).

The checks below could not be run on the development PC. Each needs the stated environment and authorization; none may use personal
files. "Expected" is what the remediation claims; a different result reopens the finding.

| # | Finding | Environment | Procedure | Expected | Risk / cleanup |
|---|---|---|---|---|---|
| A | CHECK2-003 | Clean Windows 10 22H2 and Windows 11 VMs (snapshots), **no .NET runtime installed** (`dotnet --list-runtimes` fails or lists none), development certificate trusted | 1. Build with `Build-ArchiveXRelease.ps1`, sign with the dev certificate (`Sign-ArchiveXPackage.ps1`). 2. Install the MSIX. 3. Start from the Start menu. 4. Register a folder with synthetic JPEG/PDF files, open a thumbnail and a PDF preview (decoder worker). 5. Install and enable the sample classifier plugin, run it (plugin host). 6. Close; uninstall; check `Program Files\WindowsApps` has no ArchiveX folder. | Steps 3–5 work without installing .NET; no "install .NET" dialog; uninstall clean | VM only; revert snapshot |
| B | CHECK2-020, CHECK2-025 | Two USB drives (one exFAT, one NTFS) with synthetic files only | 1. Register a folder on the exFAT drive, scan. 2. Copy and move files to the NTFS drive and back (cross-volume). 3. Kill ArchiveX during a move (Task Manager), restart, Resume; repeat with Roll back. 4. Unplug the drive, plug in a *different* drive under the same letter, immediately plan a copy from the folder. | 2–3 finish or are rolled back without loss and without false "changed" refusals on exFAT; 4 skips the rows (storage changed) instead of planning them | Drives formatted for the test; no personal data |
| C | CHECK2-024 | Test VM or test account | 1. Recycle Bin properties → "Don't move files to the Recycle Bin" on the test drive; run duplicate clean-up and a move. 2. Restore the setting; set the Recycle Bin size to 1 MB; clean up a 5 MB duplicate. 3. Group policy *Do not move deleted files to the Recycle Bin* on; repeat 1. | All three: rows skipped as "no Recycle Bin", both copies still on disk; no Windows prompt appears | Changes Windows settings — VM or explicit owner approval; revert afterwards |
| D | CHECK2-007, 008, 019, 026 (real network) | Two PCs on one LAN, both with this build | Pair; send metadata both ways; edit on one side, export, import on the other (round trip takes values); a crafted package (see `ExportLedgerTests.Forge`) imported over the LAN yields a conflict; send files whose item exists on the receiver with different content (new item, `ReceivedFileAttachmentTests`); revoke while a send is running (outgoing session closes). | As stated; no silent overwrite | Firewall rule for the session port only while testing |
| E | CHECK2-012, CHECK2-028 (installed) | Installed MSIX (from A) | Open thumbnails and run a plugin from the installed package; Diagnostics shows decoder restrictions low integrity / child processes blocked / in job; a plugin host runs in its AppContainer. | Works; if low integrity cannot be applied, thumbnails show "decoder unavailable" instead of running unrestricted | None |
| F | CHECK2-013, 016, 027, Trash page | Desktop not in use by the owner (the walk reads system focus) | Run `Invoke-Check2RemediationWalk.ps1` with ArchiveX in the foreground; then with Narrator on: Tags → Delete (hear "Cancel, button"), Recovery/Operations rows (hear "Resume: …"), Trash page list and Restore. Then Settings → Accessibility → Text size 200 %, and display scale 200 %, high contrast: Duplicates (en/tr) at 1000 px, Trash, Operations. | Focus on Cancel; focus stays in the page after a delete and after Restore; names spoken with their row; no clipping or overlap | Changes Windows settings — owner present; revert afterwards |

Not in scope of any finding but still release gates (RELEASE_CHECKLIST "Check #2 gates"): production signing and timestamping, the public
version decision (CHECK2-018 set 0.2.0-preview only), the About documentation link (CHECK2-031), CI run of the pinned workflow (CHECK2-029).

## 11. Round 4 (2026-11-29) — what to re-audit after the final re-audit
Ledger: [CHECK_2_REMEDIATION.md §11](CHECK_2_REMEDIATION.md). Commits `7656868`…`63842fb` on `check-2-remediation` (local only).
- **RA-02:** in `FileOperationExecutor`, look at `ProveOriginalAsync`, `KeepVerifiedStagingAsync` and every `DeleteOwnFile` and
  `TryDeleteStaging` call site. Probes: `RollbackDataSafetyTests`, and Fable's `check2-reaudit-probes/Integration.FileOperations.Check2AuditTests.cs`
  (copy it into `tests/ArchiveX.Integration.Tests/FileOperations/` to run it). Known edge: a crash between committing a kept copy as
  `name (n).ext` and the journal write leaves that copy uncatalogued. It is never deleted, and the next scan indexes it.
- **RA-01:** look at adoption in `SqliteSourceService.RegisterAsync`, `ReviveRemovedAsync`, `SourceStorageService.RestoreFromTrashAsync`
  and `ReattachRemovedFolderAsync`, and the Trash page. Known edge: if an overlap makes the relocation refuse a reattach, the folder
  stays listed at its old path as missing. Its items are back, and it can be located from Referenced Folders.
- **RA-03:** see ADR-163, migration `0016_sync_peer_agreements.sql`, `ImportPlanner` and `SqliteSyncCatalog.ApplyBatchAsync`. File
  packages are still unauthenticated: the binding is to the device the package claims to come from. Over the LAN the sender is
  authenticated.
- **Additions to the environment checks:**
  - **C** now also covers the HKLM policy and the `$Recycle.Bin` post-check on a real shell.
  - **D** covers per-peer agreements (a file round trip asks; a LAN round trip does not) and the review dialog on a second PC.
  - **F** covers the Trash "Locate folder…" flow with the system folder picker, the new Trash Tab order (list → Restore → Locate →
    Refresh) and the sync review's "Full values" Expander.
- **Not run this round:** the real-app walk and Axe scan (desktop permission not obtained), a clean VM, USB/FAT media, a real Recycle Bin,
  two PCs, an installed MSIX, Narrator / high contrast / 200 %, and CI.

## 12. Round 5 (2026-11-30) — what to re-check after the safety re-audit
Ledger: [CHECK_2_REMEDIATION.md §12](CHECK_2_REMEDIATION.md). Commits `3fcb02d`…`5dae395` on `check-2-remediation` (local only).
- **Relocation / registration (SR-01/02/03):** `SqliteSourceService.Storage.cs` — `RelocateCoreAsync`, `PointAt`, `RewriteAllOnce`,
  `CompleteRewrite`; `StorageIdentities.ProvesSameFolder`; `RelocationCheck.FolderIdMissing`. Tests: `MultiStorageTests.SafetyReaudit`
  (the auditor's probes; one adapted assertion, marked) and `MultiStorageTests.SafetyRemediation`.
- **Sync import (SR-04/05, ADR-164):** `MetadataImportService.OpenAsync` vs `OpenReceivedAsync`, `ImportPlanner.PeerAuthenticated` and
  `Effective`, `DeviceSyncViewModel.OpenReceivedPackageAsync`; the receive-side sender check is `LanSyncService.Session.cs:192`.
- **File operations:** kept-copy re-entry (SR-06), the `NotInRecycleBin` latch (RA-06), destination-offline handling.
- **Environment additions:**
  - **B** (removable/FAT media) now also decides SR-01's prevalence: on an exFAT stick, an SD card and a NAS share, record whether a
    folder id is reported; Locate a removed folder to another folder there — the confirmation must appear and Cancel must change nothing.
  - **C** (real Recycle Bin): a file not found in the bin after recycling ends with the warning and stops further recycling on that
    drive; a folder under a volume mount point (administrator needed to create one).
  - **D** (two PCs): a LAN-received package uses agreements; the same package opened as a file asks for every changed field.
  - **F** (desktop): Trash → Locate folder into the folder's own subfolder (one confirmation, no endless scan), the new "no folder id"
    reason text in en/tr, the sync review's "Opened from a file…" text.
