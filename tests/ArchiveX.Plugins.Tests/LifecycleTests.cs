using System.Text.RegularExpressions;
using ArchiveX.Application.Plugins;
using ArchiveX.Domain.Jobs;
using ArchiveX.Plugin;
using ArchiveX.Tests.Support;

namespace ArchiveX.Plugins.Tests;

/// <summary>Install, enable, disable, update, remove, data retention, restart and recovery against the real stack.</summary>
[Collection(PluginProcessGroup.Name)]
public sealed partial class LifecycleTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [GeneratedRegex("\"version\": \"[^\"]+\"")]
    private static partial Regex VersionField();

    private static string WithVersion(string manifest, string version) => VersionField().Replace(manifest, $"\"version\": \"{version}\"", 1);

    [Fact]
    public async Task Installation_never_runs_plugin_code_and_registers_the_plugin_disabled_outside_the_app_folder()
    {
        using var lab = await PluginLab.CreateAsync();
        var preview = await lab.Plugins.PreviewPackageAsync(PluginLab.ClassifierPackage, Ct);
        Assert.True(preview.CanInstall);
        Assert.False(preview.IsUpdate);
        Assert.Equal(2, preview.FileCount);
        var record = await lab.Plugins.InstallAsync(preview.Token, Ct);
        Assert.False(record.Enabled);
        var folder = lab.Layout.PackageFolder(record.Id, record.Folder);
        Assert.True(File.Exists(Path.Combine(folder, "ArchiveX.Sample.MetadataClassifier.dll")));
        Assert.StartsWith(lab.Library.Paths.Root, folder, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(AppContext.BaseDirectory.TrimEnd('\\'), folder, StringComparison.OrdinalIgnoreCase);
        Assert.False(lab.Plugins.IsActive(record.Id));
        // Nothing ran: the plugin's state file (written in InitializeAsync) does not exist yet.
        Assert.False(File.Exists(Path.Combine(lab.Layout.DataFolder(record.Id), "classifier-state.json")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(lab.Layout.Staging));
    }

    [Fact]
    public async Task A_preview_that_is_not_approved_installs_nothing()
    {
        using var lab = await PluginLab.CreateAsync();
        var preview = await lab.Plugins.PreviewPackageAsync(PluginLab.ClassifierPackage, Ct);
        lab.Plugins.DiscardPreview(preview.Token);
        Assert.Empty(await lab.Plugins.ListAsync(Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => lab.Plugins.InstallAsync(preview.Token, Ct));
        Assert.Empty(Directory.EnumerateFileSystemEntries(lab.Layout.Staging));
    }

    [Fact]
    public async Task Incompatible_contract_versions_are_refused_with_an_explanation_and_do_not_break_startup()
    {
        using var lab = await PluginLab.CreateAsync();
        var major = lab.Repack(PluginLab.ClassifierPackage, m => m.Replace("\"contract\": \"1.0\"", "\"contract\": \"2.0\"", StringComparison.Ordinal));
        var minor = lab.Repack(PluginLab.ClassifierPackage, m => m.Replace("\"contract\": \"1.0\"", "\"contract\": \"1.7\"", StringComparison.Ordinal));
        var a = await lab.Plugins.PreviewPackageAsync(major, Ct);
        var b = await lab.Plugins.PreviewPackageAsync(minor, Ct);
        Assert.False(a.CanInstall);
        Assert.Equal(CompatibilityState.WrongMajor, a.Compatibility!.State);
        Assert.Equal("1.0", a.Compatibility.HostContract);
        Assert.False(b.CanInstall);
        Assert.Equal(CompatibilityState.NeedsNewerArchiveX, b.Compatibility!.State);
        await Assert.ThrowsAnyAsync<Exception>(() => lab.Plugins.InstallAsync(a.Token, Ct));

        // A registry entry whose manifest became incompatible (written by a newer ArchiveX) is listed, not run, and start-up works.
        await lab.InstallAndEnableClassifierAsync();
        var store = lab.Library.Get<IPluginRegistryStore>();
        var registry = await store.LoadAsync(Ct);
        var record = registry.Find(PluginLab.ClassifierId)!;
        await store.SaveAsync(registry.With(record with { ManifestJson = record.ManifestJson.Replace("\"contract\": \"1.0\"", "\"contract\": \"3.1\"", StringComparison.Ordinal) }), Ct);
        await lab.RestartAsync();
        await lab.Plugins.RecoverAsync(Ct);
        var info = await lab.Plugins.GetAsync(PluginLab.ClassifierId, Ct);
        Assert.Equal(PluginStatus.Incompatible, info!.Status);
        Assert.Equal(CompatibilityState.WrongMajor, info.Compatibility!.State);
        var refused = await Assert.ThrowsAsync<PluginPermissionException>(() =>
            lab.Plugins.OpenSessionAsync(PluginLab.ClassifierId, PluginExtensionTypes.MetadataClassifier, [PluginPermissions.ReadItems, PluginPermissions.WriteLabels], Ct));
        Assert.Equal(PluginRefusal.NotCompatible, refused.Reason);
    }

    [Fact]
    public async Task Duplicate_ids_are_updates_only_newer_versions_replace_and_grants_never_grow()
    {
        using var lab = await PluginLab.CreateAsync();
        var ids = await lab.AddItemsAsync(3);
        await lab.InstallAndEnableClassifierAsync();
        Assert.Equal(JobState.Completed, (await lab.ClassifyAsync(PluginLab.ClassifierId)).State);
        var dataFile = Path.Combine(lab.Layout.DataFolder(PluginLab.ClassifierId), "classifier-state.json");
        Assert.True(File.Exists(dataFile));

        // Same version again: not an install, not an update.
        var same = await lab.Plugins.PreviewPackageAsync(PluginLab.ClassifierPackage, Ct);
        Assert.True(same.IsUpdate);
        Assert.True(same.IsDowngradeOrSame);
        Assert.False(same.CanInstall);

        // 1.1.0 with an extra optional permission (export.write is not meaningful for a classifier, but declared is declared).
        var v11 = lab.Repack(PluginLab.ClassifierPackage, m => WithVersion(m, "1.1.0"));
        var preview = await lab.Plugins.PreviewPackageAsync(v11, Ct);
        Assert.True(preview.CanInstall);
        Assert.Equal("1.0.0", preview.InstalledVersion);
        var updated = await lab.Plugins.InstallAsync(preview.Token, Ct);
        Assert.Equal("1.1.0", updated.Version);
        Assert.True(updated.Enabled);
        Assert.Equal([PluginPermissions.ReadItems, PluginPermissions.WriteLabels], updated.Granted);
        Assert.True(File.Exists(dataFile)); // plugin data survives the update
        Assert.NotEmpty(await lab.LabelsOfAsync(ids[0])); // and so do its labels
        Assert.Single(Directory.GetDirectories(lab.Layout.PluginPackagesFolder(PluginLab.ClassifierId))); // old version removed

        // A downgrade is refused.
        var older = await lab.Plugins.PreviewPackageAsync(lab.Repack(PluginLab.ClassifierPackage, m => WithVersion(m, "1.0.5")), Ct);
        Assert.True(older.IsDowngradeOrSame);
        Assert.False(older.CanInstall);

        // 2.0.0 adds a new *required* permission: grants are not extended, the plugin waits for approval and does not run.
        var v2 = lab.Repack(PluginLab.ClassifierPackage, m => WithVersion(m, "2.0.0").Replace("\"required\": [ \"catalog.items.read\", \"labels.write\" ]",
            "\"required\": [ \"catalog.items.read\", \"labels.write\", \"catalog.tags.read\" ]", StringComparison.Ordinal).Replace("\"optional\": [ \"catalog.tags.read\" ]", "\"optional\": [ ]", StringComparison.Ordinal));
        var p2 = await lab.Plugins.PreviewPackageAsync(v2, Ct);
        Assert.True(p2.CanInstall, string.Join(",", p2.ManifestProblems));
        var r2 = await lab.Plugins.InstallAsync(p2.Token, Ct);
        Assert.True(r2.NeedsApproval);
        Assert.False(r2.Enabled);
        Assert.DoesNotContain(PluginPermissions.ReadTags, r2.Granted);
        Assert.Equal(PluginStatus.NeedsApproval, (await lab.Plugins.GetAsync(PluginLab.ClassifierId, Ct))!.Status);
        Assert.Equal(JobState.Failed, (await lab.ClassifyAsync(PluginLab.ClassifierId)).State);
        await lab.EnableAsync(PluginLab.ClassifierId, PluginPermissions.ReadItems, PluginPermissions.WriteLabels, PluginPermissions.ReadTags);
        Assert.Equal(JobState.Completed, (await lab.ClassifyAsync(PluginLab.ClassifierId)).State);
    }

    [Fact]
    public async Task A_failed_update_leaves_the_installed_version_untouched_and_is_recorded()
    {
        using var lab = await PluginLab.CreateAsync();
        await lab.InstallAndEnableClassifierAsync();
        var v11 = lab.Repack(PluginLab.ClassifierPackage, m => WithVersion(m, "1.1.0"));
        var preview = await lab.Plugins.PreviewPackageAsync(v11, Ct);
        // The private copy is damaged between preview and approval: extraction must refuse it.
        var copy = Directory.GetFiles(lab.Layout.Staging, "*.axplugin").Single();
        File.WriteAllText(copy, "damaged");
        await Assert.ThrowsAsync<PluginPackageException>(() => lab.Plugins.InstallAsync(preview.Token, Ct));
        var info = await lab.Plugins.GetAsync(PluginLab.ClassifierId, Ct);
        Assert.Equal("1.0.0", info!.Record.Version);
        Assert.True(info.Record.Enabled);
        Assert.Contains(info.Record.Failures, f => f.Kind == PluginFailureKind.UpdateFailed);
        Assert.Single(Directory.GetDirectories(lab.Layout.PluginPackagesFolder(PluginLab.ClassifierId)));
        Assert.Empty(Directory.EnumerateFileSystemEntries(lab.Layout.Staging));
        Assert.Equal(JobState.Completed, (await lab.ClassifyAsync(PluginLab.ClassifierId)).State);
    }

    [Fact]
    public async Task Disable_stops_further_operations_and_survives_restart()
    {
        using var lab = await PluginLab.CreateAsync();
        await lab.AddItemsAsync(2);
        await lab.InstallAndEnableClassifierAsync();
        await lab.Plugins.DisableAsync(PluginLab.ClassifierId, Ct);
        var refused = await Assert.ThrowsAsync<PluginPermissionException>(() =>
            lab.Plugins.OpenSessionAsync(PluginLab.ClassifierId, PluginExtensionTypes.MetadataClassifier, [PluginPermissions.ReadItems, PluginPermissions.WriteLabels], Ct));
        Assert.Equal(PluginRefusal.NotEnabled, refused.Reason);
        await lab.RestartAsync();
        Assert.Equal(PluginStatus.Disabled, (await lab.Plugins.GetAsync(PluginLab.ClassifierId, Ct))!.Status);
        Assert.Equal(JobState.Failed, (await lab.ClassifyAsync(PluginLab.ClassifierId)).State);
    }

    [Fact]
    public async Task Enable_state_grants_and_labels_persist_across_restart()
    {
        using var lab = await PluginLab.CreateAsync();
        var ids = await lab.AddItemsAsync(2);
        await lab.InstallAndEnableClassifierAsync(PluginPermissions.ReadTags);
        Assert.Equal(JobState.Completed, (await lab.ClassifyAsync(PluginLab.ClassifierId)).State);
        await lab.RestartAsync();
        var info = (await lab.Plugins.GetAsync(PluginLab.ClassifierId, Ct))!;
        Assert.Equal(PluginStatus.Enabled, info.Status);
        Assert.Contains(PluginPermissions.ReadTags, info.Record.Granted);
        Assert.NotEmpty(await lab.LabelsOfAsync(ids[1]));
        Assert.Equal(JobState.Completed, (await lab.ClassifyAsync(PluginLab.ClassifierId)).State);
    }

    [Fact]
    public async Task Removal_keeps_data_on_request_and_never_touches_user_items()
    {
        using var lab = await PluginLab.CreateAsync();
        var ids = await lab.AddItemsAsync(3);
        var userFile = lab.Directory.Combine("user-file.txt");
        await File.WriteAllTextAsync(userFile, "mine", Ct);
        await lab.InstallAndEnableClassifierAsync();
        Assert.Equal(JobState.Completed, (await lab.ClassifyAsync(PluginLab.ClassifierId)).State);

        Assert.Equal(PluginRemovalResult.RemovedDataKept, await lab.Plugins.RemoveAsync(PluginLab.ClassifierId, removeData: false, Ct));
        Assert.False(Directory.Exists(lab.Layout.PluginPackagesFolder(PluginLab.ClassifierId)));
        Assert.True(File.Exists(Path.Combine(lab.Layout.DataFolder(PluginLab.ClassifierId), "classifier-state.json")));
        Assert.NotEmpty(await lab.LabelsOfAsync(ids[0]));
        Assert.Equal(PluginStatus.RemovedDataKept, (await lab.Plugins.GetAsync(PluginLab.ClassifierId, Ct))!.Status);
        Assert.Equal(JobState.Failed, (await lab.ClassifyAsync(PluginLab.ClassifierId)).State);

        Assert.Equal(PluginRemovalResult.Removed, await lab.Plugins.DeleteDataAsync(PluginLab.ClassifierId, Ct));
        Assert.False(Directory.Exists(lab.Layout.DataFolder(PluginLab.ClassifierId)));
        Assert.Empty(await lab.LabelsOfAsync(ids[0]));
        Assert.Null(await lab.Plugins.GetAsync(PluginLab.ClassifierId, Ct));

        // The user's archive is intact: every item, and the unrelated file.
        Assert.Equal(3, await lab.PluginCatalog.CountItemsAsync(PluginItemScope.All, Ct));
        Assert.Equal("mine", await File.ReadAllTextAsync(userFile, Ct));
    }

    [Fact]
    public async Task Removing_one_plugin_with_data_leaves_the_other_plugins_data_alone()
    {
        using var lab = await PluginLab.CreateAsync();
        var ids = await lab.AddItemsAsync(2);
        await lab.InstallAndEnableClassifierAsync();
        await lab.InstallFaultAsync("ok");
        Assert.Equal(JobState.Completed, (await lab.ClassifyAsync(PluginLab.ClassifierId)).State);
        Assert.Equal(JobState.Completed, (await lab.ClassifyAsync(PluginLab.FaultId)).State);
        Assert.Equal(PluginRemovalResult.Removed, await lab.Plugins.RemoveAsync(PluginLab.FaultId, removeData: true, Ct));
        Assert.True(File.Exists(Path.Combine(lab.Layout.DataFolder(PluginLab.ClassifierId), "classifier-state.json")));
        Assert.All(await lab.LabelsOfAsync(ids[0]), l => Assert.Equal(PluginLab.ClassifierId, l.PluginId));
        Assert.NotEmpty(await lab.LabelsOfAsync(ids[0]));
    }

    [Fact]
    public async Task Removal_after_a_plugin_failure_and_while_disabled_works()
    {
        using var lab = await PluginLab.CreateAsync();
        await lab.AddItemsAsync(1);
        await lab.InstallFaultAsync("crash");
        Assert.Equal(JobState.Failed, (await lab.ClassifyAsync(PluginLab.FaultId)).State);
        Assert.Equal(PluginRemovalResult.Removed, await lab.Plugins.RemoveAsync(PluginLab.FaultId, removeData: true, Ct));

        await lab.InstallAndEnableClassifierAsync();
        await lab.Plugins.DisableAsync(PluginLab.ClassifierId, Ct);
        Assert.Equal(PluginRemovalResult.Removed, await lab.Plugins.RemoveAsync(PluginLab.ClassifierId, removeData: true, Ct));
        Assert.Empty(await lab.Plugins.ListAsync(Ct));
    }

    /// <summary>
    /// Check #2: a plugin file still held for a moment when removal starts (a host that is just ending, a scanner) no longer turns
    /// the removal into "incomplete"; seen as a load-dependent failure of the Plugins page test.
    /// </summary>
    [Fact]
    public async Task A_file_held_for_a_moment_when_removal_starts_does_not_make_the_removal_incomplete()
    {
        using var lab = await PluginLab.CreateAsync();
        var record = await lab.InstallAsync(PluginLab.ClassifierPackage);
        var dll = Path.Combine(lab.Layout.PackageFolder(record.Id, record.Folder), "ArchiveX.Sample.MetadataClassifier.dll");
        var held = new FileStream(dll, FileMode.Open, FileAccess.Read, FileShare.None);
        var release = Task.Run(async () =>
        {
            await Task.Delay(300, Ct);
            await held.DisposeAsync();
        }, Ct);

        var result = await lab.Plugins.RemoveAsync(record.Id, removeData: true, Ct);
        await release;

        Assert.Equal(PluginRemovalResult.Removed, result);
        Assert.Null(await lab.Plugins.GetAsync(record.Id, Ct));
        Assert.False(Directory.Exists(lab.Layout.PluginPackagesFolder(record.Id)));
    }

    [Fact]
    public async Task An_incomplete_removal_is_recorded_and_finished_at_the_next_start()
    {
        using var lab = await PluginLab.CreateAsync();
        var record = await lab.InstallAsync(PluginLab.ClassifierPackage);
        var dll = Path.Combine(lab.Layout.PackageFolder(record.Id, record.Folder), "ArchiveX.Sample.MetadataClassifier.dll");
        PluginRemovalResult result;
        using (new FileStream(dll, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            result = await lab.Plugins.RemoveAsync(record.Id, removeData: true, Ct);
        }

        Assert.Equal(PluginRemovalResult.Incomplete, result);
        var info = (await lab.Plugins.GetAsync(record.Id, Ct))!;
        Assert.Equal(PluginStatus.RemovalIncomplete, info.Status);
        Assert.Contains(info.Record.Failures, f => f.Kind == PluginFailureKind.RemovalFailed);
        await lab.RestartAsync();
        Assert.True(await lab.Plugins.RecoverAsync(Ct) > 0);
        Assert.Null(await lab.Plugins.GetAsync(record.Id, Ct));
        Assert.False(Directory.Exists(lab.Layout.PluginPackagesFolder(record.Id)));
    }

    [Fact]
    public async Task Interrupted_installs_leave_nothing_after_recovery()
    {
        using var directory = new TestDirectory();
        using (var lab = await PluginLab.CreateAsync(directory, ownsDirectory: false))
        {
            await lab.InstallAsync(PluginLab.ClassifierPackage);
            // Simulate crashes at two points: an unpacked staging folder and a finalized folder the registry never got to name.
            Directory.CreateDirectory(Path.Combine(lab.Layout.Staging, "abc", "lib"));
            File.WriteAllText(Path.Combine(lab.Layout.Staging, "abc", "lib", "x.dll"), "half");
            File.WriteAllText(Path.Combine(lab.Layout.Staging, "def.axplugin"), "half");
            Directory.CreateDirectory(lab.Layout.PackageFolder(PluginLab.ClassifierId, "1.1.0-deadbeef0000"));
            await lab.RestartAsync();
            Assert.True(await lab.Plugins.RecoverAsync(Ct) >= 3);
            Assert.Empty(Directory.EnumerateFileSystemEntries(lab.Layout.Staging));
            Assert.Single(Directory.GetDirectories(lab.Layout.PluginPackagesFolder(PluginLab.ClassifierId)));
            Assert.Equal(PluginStatus.Disabled, (await lab.Plugins.GetAsync(PluginLab.ClassifierId, Ct))!.Status);
        }
    }

    [Fact]
    public async Task Files_changed_after_installation_stop_the_plugin_from_running()
    {
        using var lab = await PluginLab.CreateAsync();
        await lab.AddItemsAsync(1);
        var record = await lab.InstallAndEnableClassifierAsync();
        File.AppendAllText(Path.Combine(lab.Layout.PackageFolder(record.Id, record.Folder), "ArchiveX.Sample.MetadataClassifier.dll"), "tampered");
        Assert.Equal(JobState.Failed, (await lab.ClassifyAsync(PluginLab.ClassifierId)).State);
        Assert.Contains((await lab.Plugins.GetAsync(record.Id, Ct))!.Record.Failures, f => f.Kind == PluginFailureKind.IntegrityFailed);
    }

    [Fact]
    public async Task A_corrupt_registry_is_set_aside_and_the_previous_version_is_used()
    {
        using var lab = await PluginLab.CreateAsync();
        await lab.InstallAsync(PluginLab.ClassifierPackage);
        await lab.InstallAsync(PluginLab.ExporterPackage); // second save: registry.json.bak now holds the first state
        await lab.RestartAsync();
        File.WriteAllText(lab.Layout.RegistryFile, "{ broken");
        await lab.RestartAsync();
        var list = await lab.Plugins.ListAsync(Ct);
        Assert.Single(list);
        Assert.Single(Directory.GetFiles(lab.Layout.Root, "registry.json.corrupt-*"));
    }
}
