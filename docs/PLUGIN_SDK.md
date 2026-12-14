# ArchiveX plugin SDK (contract 1.0)

Status: Phase 17, branch `phase-17-plugin-architecture-sdk`. Security model: [PLUGIN_SECURITY.md](PLUGIN_SECURITY.md). Decisions:
ADR-128 … ADR-135 in [DECISIONS.md](DECISIONS.md).

## 1. Overview

A plugin is a .NET 10 class library compiled against one assembly, `ArchiveX.Plugin.Abstractions.dll` (the SDK), packed with a manifest
into a `.axplugin` file. The user installs it from the **Plugins** page, enables it with the permissions they choose, and then runs it on
items they pick. ArchiveX starts the plugin in a separate restricted process (an AppContainer without network or file access), sends it item
metadata, and validates and uses what it returns.

Contract 1.0 offers two extension points:

| Extension type | Interface | What ArchiveX does with the answers |
|---|---|---|
| `metadataClassifier` | `IMetadataClassifier` | Stores the returned labels as this plugin's labels (separate from the user's tags), shown on the Plugins page; a run's labels replace the previous run's only if the whole run succeeds. |
| `metadataExporter` | `IMetadataExporter` | Writes the returned text (UTF-8) to a file the user picked; the file is replaced only when the whole export succeeds. |

Not offered (on purpose): file contents, folder paths, GPS, network, database access, shell commands, scripts, UI, automation actions,
search providers, background execution. There is no marketplace, no automatic download and no automatic update.

## 2. Prerequisites

- Windows 10 1809 or later (x64), the .NET 10 SDK (`dotnet --version` ≥ 10.0.400 as pinned in `global.json`).
- `ArchiveX.Plugin.Abstractions.dll` — built from `src/ArchiveX.Plugin.Abstractions` in this repository
  (`dotnet build src\ArchiveX.Plugin.Abstractions\ArchiveX.Plugin.Abstractions.csproj`), and shipped next to `ArchiveX.exe`.
- An ArchiveX build with contract 1.0 (Phase 17 or later) to run the plugin.

## 3. Contract architecture and versioning

- The SDK is the only assembly a plugin references. It has no dependencies (no WinUI, no SQLite, no ArchiveX application code).
- `PluginContract.Major`/`Minor` = 1/0. The assembly version is `1.0.0.0` and changes only with the major.
- A manifest declares `"contract": "M.m"`: the plugin runs when **M equals the host major** and **m ≤ the host minor**.
  - Additions (a new optional extension type, permission or member with a default) bump the **minor**. A plugin needing them declares
    the new minor; an older ArchiveX refuses it with "needs a newer ArchiveX".
  - Changes that could break a plugin (a member changed or removed, a behavior changed) bump the **major**. A host lists the majors it
    still supports (`PluginCompatibility.SupportedMajors`, today `[1]`); a plugin for another major is refused with an explanation
    naming both versions. Deprecations are announced one major in advance in this document.
- Unknown manifest fields, permissions and extension types are refused (they are not ignored), so a plugin can never silently rely on
  something this ArchiveX does not understand.
- Incompatible plugins are listed as "Incompatible with this ArchiveX" and never started; ArchiveX starts normally.

## 4. Creating a plugin

Verified with the commands below (a plugin built outside this repository, referencing only the SDK DLL):

```powershell
dotnet new classlib -n HelloPlugin -f net10.0 -o HelloPlugin
```

`HelloPlugin.csproj` — reference the SDK without copying it (the host provides it; packages that contain it are refused):

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="ArchiveX.Plugin.Abstractions">
      <HintPath>..\sdk\ArchiveX.Plugin.Abstractions.dll</HintPath>
      <Private>false</Private>
    </Reference>
  </ItemGroup>
  <ItemGroup>
    <None Include="archivex-plugin.json" CopyToOutputDirectory="PreserveNewest" />
  </ItemGroup>
  <!-- Packs bin\<Configuration>\net10.0\HelloPlugin.axplugin after each build (copy samples\ArchiveX.Plugin.Package.targets). -->
  <Import Project="..\ArchiveX.Plugin.Package.targets" />
