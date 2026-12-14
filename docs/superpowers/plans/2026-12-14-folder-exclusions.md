# Folder Exclusions Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans. Steps use checkbox syntax.

**Goal:** Let folders that contain ArchiveX data or system folders be registered, with mandatory/default/user folder exclusions and
protection of critical system files.

**Architecture:** One `PathProtection` service decides what a path is (ArchiveX-owned, critical system, ordinary) by resolved path and
file identity; `ExclusionPlan` decides what a scan skips. Scanner, watcher, file operations and other write paths ask these two.

**Spec:** `docs/superpowers/specs/2026-12-14-folder-exclusions-design.md`

## Global Constraints

- Never modify, move or delete a file because of an exclusion.
- Folder-level exclusions only; nested sources stay refused (ADR-109).
- Schema 17, additive only; existing sources get `default_exclusions = 0`.
- Tests never write to the real Windows folders: system folders are injected (`ISystemFolders`).
- en-US and tr-TR resources together. No CI run (the workflow cannot filter tests); tests run locally. LAN receive is out of scope.

## Review Focus

- A source spelled as `\\localhost\C$\…` or through `subst`: owned and critical folders are still recognised.
- A folder recreated at an excluded path: nothing goes to Trash, nothing new is indexed, the user is asked.
- An item with one excluded copy and one normal copy: stays in the library, the excluded copy is not operated on.
- A user-trashed item inside a later-excluded folder: stays user-trashed after the exclusion is removed.
- An operation planned before a junction was swapped to point into a system folder: the executor refuses it.

## Tasks

### Task 1: Protection policy and file-operation blocks
**Files:** create `src/ArchiveX.Application/Security/PathProtection.cs` (`ISystemFolders`, `SystemFolders`, `ProtectionKind`,
`PathProtection`), `FileIdentity` helper in `SafeFileSystem.cs`; modify planner (+rename, undo), executor, issue enums, resources.
**Produces:** `ProtectionKind PathProtection.Classify(string path, string vaultRoot)`; `OperationIssue.ProtectedLocation`,
`PlanProblem.DestinationProtected`.
- [ ] Tests (`Application.Tests/Security/PathProtectionTests.cs`): owned/critical/ordinary; junction, 8.3, `\\?\`, loopback alias
- [ ] Tests (`Integration.Tests/FileOperations`): move/rename/recycle/copy-into refused; executor refuses after junction swap
- [ ] Implement, run, pass

### Task 2: Schema 17 and Trash behaviour
**Files:** create `Migrations/Scripts/0017_folder_exclusions.sql`; create `SqliteSourceService.Exclusions.cs`; modify
`ISourceService`, `RestoreFromTrashAsync`, `BringBackRemovedItems`, candidate/survivor queries.
**Produces:** `GetExclusionSettingsAsync(Guid)`, `SetExclusionSettingsAsync(Guid, ExclusionSettings)`,
`record ExclusionSettings(SystemExclusions Defaults, IReadOnlyList<ExcludedFolder> Folders)`,
`record ExcludedFolder(string RelativePath)`, `TrashRestoreResult.ExcludedItems`.
- [ ] Tests: exclude → Trash (flagged); include → back with tags/collections/favorite/description; single restore refused;
  user-trashed stays; two copies; files on disk unchanged; survives restart; schema upgrade
- [ ] Implement, run, pass

### Task 3: Scanner, watcher, registration
**Files:** create `src/ArchiveX.Application/Sources/ExclusionPlan.cs`; modify `FolderScanner`, `ISourceCatalog`/`ScanSession`,
`RegisterAsync`, `RelocateCoreAsync`, `IDirectoryWatcherFactory`, `AutomationMonitor`.
**Produces:** `ExclusionPlan.Check(string fullPath, string? fileId) -> ExclusionVerdict {None, Excluded, Unverified}`.
- [ ] Tests: parent of the data folder registers, data folder itself refused; owned folders never catalogued; rescan/resume; renamed
  excluded folder followed; recreated folder frozen; watcher ignores excluded writes
- [ ] Implement, run, pass

### Task 4: Other write paths
**Files:** `MetadataExportService.cs`, `PluginFeatures.cs`, `SqliteManagedStorageLocation.cs`.
- [ ] Tests: each refuses owned and critical destinations through a junction
- [ ] Implement, run, pass

### Task 5: UI
**Files:** `SourcesViewModel`, `TrashViewModel`, `SourcesPage.xaml(.cs)`, `Strings/{en-US,tr-TR}/Resources.resw`.
**Produces:** "exclusions" dialog on add and per source; locked ArchiveX row; missing/unverified warning.
- [ ] View-model tests; implement; resource and accessibility tests pass

### Task 6: Docs and verification
- [ ] ADR-165 in `docs/DECISIONS.md`, `docs/SECURITY.md`; full suite `dotnet test --solution ArchiveX.sln`; reviewer pass
