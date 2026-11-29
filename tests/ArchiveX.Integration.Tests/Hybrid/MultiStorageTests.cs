using ArchiveX.Application.Catalog;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Organization;
using ArchiveX.Application.Sources;
using ArchiveX.Domain.Jobs;
using ArchiveX.Domain.Library;
using ArchiveX.Indexing;
using ArchiveX.Indexing.Scanning;
using ArchiveX.Storage;
using ArchiveX.Tests.Support;

namespace ArchiveX.Integration.Tests.Hybrid;

/// <summary>
/// Phase 15 acceptance tests on real SQLite catalogs and real folders under %TEMP%: disconnects during scans, reconnection,
/// drive-letter changes (session-local <c>subst</c> mappings), identity mismatches, overlap across path forms, pausable scans,
/// file-ID rename detection and removing a folder that still has items. Unplugged devices and silent shares are simulated with
/// <see cref="ScriptedStorageInspector"/> or by removing a test-only drive mapping; no real device or share is touched.
/// </summary>
public partial class MultiStorageTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Rig : IDisposable
    {
        private Rig(TestLibrary library, ScriptedStorageInspector storage, string root)
        {
            Library = library;
            Storage = storage;
            Root = root;
        }

        public TestLibrary Library { get; }

        public ScriptedStorageInspector Storage { get; }

        public string Root { get; }

        public Source Source { get; set; } = null!;

        public ISourceService Sources => Library.Get<ISourceService>();

        public SourceStorageService Service => Library.Get<SourceStorageService>();

        public ISourceStateStore States => Library.Get<ISourceStateStore>();

        public FolderScanner Scanner => (FolderScanner)Library.Get<IFolderScanner>();

        public static async Task<Rig> CreateAsync(Action<string>? populate = null, bool register = true)
        {
            var storage = new ScriptedStorageInspector();
            var library = await HybridFixture.CreateLibraryAsync(storage);
            var root = library.Directory.Combine("Arşiv");
            Directory.CreateDirectory(root);
            (populate ?? Standard)(root);
            var rig = new Rig(library, storage, root);
            if (register)
            {
                rig.Source = await rig.Sources.RegisterAsync(root, null, Ct);
            }

            return rig;
        }

        public Task<ScanResult> ScanAsync() => Scanner.ScanAsync(Source.Id, null, Ct);

        public async Task<Source> CurrentAsync() => (await Sources.GetAsync(Source.Id, Ct))!;

        public async Task<IReadOnlyList<LibraryItem>> ItemsAsync(bool trashed = false) =>
            (await Library.Catalog.QueryItemsAsync(new ItemQuery { PageSize = 500, Trashed = trashed }, Ct)).Items;

        public void Dispose() => Library.Dispose();
    }

    private static void Standard(string root)
    {
        HybridFixture.WriteFile(Path.Combine(root, "rapor.pdf"), 1000, 1);
        HybridFixture.WriteFile(Path.Combine(root, "Fotoğraflar", "tatil.jpg"), 2000, 2);
        HybridFixture.WriteFile(Path.Combine(root, "Fotoğraflar", "2024", "kış.png"), 3000, 3);
        HybridFixture.WriteFile(Path.Combine(root, "Müzik", "şarkı.mp3"), 4000, 4);
    }

    // ------------------------------------------------------------------ disconnects

    [Fact]
    public async Task Disconnecting_during_a_scan_marks_nothing_missing_or_deleted()
    {
        using var rig = await Rig.CreateAsync();
        Assert.Equal(4, (await rig.ScanAsync()).Added);
        var scans = 0;
        rig.Scanner.AfterDirectory = _ =>
        {
            if (++scans == 1)
            {
                rig.Storage.Override = _ => ScriptedStorageInspector.Absent(); // the drive is pulled after the first folder
            }
        };

        var result = await rig.ScanAsync();

        Assert.Equal(ScanOutcome.SourceOffline, result.Outcome);
        Assert.Equal(0, result.MarkedMissing);
        var items = await rig.ItemsAsync();
        Assert.Equal(4, items.Count);
        Assert.All(items, i => Assert.Equal(AvailabilityStatus.Offline, i.Availability));
        Assert.Equal(SourceState.Offline, (await rig.CurrentAsync()).State);
    }

    [Fact]
    public async Task A_real_drive_mapping_vanishing_mid_walk_stops_the_scan_before_reconciliation()
    {
        using var rig = await Rig.CreateAsync(register: false);
        using var drive = SubstDrive.Create(rig.Root);
        Assert.SkipWhen(drive is null, SubstDrive.SkipReason ?? "no letter");
        rig.Source = await rig.Sources.RegisterAsync(drive!.Root, "USB", Ct);
        Assert.Equal(4, (await rig.ScanAsync()).Added);
        HybridFixture.WriteFile(Path.Combine(rig.Root, "Z-son", "yeni.txt"), 10, 9); // listed late: after the mapping is gone
        rig.Scanner.AfterDirectory = _ => drive.Remove();

        var result = await rig.ScanAsync();

        Assert.Equal(ScanOutcome.SourceOffline, result.Outcome);
        Assert.True(result.DisconnectedDuringScan);
        Assert.Equal(0, result.MarkedMissing);
        Assert.All(await rig.ItemsAsync(), i => Assert.NotEqual(AvailabilityStatus.Missing, i.Availability));
        Assert.Equal(4, (await rig.ItemsAsync()).Count);
        Assert.Contains((await rig.CurrentAsync()).State, new[] { SourceState.Offline, SourceState.Unreachable });
    }

    [Fact]
    public async Task Access_denied_makes_files_inaccessible_never_missing()
    {
        using var rig = await Rig.CreateAsync();
        await rig.ScanAsync();
        rig.Storage.Override = _ => ScriptedStorageInspector.Denied();

        var result = await rig.ScanAsync();

        Assert.Equal(ScanOutcome.SourceInaccessible, result.Outcome);
        Assert.All(await rig.ItemsAsync(), i => Assert.Equal(AvailabilityStatus.Inaccessible, i.Availability));
        Assert.Equal(SourceState.AccessDenied, (await rig.CurrentAsync()).State);
    }

    // ------------------------------------------------------------------ reconnection

    [Fact]
    public async Task Reconnection_returns_files_to_available_and_reconciles_only_what_changed()
    {
        using var rig = await Rig.CreateAsync();
        await rig.ScanAsync();
        var tag = await rig.Library.Tags.CreateAsync("tatil", null, Ct);
        var holiday = (await rig.ItemsAsync()).Single(i => i.DisplayName == "tatil.jpg");
        await rig.Library.Tags.AssignAsync(tag.Id, [holiday.Id], Ct);
        rig.Storage.Override = _ => ScriptedStorageInspector.Absent();
        await rig.Service.CheckAsync(rig.Source.Id, queueScanOnReconnect: false, Ct);
        Assert.All(await rig.ItemsAsync(), i => Assert.Equal(AvailabilityStatus.Offline, i.Availability));

        // While "unplugged": one file changes, one is deleted, one is added.
        HybridFixture.WriteFile(Path.Combine(rig.Root, "rapor.pdf"), 1500, 7);
        File.Delete(Path.Combine(rig.Root, "Müzik", "şarkı.mp3"));
        HybridFixture.WriteFile(Path.Combine(rig.Root, "yeni.txt"), 20, 8);
        rig.Storage.Override = null;

        var check = await rig.Service.CheckAsync(rig.Source.Id, queueScanOnReconnect: true, Ct);

        Assert.Equal(SourceState.Available, check!.Check.State);
        Assert.True(check.ScanQueued);
        var queued = await rig.Library.Get<IJobStore>().ListAsync(new JobListQuery { Kind = JobKind.FolderScan }, Ct);
        Assert.Single(queued);
        Assert.Equal(4, (await rig.ItemsAsync()).Count(i => i.Availability == AvailabilityStatus.Available)); // lifted at once; the scan decides

        var scan = await rig.ScanAsync();

        Assert.Equal(1, scan.Added);
        Assert.Equal(1, scan.Updated);
        Assert.Equal(1, scan.MarkedMissing);
        var items = await rig.ItemsAsync();
        Assert.Equal(5, items.Count); // the missing one is kept, never deleted
        Assert.Equal(AvailabilityStatus.Missing, items.Single(i => i.DisplayName == "şarkı.mp3").Availability);
        Assert.Contains(tag.Id, (await rig.Library.Tags.GetTagsForItemAsync(holiday.Id, Ct)).Select(t => t.Id));
    }

    [Fact]
    public async Task A_drive_letter_change_reassociates_the_source_without_duplicate_items()
    {
        using var rig = await Rig.CreateAsync(register: false);
        using var first = SubstDrive.Create(rig.Root);
        Assert.SkipWhen(first is null, SubstDrive.SkipReason ?? "no letter");
        rig.Source = await rig.Sources.RegisterAsync(Path.Combine(first!.Root, "Fotoğraflar"), "USB", Ct);
        Assert.Equal(2, (await rig.ScanAsync()).Added);
        var before = await rig.ItemsAsync();
        var tag = await rig.Library.Tags.CreateAsync("korunur", null, Ct);
        await rig.Library.Tags.AssignAsync(tag.Id, before.Select(i => i.Id).ToList(), Ct);

        // The device comes back under another letter. Volume enumeration does not list subst letters, so it is scripted to
        // report the new letter as a mount point of the same volume; everything else (probe, identity, paths) is real.
        first.Remove();
        using var second = SubstDrive.Create(rig.Root, avoid: first.Letter);
        Assert.SkipWhen(second is null, SubstDrive.SkipReason ?? "no second letter");
        var serial = (await rig.CurrentAsync()).Identity.VolumeSerial;
        rig.Storage.Volumes = () => [new MountedVolume(second!.Root, serial, null, StorageClass.Fixed)];

        var check = await rig.Service.CheckAsync(rig.Source.Id, queueScanOnReconnect: false, Ct);

        Assert.Equal(Path.Combine(second!.Root, "Fotoğraflar"), check!.RelocatedTo);
        var moved = await rig.CurrentAsync();
        Assert.Equal(Path.Combine(second.Root, "Fotoğraflar"), moved.RootPath);
        Assert.NotNull(moved.RelocatingFrom);

        var scan = await rig.ScanAsync();

        Assert.Equal(2, scan.Relocated);
        Assert.Equal(0, scan.Added);
        Assert.Equal(0, scan.MarkedMissing);
        var after = await rig.ItemsAsync();
        Assert.Equal(before.Select(i => i.Id).Order(), after.Select(i => i.Id).Order()); // same items, no duplicates
        Assert.All(after, i => Assert.Equal(AvailabilityStatus.Available, i.Availability));
        var item = await rig.Library.Catalog.FindByPathAsync(Path.Combine(second.Root, "Fotoğraflar", "tatil.jpg"), Ct);
        Assert.NotNull(item);
        Assert.Contains(tag.Id, (await rig.Library.Tags.GetTagsForItemAsync(item.Id, Ct)).Select(t => t.Id));
        Assert.Null((await rig.CurrentAsync()).RelocatingFrom);
    }

    [Fact]
    public async Task A_disconnected_drive_root_is_not_offered_somewhere_it_is_not()
    {
        // Real-app walk finding: a source registered at a subst drive root was offered "C:\" (same volume serial) once the
        // mapping was gone. Only the same folder, verified, may be offered for a volume root.
        using var rig = await Rig.CreateAsync(register: false);
        using var drive = SubstDrive.Create(rig.Root);
        Assert.SkipWhen(drive is null, SubstDrive.SkipReason ?? "no letter");
        rig.Source = await rig.Sources.RegisterAsync(drive!.Root, "USB", Ct);
        drive.Remove();

        var check = await rig.Service.CheckAsync(rig.Source.Id, false, Ct);

        Assert.Equal(SourceState.Offline, check!.Check.State);
        Assert.Null(check.Check.CandidatePath);
        Assert.Null(check.RelocatedTo);
        Assert.Null((await rig.CurrentAsync()).CandidatePath);
    }

    [Fact]
    public async Task An_interrupted_path_rewrite_finishes_after_a_restart()
    {
        using var rig = await Rig.CreateAsync(register: false);
        using var first = SubstDrive.Create(rig.Root);
        Assert.SkipWhen(first is null, SubstDrive.SkipReason ?? "no letter");
        rig.Source = await rig.Sources.RegisterAsync(first!.Root, "USB", Ct);
        await rig.ScanAsync();
        first.Remove();
        using var second = SubstDrive.Create(rig.Root, avoid: first.Letter);
        Assert.SkipWhen(second is null, SubstDrive.SkipReason ?? "no second letter");

        await rig.Service.RelocateAsync(rig.Source.Id, second!.Root, confirmedByUser: false, Ct);
        Assert.Equal(2, await rig.States.RelocateBatchAsync(rig.Source.Id, 2, Ct)); // two of four paths, then "killed"
        rig.Library.CloseKeepingFiles();
        using var reopened = await TestLibrary.CreateAsync(rig.Library.Directory, s => ScriptedStorageInspector.Register(
            s.AddArchiveXStorage().AddArchiveXIndexing(), new ScriptedStorageInspector()));

        var scan = await reopened.Get<IFolderScanner>().ScanAsync(rig.Source.Id, null, Ct);

        Assert.Equal(2, scan.Relocated);
        Assert.Equal(0, scan.Added);
        Assert.Equal(0, scan.MarkedMissing);
        var items = (await reopened.Catalog.QueryItemsAsync(new ItemQuery(), Ct)).Items;
        Assert.Equal(4, items.Count);
        foreach (var item in items)
        {
            var locations = await reopened.Catalog.GetLocationsAsync(item.Id, Ct);
            Assert.All(locations, l => Assert.StartsWith(second.Root, l.Path!, StringComparison.OrdinalIgnoreCase));
        }
    }

    // ------------------------------------------------------------------ identity

    [Fact]
    public async Task Another_device_at_the_registered_path_is_never_scanned_until_the_user_confirms()
    {
        using var rig = await Rig.CreateAsync();
        await rig.ScanAsync();
        var real = await rig.Storage.RealProbeAsync(rig.Root);
        rig.Storage.Override = _ => ScriptedStorageInspector.OtherDevice(real);
        HybridFixture.WriteFile(Path.Combine(rig.Root, "başka-cihaz.bin"), 10, 5);

        var result = await rig.ScanAsync();

        Assert.Equal(ScanOutcome.IdentityMismatch, result.Outcome);
        Assert.Equal(0, result.Added);
        Assert.Equal(0, result.MarkedMissing);
        Assert.Equal(4, (await rig.ItemsAsync()).Count);
        Assert.All(await rig.ItemsAsync(), i => Assert.Equal(AvailabilityStatus.Offline, i.Availability));
        var state = await rig.CurrentAsync();
        Assert.Equal(SourceState.IdentityMismatch, state.State);
        Assert.Equal("different-volume", state.StateDetail);

        var check = await rig.Service.CheckRelocationAsync(rig.Source.Id, rig.Root, Ct);
        Assert.True(check.NeedsConfirmation);
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Service.RelocateAsync(rig.Source.Id, rig.Root, confirmedByUser: false, Ct));

        await rig.Service.RelocateAsync(rig.Source.Id, rig.Root, confirmedByUser: true, Ct);
        var scan = await rig.ScanAsync();

        Assert.Equal(ScanOutcome.Completed, scan.Outcome);
        Assert.Equal(1, scan.Added);
        Assert.Equal(SourceState.Available, (await rig.CurrentAsync()).State);
    }

    /// <summary>
    /// Check #2 (CHECK2-020): another medium behind the registered drive letter, before the monitor noticed. Planning probes the folders
    /// it touches, so the rows are skipped instead of being planned from the stale "available" state.
    /// </summary>
    [Fact]
    public async Task Planning_a_file_operation_notices_a_swapped_medium_at_once()
    {
        using var rig = await Rig.CreateAsync();
        await rig.ScanAsync();
        var item = (await rig.Library.Catalog.FindByPathAsync(Path.Combine(rig.Root, "rapor.pdf"), Ct))!;
        var real = await rig.Storage.RealProbeAsync(rig.Root);
        rig.Storage.Override = _ => ScriptedStorageInspector.OtherDevice(real);
        Assert.Equal(SourceState.Available, (await rig.CurrentAsync()).State); // the stored state is still the old one

        var destination = rig.Library.Directory.Combine("hedef");
        Directory.CreateDirectory(destination);
        var plan = await rig.Library.Get<ArchiveX.Application.FileOperations.IFileOperationService>().PlanAsync(
            new ArchiveX.Application.FileOperations.FileOperationRequest(ArchiveX.Domain.FileOperations.FileOperationKind.Copy,
                [new ArchiveX.Application.FileOperations.OperationTarget(item.Id)]) { Destination = destination }, Ct);

        var row = Assert.Single(plan.Items);
        Assert.Equal(ArchiveX.Domain.FileOperations.OperationItemAction.Skip, row.Action);
        Assert.NotEqual(SourceState.Available, (await rig.CurrentAsync()).State);
    }

    [Fact]
    public async Task A_recreated_folder_at_the_same_path_needs_confirmation()
    {
        using var rig = await Rig.CreateAsync();
        await rig.ScanAsync();
        Directory.Delete(rig.Root, recursive: true);
        Directory.CreateDirectory(rig.Root);
        HybridFixture.WriteFile(Path.Combine(rig.Root, "rapor.pdf"), 1000, 1);

        var result = await rig.ScanAsync();

        Assert.Equal(ScanOutcome.IdentityMismatch, result.Outcome);
        Assert.Equal("different-folder", (await rig.CurrentAsync()).StateDetail);
        Assert.Equal(0, result.MarkedMissing);
    }

    [Fact]
    public async Task A_missing_folder_on_another_device_at_the_old_letter_is_offline_not_missing()
    {
        using var rig = await Rig.CreateAsync();
        await rig.ScanAsync();
        rig.Storage.Override = _ => new StorageProbe(StorageReachability.FolderMissing, StorageIdentity.None, new StorageFacts { Class = StorageClass.Removable })
        {
            VolumeSerialOfMissingFolder = 0x0BAD_F00D,
        };

        var result = await rig.ScanAsync();

        Assert.Equal(ScanOutcome.SourceOffline, result.Outcome);
        Assert.Equal(0, result.MarkedMissing);
        Assert.All(await rig.ItemsAsync(), i => Assert.Equal(AvailabilityStatus.Offline, i.Availability));
    }

    // ------------------------------------------------------------------ overlap across path forms

    [Fact]
    public async Task The_same_folder_through_a_subst_drive_is_refused_as_overlapping()
    {
        using var rig = await Rig.CreateAsync();
        using var drive = SubstDrive.Create(rig.Library.Directory.Path);
        Assert.SkipWhen(drive is null, SubstDrive.SkipReason ?? "no letter");

        var alias = Path.Combine(drive!.Root, "Arşiv");
        var same = await Assert.ThrowsAsync<CatalogConflictException>(() => rig.Sources.RegisterAsync(alias, null, Ct));
        var inside = await Assert.ThrowsAsync<CatalogConflictException>(() => rig.Sources.RegisterAsync(Path.Combine(alias, "Müzik"), null, Ct));
        var around = await Assert.ThrowsAsync<CatalogConflictException>(() => rig.Sources.RegisterAsync(drive.Root, null, Ct));

        Assert.Contains("overlaps", same.Message, StringComparison.Ordinal);
        Assert.Contains("overlaps", inside.Message, StringComparison.Ordinal);
        Assert.Contains("overlaps", around.Message, StringComparison.Ordinal);
        Assert.Single(await rig.Sources.ListSourcesAsync(Ct));
    }

    [Fact]
    public async Task The_same_folder_through_the_loopback_share_is_refused_as_overlapping()
    {
        using var rig = await Rig.CreateAsync();
        var unc = LoopbackShare.ToUnc(rig.Root);
        Assert.SkipWhen(unc is null, LoopbackShare.SkipReason);

        await Assert.ThrowsAsync<CatalogConflictException>(() => rig.Sources.RegisterAsync(unc!, null, Ct));
        await Assert.ThrowsAsync<CatalogConflictException>(() => rig.Sources.RegisterAsync(Path.Combine(unc!, "Fotoğraflar"), null, Ct));
        await Assert.ThrowsAsync<CatalogConflictException>(() => rig.Sources.RegisterAsync(LoopbackShare.ToUnc(rig.Library.Directory.Path)!, null, Ct));
    }

    [Fact]
    public async Task An_alias_is_refused_even_while_the_registered_drive_is_disconnected()
    {
        using var rig = await Rig.CreateAsync(register: false);
        using (var drive = SubstDrive.Create(rig.Root))
        {
            Assert.SkipWhen(drive is null, SubstDrive.SkipReason ?? "no letter");
            rig.Source = await rig.Sources.RegisterAsync(drive!.Root, "USB", Ct);
        }

        // The mapping is gone (the "USB drive" is unplugged); its real folder is offered under its other spelling.
        var error = await Assert.ThrowsAsync<CatalogConflictException>(() => rig.Sources.RegisterAsync(rig.Root, null, Ct));
        Assert.Contains("subst", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Network_share_registration_records_network_storage()
    {
        using var rig = await Rig.CreateAsync(register: false);
        var unc = LoopbackShare.ToUnc(rig.Root);
        Assert.SkipWhen(unc is null, LoopbackShare.SkipReason);

        rig.Source = await rig.Sources.RegisterAsync(unc!, "NAS", Ct);
        var scan = await rig.ScanAsync();

        var source = await rig.CurrentAsync();
        Assert.Equal(StorageClass.Network, source.StorageClass);
        Assert.Equal(SourceState.Available, source.State);
        Assert.Equal(4, scan.Added);
        Assert.All(await rig.ItemsAsync(), i => Assert.Equal(AvailabilityStatus.Available, i.Availability));
        Assert.NotNull(await rig.Library.Catalog.FindByPathAsync(Path.Combine(unc!, "Müzik", "şarkı.mp3"), Ct));
    }

    // ------------------------------------------------------------------ pausable scans and renames

    [Fact]
    public async Task A_paused_scan_resumes_from_its_checkpoint_with_the_same_result_as_one_run()
    {
        using var rig = await Rig.CreateAsync(root =>
        {
            for (var d = 0; d < 12; d++)
            {
                for (var f = 0; f < 5; f++)
                {
                    HybridFixture.WriteFile(Path.Combine(root, $"klasör-{d:00}", $"dosya-{f}.bin"), 100 + f, d * 10 + f);
                }
            }
        });
        await rig.ScanAsync();
        File.Move(Path.Combine(rig.Root, "klasör-03", "dosya-1.bin"), Path.Combine(rig.Root, "klasör-03", "yeniden-adlandı.bin"));
        File.Delete(Path.Combine(rig.Root, "klasör-07", "dosya-2.bin"));
        HybridFixture.WriteFile(Path.Combine(rig.Root, "klasör-11", "yeni.bin"), 77, 77);

        ScanCheckpoint? saved = null;
        using var pause = new CancellationTokenSource();
        var listed = 0;
        rig.Scanner.AfterDirectory = _ =>
        {
            if (++listed == 6)
            {
                pause.Cancel(); // "Pause" after the checkpoint following the fifth folder
            }
        };
        var paused = await rig.Scanner.RunAsync(rig.Source.Id, new ScanControl
        {
            CheckpointInterval = TimeSpan.Zero,
            SaveCheckpoint = c =>
            {
                saved = c;
                return Task.CompletedTask;
            },
        }, pause.Token);
        rig.Scanner.AfterDirectory = null;

        Assert.Equal(ScanOutcome.Cancelled, paused.Outcome);
        Assert.NotNull(saved);
        Assert.NotEmpty(saved.Pending);
        Assert.Equal(0, paused.MarkedMissing); // nothing decided before the walk completes

        var resumed = await rig.Scanner.RunAsync(rig.Source.Id, new ScanControl { ResumeFrom = saved }, Ct);

        Assert.True(resumed.Resumed);
        Assert.Equal(ScanOutcome.Completed, resumed.Outcome);
        Assert.Equal(60, resumed.FilesSeen);
        Assert.Equal(1, resumed.Moved);
        Assert.Equal(1, resumed.MarkedMissing);
        var items = await rig.ItemsAsync();
        Assert.Equal(61, items.Count);
        Assert.Single(items, i => i.Availability == AvailabilityStatus.Missing);
        var again = await rig.ScanAsync();
        Assert.Equal(0, again.Added + again.Updated + again.Moved); // converged: nothing redone or left behind
    }

    [Fact]
    public async Task A_checkpoint_from_an_older_scan_is_ignored()
    {
        using var rig = await Rig.CreateAsync();
        await rig.ScanAsync();
        var stale = new ScanCheckpoint { ScanNumber = 1, Pending = [Path.Combine(rig.Root, "Müzik")] };
        await rig.ScanAsync(); // scan number moves on

        var result = await rig.Scanner.RunAsync(rig.Source.Id, new ScanControl { ResumeFrom = stale }, Ct);

        Assert.False(result.Resumed);
        Assert.Equal(4, result.FilesSeen); // a complete walk, not just the stale folder
    }

    [Fact]
    public async Task A_file_moved_to_another_folder_and_renamed_keeps_its_item_by_file_id()
    {
        using var rig = await Rig.CreateAsync();
        var first = await rig.ScanAsync();
        var probe = await rig.Storage.RealProbeAsync(rig.Root);
        Assert.SkipWhen(!probe.Facts.UsesFileIds, "File IDs are used on local NTFS only; %TEMP% is on " + probe.Facts.FileSystem);
        Assert.Equal(4, first.Added);
        var song = await rig.Library.Catalog.FindByPathAsync(Path.Combine(rig.Root, "Müzik", "şarkı.mp3"), Ct);
        var tag = await rig.Library.Tags.CreateAsync("favori-şarkı", null, Ct);
        await rig.Library.Tags.AssignAsync(tag.Id, [song!.Id], Ct);

        Directory.CreateDirectory(Path.Combine(rig.Root, "Arşivlenmiş"));
        File.Move(Path.Combine(rig.Root, "Müzik", "şarkı.mp3"), Path.Combine(rig.Root, "Arşivlenmiş", "eski-kayıt.mp3"));
        var scan = await rig.ScanAsync();

        Assert.Equal(1, scan.Moved);
        Assert.Equal(1, scan.MovedByFileId);
        Assert.Equal(0, scan.Added);
        Assert.Equal(0, scan.MarkedMissing);
        var moved = await rig.Library.Catalog.FindByPathAsync(Path.Combine(rig.Root, "Arşivlenmiş", "eski-kayıt.mp3"), Ct);
        Assert.Equal(song.Id, moved!.Id);
        Assert.Contains(tag.Id, (await rig.Library.Tags.GetTagsForItemAsync(song.Id, Ct)).Select(t => t.Id));
    }

    [Fact]
    public async Task Without_file_ids_a_moved_and_renamed_file_is_a_new_item_and_the_old_one_is_kept_missing()
    {
        using var rig = await Rig.CreateAsync();
        rig.Scanner.DisableNativeListing = true; // as on file systems or servers without the directory file-ID class
        await rig.ScanAsync();
        Directory.CreateDirectory(Path.Combine(rig.Root, "Arşivlenmiş"));
        File.Move(Path.Combine(rig.Root, "Müzik", "şarkı.mp3"), Path.Combine(rig.Root, "Arşivlenmiş", "eski-kayıt.mp3"));

        var scan = await rig.ScanAsync();

        Assert.Equal(0, scan.Moved);
        Assert.Equal(1, scan.Added);
        Assert.Equal(1, scan.MarkedMissing);
    }

    [Fact]
    public async Task Native_listing_and_the_dotnet_enumerator_see_the_same_files()
    {
        using var dir = new TestDirectory();
        Standard(dir.Path);
        HybridFixture.WriteFile(Path.Combine(dir.Path, new string('u', 120), new string('ğ', 120), "uzun-yol.bin"), 5, 5); // > 260 chars
        foreach (var folder in Directory.EnumerateDirectories(dir.Path, "*", SearchOption.AllDirectories).Append(dir.Path))
        {
            var native = new List<DirectoryEntry>();
            Assert.True(DirectoryLister.TryList(folder, native));
            var expected = new DirectoryInfo(folder).EnumerateFileSystemInfos().ToDictionary(e => e.Name, StringComparer.Ordinal);
            Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), native.Select(e => e.Name).Order(StringComparer.Ordinal));
            foreach (var entry in native)
            {
                var info = expected[entry.Name];
                Assert.Equal(info is DirectoryInfo, entry.IsDirectory);
                Assert.Equal(info.LastWriteTimeUtc, entry.LastWriteUtc);
                if (info is FileInfo file)
                {
                    Assert.Equal(file.Length, entry.Size);
                    Assert.NotEqual(0, entry.FileId);
                }
            }
        }
    }

    // ------------------------------------------------------------------ removal with items

    [Fact]
    public async Task Removing_a_folder_with_items_trashes_only_items_without_other_copies_and_never_touches_files()
    {
        using var rig = await Rig.CreateAsync();
        await rig.ScanAsync();
        var snapshot = HybridFixture.Snapshot(rig.Root);
        var report = await rig.Library.Catalog.FindByPathAsync(Path.Combine(rig.Root, "rapor.pdf"), Ct);
        var elsewhere = rig.Library.Directory.Combine("kopya", "rapor.pdf");
        HybridFixture.WriteFile(elsewhere, 1000, 1);
        await rig.Library.Catalog.AddLocationAsync(report!.Id, new NewReferencedLocation(elsewhere, 1000), Ct);

        var preview = await rig.Service.PreviewRemovalAsync(rig.Source.Id, Ct);
        Assert.Equal(new SourceRemovalPreview(3, 1, 0), preview);

        var job = await rig.Service.RemoveWithItemsAsync(rig.Source.Id, Ct);
        Assert.Equal(JobKind.SourceRemoval, job.Job.Kind);
        Assert.Empty(await rig.Sources.ListAsync(Ct)); // hidden at once
        Assert.Null(await rig.Service.CheckAsync(rig.Source.Id, true, Ct)); // never checked or scanned again
        Assert.Equal(ScanOutcome.SourceRemoved, (await rig.ScanAsync()).Outcome);
        while (await rig.States.RemoveBatchAsync(rig.Source.Id, 2, Ct) > 0)
        {
        }

        Assert.Equal(3, (await rig.ItemsAsync(trashed: true)).Count);
        Assert.Equal(report.Id, Assert.Single(await rig.ItemsAsync()).Id);
        Assert.Equal(snapshot, HybridFixture.Snapshot(rig.Root));

        var back = await rig.Sources.RegisterAsync(rig.Root, null, Ct); // adding it again restores the folder, not a duplicate
        Assert.Equal(rig.Source.Id, back.Id);
        Assert.Equal(SourceState.Available, back.State);
        // Check #2 (CHECK2-001): this used to assert that the items stay in Trash, contradicting the removal dialog ("Adding the same
        // folder again brings it back"). Adding the folder again now brings back exactly the items its removal trashed.
        Assert.Empty(await rig.ItemsAsync(trashed: true));
        Assert.Equal(4, (await rig.ItemsAsync()).Count);
        Assert.Equal(snapshot, HybridFixture.Snapshot(rig.Root));
    }

    // ------------------------------------------------------------------ Check #2: Trash is visible and restorable (CHECK2-001)

    private static async Task RemoveFolderAsync(Rig rig)
    {
        await rig.Service.RemoveWithItemsAsync(rig.Source.Id, Ct);
        while (await rig.States.RemoveBatchAsync(rig.Source.Id, 50, Ct) > 0)
        {
        }
    }

    [Fact]
    public async Task Items_of_a_removed_folder_are_listed_in_trash_with_reason_folder_and_metadata_counts()
    {
        using var rig = await Rig.CreateAsync();
        await rig.ScanAsync();
        var report = (await rig.Library.Catalog.FindByPathAsync(Path.Combine(rig.Root, "rapor.pdf"), Ct))!;
        var tag = await rig.Library.Tags.CreateAsync("Önemli", null, Ct);
        await rig.Library.Tags.AssignAsync(tag.Id, [report.Id], Ct);
        var collection = await rig.Library.Collections.CreateAsync("İş", null, null, Ct);
        await rig.Library.Collections.AddItemsAsync(collection.Id, [report.Id], Ct);

        await RemoveFolderAsync(rig);

        var trash = await rig.Library.Catalog.ListTrashAsync(0, 100, Ct);
        Assert.Equal(4, trash.Count);
        Assert.All(trash, e => Assert.Equal(TrashReason.FolderRemoved, e.Reason));
        Assert.All(trash, e => Assert.Equal(rig.Root, e.RemovedFolder));
        var entry = Assert.Single(trash, e => e.ItemId == report.Id);
        Assert.Equal(Path.Combine(rig.Root, "rapor.pdf"), entry.Path);
        Assert.Equal((1, 1), (entry.TagCount, entry.CollectionCount));
        Assert.Equal(2, (await rig.Library.Catalog.ListTrashAsync(2, 100, Ct)).Count); // paging
    }

    [Fact]
    public async Task Restoring_an_item_of_a_still_removed_folder_names_the_folder_instead_of_restoring_it()
    {
        using var rig = await Rig.CreateAsync();
        await rig.ScanAsync();
        await RemoveFolderAsync(rig);
        var ids = (await rig.ItemsAsync(trashed: true)).Select(i => i.Id).ToList();

        var result = await rig.Library.Catalog.RestoreFromTrashAsync(ids, Ct);

        Assert.Equal(0, result.Restored);
        Assert.Equal([rig.Root], result.FoldersToAddAgain);
        Assert.Equal(4, (await rig.ItemsAsync(trashed: true)).Count);
    }

    [Fact]
    public async Task Adding_the_removed_folder_again_brings_back_its_items_with_tags_collections_and_search()
    {
        Guid reportId, tagId, collectionId, keptInTrash;
        {
            using var rig = await Rig.CreateAsync();
            await rig.ScanAsync();
            var report = (await rig.Library.Catalog.FindByPathAsync(Path.Combine(rig.Root, "rapor.pdf"), Ct))!;
            reportId = report.Id;
            tagId = (await rig.Library.Tags.CreateAsync("Önemli", null, Ct)).Id;
            await rig.Library.Tags.AssignAsync(tagId, [report.Id], Ct);
            collectionId = (await rig.Library.Collections.CreateAsync("İş", null, null, Ct)).Id;
            await rig.Library.Collections.AddItemsAsync(collectionId, [report.Id], Ct);

            // Trashed by the user before the removal: must stay in Trash when the folder comes back.
            keptInTrash = (await rig.Library.Catalog.FindByPathAsync(Path.Combine(rig.Root, "Müzik", "şarkı.mp3"), Ct))!.Id;
            await rig.Library.Catalog.MoveToTrashAsync([keptInTrash], Ct);
            rig.Library.Clock.UtcNow = rig.Library.Clock.UtcNow.AddMinutes(5);

            await RemoveFolderAsync(rig);
            Assert.Equal(4, (await rig.ItemsAsync(trashed: true)).Count);
            Assert.Empty(await rig.Library.Search.SearchAsync(new SearchRequest("rapor"), Ct));

            var back = await rig.Sources.RegisterAsync(rig.Root, null, Ct);
            Assert.Equal(rig.Source.Id, back.Id);

            var trashed = await rig.ItemsAsync(trashed: true);
            Assert.Equal(keptInTrash, Assert.Single(trashed).Id);
            Assert.Contains(await rig.Library.Tags.GetTagsForItemAsync(reportId, Ct), t => t.Id == tagId);
            var inCollection = await rig.Library.Catalog.QueryItemsAsync(new ItemQuery { CollectionId = collectionId, PageSize = 10 }, Ct);
            Assert.Equal(reportId, Assert.Single(inCollection.Items).Id);
            Assert.Contains(await rig.Library.Search.SearchAsync(new SearchRequest("rapor"), Ct), h => h.Item.Id == reportId);

            // Survives a rescan: the scan finds the files at their catalogued paths, no duplicates.
            await rig.ScanAsync();
            Assert.Equal(3, (await rig.ItemsAsync()).Count);
            Assert.Equal(1L, await IntegrityAsync(rig.Library));
        }
    }

    [Fact]
    public async Task An_item_whose_file_went_to_the_recycle_bin_is_restored_in_the_catalog_and_reported_as_still_in_the_recycle_bin()
    {
        using var rig = await Rig.CreateAsync();
        await rig.ScanAsync();
        var report = (await rig.Library.Catalog.FindByPathAsync(Path.Combine(rig.Root, "rapor.pdf"), Ct))!;
        var location = Assert.Single(await rig.Library.Catalog.GetLocationsAsync(report.Id, Ct));
        await rig.Library.Catalog.SetLocationAvailabilityAsync(location.Id, AvailabilityStatus.Deleted, null, Ct);
        await rig.Library.Catalog.MoveToTrashAsync([report.Id], Ct);

        var entry = Assert.Single(await rig.Library.Catalog.ListTrashAsync(0, 10, Ct));
        Assert.Equal(TrashReason.FileRecycled, entry.Reason);

        var result = await rig.Library.Catalog.RestoreFromTrashAsync([report.Id], Ct);
        Assert.Equal((1, 1), (result.Restored, result.FilesInRecycleBin));
        Assert.Empty(result.FoldersToAddAgain);
        Assert.Empty(await rig.ItemsAsync(trashed: true));
        Assert.True(File.Exists(Path.Combine(rig.Root, "rapor.pdf"))); // the catalog changed; the disk did not
    }

    [Fact]
    public async Task Trash_and_restore_survive_a_restart()
    {
        var directory = new TestDirectory();
        Guid id;
        {
            var library = await TestLibrary.CreateAsync(directory);
            id = (await library.AddReferencedAsync("not.txt")).Id;
            await library.Catalog.MoveToTrashAsync([id], Ct);
            library.CloseKeepingFiles();
        }

        using (var reopened = await TestLibrary.CreateAsync(directory))
        {
            Assert.Equal(id, Assert.Single(await reopened.Catalog.ListTrashAsync(0, 10, Ct)).ItemId);
            Assert.Equal(1, (await reopened.Catalog.RestoreFromTrashAsync([id, id], Ct)).Restored); // duplicate ids restore once
            Assert.Empty(await reopened.Catalog.ListTrashAsync(0, 10, Ct));
            Assert.Equal(0, (await reopened.Catalog.RestoreFromTrashAsync([id], Ct)).Restored); // restoring twice is a no-op
            Assert.Equal(1L, await IntegrityAsync(reopened));
        }
    }

    /// <summary>1 when PRAGMA integrity_check is "ok" and foreign_key_check finds nothing.</summary>
    private static async Task<long> IntegrityAsync(TestLibrary library)
    {
        await using var c = library.Connections.Open();
        await using var check = c.CreateCommand();
        check.CommandText = "PRAGMA integrity_check";
        var ok = (string?)await check.ExecuteScalarAsync(Ct) == "ok";
        check.CommandText = "PRAGMA foreign_key_check";
        await using var reader = await check.ExecuteReaderAsync(Ct);
        return ok && !await reader.ReadAsync(Ct) ? 1 : 0;
    }

    [Fact]
    public async Task An_overlapping_folder_is_refused_while_a_removed_folder_holds_its_paths()
    {
        using var rig = await Rig.CreateAsync();
        await rig.ScanAsync();
        await rig.States.BeginRemovalAsync(rig.Source.Id, Ct);

        var error = await Assert.ThrowsAsync<CatalogConflictException>(() => rig.Sources.RegisterAsync(Path.Combine(rig.Root, "Fotoğraflar"), null, Ct));
        Assert.Contains("removed folder", error.Message, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ monitoring

    [Fact]
    public async Task The_monitor_notices_a_reconnected_drive_when_the_drive_letters_change()
    {
        using var rig = await Rig.CreateAsync();
        await rig.ScanAsync();
        var monitor = rig.Library.Get<StorageMonitor>();
        rig.Storage.Mask = 0b1;
        rig.Storage.Override = _ => ScriptedStorageInspector.Absent();

        Assert.Equal(1, await monitor.TickAsync(Ct));
        Assert.Equal(SourceState.Offline, (await rig.CurrentAsync()).State);
        rig.Storage.Override = null;
        Assert.Equal(0, await monitor.TickAsync(Ct)); // not due: local drives wait for a drive change (or 10 min)

        rig.Storage.Mask = 0b11; // a drive arrived
        Assert.Equal(1, await monitor.TickAsync(Ct));

        Assert.Equal(SourceState.Available, (await rig.CurrentAsync()).State);
        Assert.All(await rig.ItemsAsync(), i => Assert.Equal(AvailabilityStatus.Available, i.Availability));
        Assert.Single(await rig.Library.Get<IJobStore>().ListAsync(new JobListQuery { Kind = JobKind.FolderScan }, Ct));
    }

    [Fact]
    public async Task The_monitor_backs_off_from_a_silent_share_and_never_retries_in_a_tight_loop()
    {
        using var rig = await Rig.CreateAsync();
        var monitor = rig.Library.Get<StorageMonitor>();
        rig.Storage.Override = _ => ScriptedStorageInspector.Unreachable();
        var start = rig.Library.Clock.UtcNow;
        var probesBefore = rig.Storage.Probes;

        await monitor.TickAsync(Ct);
        Assert.Equal(start + TimeSpan.FromSeconds(30), monitor.NextCheck(rig.Source.Id));
        Assert.Equal(0, await monitor.TickAsync(Ct));

        rig.Library.Clock.UtcNow = start + TimeSpan.FromSeconds(31);
        await monitor.TickAsync(Ct);
        Assert.Equal(rig.Library.Clock.UtcNow + TimeSpan.FromSeconds(60), monitor.NextCheck(rig.Source.Id));
        Assert.Equal(2, rig.Storage.Probes - probesBefore); // two checks in 31 s, not one per 5-second tick
        Assert.Equal(StorageClass.Network, (await rig.CurrentAsync()).StorageClass);
        Assert.Equal(SourceState.Unreachable, (await rig.CurrentAsync()).State);
    }

    [Fact]
    public async Task State_changes_are_recorded_once_not_on_every_check()
    {
        using var rig = await Rig.CreateAsync();
        rig.Storage.Override = _ => ScriptedStorageInspector.Absent();
        for (var i = 0; i < 5; i++)
        {
            await rig.Service.CheckAsync(rig.Source.Id, false, Ct);
        }

        var activity = await rig.Library.Get<Application.Activity.IActivityLog>().QueryAsync(new Application.Activity.ActivityQuery { Limit = 100 }, Ct);
        Assert.Single(activity.Entries, e => e.Kind == "source.offline");
    }
}