</Project>
```

`HelloClassifier.cs`:

```csharp
using ArchiveX.Plugin;

namespace HelloPlugin;

public sealed class HelloClassifier : IArchiveXPlugin, IMetadataClassifier
{
    public ValueTask InitializeAsync(IPluginContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;

    public ValueTask<IReadOnlyList<ItemLabels>> ClassifyAsync(IReadOnlyList<CatalogItem> items, CancellationToken cancellationToken) =>
        ValueTask.FromResult<IReadOnlyList<ItemLabels>>([.. items.Select(i => new ItemLabels(i.Id, [i.Name.Length > 20 ? "long-name" : "short-name"]))]);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
```

`archivex-plugin.json` (§5), then:

```powershell
dotnet build HelloPlugin\HelloPlugin.csproj
```

The build prints `ArchiveX plugin package: …\bin\Debug\net10.0\HelloPlugin.axplugin`. Install that file from **Plugins → Install from
file…**.

## 5. Manifest specification (manifest version 1)

File `archivex-plugin.json` at the package root, UTF-8 (a BOM is accepted), at most 64 KiB, nesting depth at most 8, strict JSON (no
comments, no trailing commas). Every field below is checked; any other field is an error.

| Field | Type | Required | Rules |
|---|---|---|---|
| `manifestVersion` | number | yes | `1`. Any other value is refused without reading further. |
| `id` | string | yes | 3–64 characters, `^[a-z0-9]+([.-][a-z0-9]+)*$`; must not start with `archivex`; unique per installation (a second package with the same id is an update) |
| `name` | string | yes | 1–80 characters, no control or direction-override characters, no leading/trailing spaces |
| `description` | string | no | up to 500 characters, same text rules |
| `version` | string | yes | SemVer `MAJOR.MINOR.PATCH[-prerelease]` (no build metadata, no leading zeros) |
| `publisher` | string | yes | 1–80 characters; shown as a claim, never as a verified identity |
| `contract` | string | yes | `"M.m"` (for example `"1.0"`), see §3 |
| `entryPoint.assembly` | string | yes | a file name at the package root ending in `.dll` (`^[A-Za-z0-9_][A-Za-z0-9_.-]{0,122}\.dll$`); no paths |
| `entryPoint.type` | string | yes | full type name (`Namespace.Type`); public, non-abstract, parameterless constructor, implements `IArchiveXPlugin` and every declared extension interface |
| `extensions` | array | yes | 1–4 objects `{ "type": … }`, no duplicates. `metadataExporter` also needs `fileExtension` (`^[a-z0-9]{1,8}$`, without dot) and `formatName` (1–40 characters) |
| `permissions.required` | array of strings | yes | known permissions only (§6); must include what each extension needs |
| `permissions.optional` | array of strings | no | known permissions only; not also in `required` |

Valid (the classifier example):

```json
{
  "manifestVersion": 1,
  "id": "samples.metadata-classifier",
  "name": "Metadata classifier (sample)",
  "description": "Labels items by kind, size band and modification year using catalog metadata only.",
  "version": "1.0.0",
  "publisher": "ArchiveX SDK samples",
  "contract": "1.0",
  "entryPoint": { "assembly": "ArchiveX.Sample.MetadataClassifier.dll", "type": "ArchiveX.Sample.MetadataClassifier.ClassifierPlugin" },
  "extensions": [ { "type": "metadataClassifier" } ],
  "permissions": { "required": [ "catalog.items.read", "labels.write" ], "optional": [ "catalog.tags.read" ] }
}
```

Valid (exporter extension entry): `{ "type": "metadataExporter", "fileExtension": "csv", "formatName": "CSV" }`.

Invalid examples and the problem ArchiveX reports (`ManifestError`):

| Manifest fragment | Problem |
|---|---|
| `"manifestVersion": 2` | `UnsupportedManifestVersion` |
| `"id": "ArchiveX.Tools"` or `"id": "archivex.official"` | `InvalidId` / `ReservedId` |
| `"version": "1.0"` | `InvalidVersion` |
| `"contract": ">=1.0"` | `InvalidContract` |
| `"entryPoint": { "assembly": "..\\Evil.dll", … }` | `InvalidEntryPoint` |
| `"extensions": [ { "type": "shellCommand" } ]` | `InvalidExtension` |
| `"permissions": { "required": [ "FullAccess" ] }` | `UnknownPermission` |
| classifier with `labels.write` only in `optional` | `MissingRequiredPermission` |
| `"settings": { … }` | `UnknownField` (settings schemas are not part of manifest v1) |
| `"name": "Evil‮gnp.exe"` | `InvalidText` |
| `"name"` twice | `DuplicateField` |

Upgrade rules: manifest version 1 is read by every contract-1 host. A future manifest version is refused by this ArchiveX (its fields may
mean something new). A plugin update must keep its `id` and raise its `version`.

## 6. Permissions

| Permission | Grants | Needed by |
|---|---|---|
| `catalog.items.read` | `CatalogItem`: id, name, extension, kind (`image`, `video`, `audio`, `document`, `archive`, `other`), size, added/modified UTC, favorite | both extension types (required) |
| `catalog.tags.read` | `CatalogItem.Tags` (tag names); `null` without it | optional |
| `labels.write` | labels from `ClassifyAsync` are stored | `metadataClassifier` (required) |
| `export.write` | text from the exporter is written to the user's file | `metadataExporter` (required) |

The user sees each permission with a plain explanation before enabling; required ones cannot be unticked, optional ones can be revoked
later. Check `IPluginContext.GrantedPermissions` to adapt (the samples add tag-based output only when `catalog.tags.read` is granted).
A call needing a permission that is not granted never reaches the plugin. An update never gains permissions automatically: a new
required permission leaves the plugin disabled until the user reviews it.

## 7. Lifecycle

```
package file ──inspect (no code runs)──► preview ──user approves──► installed (Disabled, no grants)
installed ──user enables + grants──► trial start in the host ──ok──► Enabled ──user runs/exports──► Starting → Running → (session ends)
Enabled ──disable / revoke──► host ended, Disabled            Enabled ──3 failures in 10 min──► Disabled after repeated failures
any ──update from a newer package──► same grants where still declared (or Waiting for permission review)
any ──remove──► code deleted; data kept (Removed, data kept) or deleted with the plugin's labels and profile
```

Per session: the host loads your entry assembly from your package folder (your own dependencies resolve from there; the SDK always comes
from the host), creates one instance of the entry type, calls `InitializeAsync` once, then extension calls one at a time, then
`DisposeAsync` on a normal end. A session can end without `DisposeAsync` (disable, deadline, ArchiveX closing): write data files
completely before returning from a call.

## 8. Threading, cancellation, deadlines, errors

- Calls arrive one at a time on thread-pool threads; you need no locking for calls of one session.
- Every call receives a `CancellationToken`. ArchiveX cancels when the user cancels or disables; after 2 s of grace the process is ended.
- Deadlines: `InitializeAsync` 10 s, each extension call 30 s; then the process is ended (`TimedOut`).
- Throwing from a call fails that call (`PluginError`); only the exception type name is recorded — never the message (it might contain
  data). Throwing from `InitializeAsync` keeps the plugin from being enabled.
- Answers are validated: labels only for item ids of the request, each item at most once, at most 16 labels of 1–64 characters, no
  control or direction characters (labels are trimmed and de-duplicated); export text at most 4 Mi characters per call and 256 Mi per
  export, no NUL, well-formed UTF-16. Any violation rejects the whole answer.
- Requests carry at most 500 items. Memory: the host process has 512 MiB; the GC heap is limited to ¾ of it.
- Do not write to `Console`: it is discarded; raw writes to the standard output handle break the protocol and end the process.

## 9. Packaging and installation

- Package: a ZIP named `*.axplugin`, manifest at the root, at most 64 MiB, at most 256 files, folder depth at most 4, file types
  `.dll .pdb .json .txt .md .xml` only, conservative file names (letters, digits, `_ . -`), no `ArchiveX.Plugin.Abstractions.dll`.
  Uncompressed: at most 32 MiB per file and 64 MiB in total; strongly compressed large files are refused.
- `samples\ArchiveX.Plugin.Package.targets` packs the output assembly, its copy-local dependencies and the manifest after every build.
- Installation copies the package into `<ArchiveX data>\plugins\staging`, verifies it, unpacks it to
  `plugins\packages\<id>\<version>-<hash>\` and registers it disabled. ArchiveX's own folders (the executable folder, the MSIX package)
  are never written.
- Your data folder is `plugins\data\<id>\` (`IPluginContext.DataDirectory`): the only place you can write. It survives disable and updates,
  is removed only when the user removes the plugin with its data, and may not exceed 256 MiB.

## 10. Updating

Build a higher `version` with the same `id` and install it with **Update from file…**. Grants are kept where the new manifest still
declares them; new permissions are never granted automatically. The previous version is deleted only after the new one is registered; a
failed update leaves the installed version as it was. There is no automatic or online update.

## 11. Debugging and testing

- Unit-test your logic as plain .NET code (the samples keep their rules in pure static methods, tested in
  `tests\ArchiveX.Plugins.Tests\ExamplePluginTests.cs`).
- End-to-end: install your package into an isolated ArchiveX data folder (`ARCHIVEX_DATA_DIR`, never your real profile), enable it and
  run it. The Plugins page shows the failure history as codes (for example "the plugin did not answer in time").
- A debugger cannot attach to the host (`DOTNET_EnableDiagnostics=0`, AppContainer); log to a file in your data folder if needed.
- The repository's own plugin tests: `dotnet test --project tests\ArchiveX.Plugins.Tests\ArchiveX.Plugins.Tests.csproj`.

## 12. Example plugins

| Example | Folder | What it shows |
|---|---|---|
| A — Metadata classifier | `samples\ArchiveX.Sample.MetadataClassifier` | Deterministic labels `kind:<kind>`, `size:small/medium/large`, `year:<yyyy>`, `favorite`, and `tagged`/`untagged` only with the optional tag permission; a small state file in its data folder |
| B — CSV exporter | `samples\ArchiveX.Sample.MetadataExporter` | RFC 4180 CSV (UTF-8, CRLF, quoting), a `tags` column only with the optional tag permission, formula-injection guard (cells starting with `= + - @` are prefixed with `'`) |

Build both (each prints the path of its `.axplugin`):

```powershell
dotnet build samples\ArchiveX.Sample.MetadataClassifier\ArchiveX.Sample.MetadataClassifier.csproj
```

```powershell
dotnet build samples\ArchiveX.Sample.MetadataExporter\ArchiveX.Sample.MetadataExporter.csproj
```

Walkthrough A: Plugins → Install from file… → pick `ArchiveX.Sample.MetadataClassifier.axplugin` → review the preview → Install →
Enable… (the two required permissions are ticked; leave or tick "Read tag names") → choose "All items" → Run classifier → the run shows
in Background tasks; the Plugins page then lists the label counts.

Walkthrough B: install `ArchiveX.Sample.MetadataExporter.axplugin`, enable it, choose items, Export… → pick a file name → the CSV is
written there; the plugin never learns the path.

Neither example is part of ArchiveX: the application does not reference them and the MSIX does not contain them (package verification
fails if it did).

## 13. Security limitations (short)

The host is OS-restricted, but not absolutely: it can read what every AppContainer may read (system folders, `Program Files`), DNS
resolution was not separately verified, CPU time is not capped, and publishers are not verified. Details:
[PLUGIN_SECURITY.md](PLUGIN_SECURITY.md) §8.

## Check #2 change (2026-11-28)
`metadataExporter.fileExtension` must be one of `csv`, `tsv`, `txt`, `json`, `jsonl`, `ndjson`, `xml`, `md`, `yaml`, `yml`; any other
value makes the manifest invalid (CHECK2-002).
