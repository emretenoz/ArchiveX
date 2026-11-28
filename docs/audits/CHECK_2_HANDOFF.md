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
