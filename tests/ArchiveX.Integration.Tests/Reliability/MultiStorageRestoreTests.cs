using ArchiveX.Application.Catalog;
using ArchiveX.Application.Persistence;
using ArchiveX.Application.Sources;
using ArchiveX.Domain.Library;
using ArchiveX.Infrastructure.Persistence;
using ArchiveX.Integration.Tests.Hybrid;
using ArchiveX.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using static ArchiveX.Integration.Tests.Reliability.ReliabilityFixture;

namespace ArchiveX.Integration.Tests.Reliability;

/// <summary>
/// Phase 15: restoring a catalog whose folders are on storage that is not connected now. The restored catalog keeps each folder's
/// recorded identity; a disconnected drive or a silent share shows as offline, its items keep their metadata, nothing is written to
/// any folder, and a different device at the old path is never scanned.
/// </summary>
public class MultiStorageRestoreTests
{
    [Fact]
    public async Task A_restored_catalog_keeps_identities_and_treats_missing_storage_as_offline()
    {
        using var dir = new TestDirectory();
        var usb = dir.Combine("USB");
        var nas = dir.Combine("NAS");
        HybridFixture.WriteFile(Path.Combine(usb, "foto.jpg"), 500, 1);
        HybridFixture.WriteFile(Path.Combine(nas, "film.mp4"), 700, 2);
        var storage = new ScriptedStorageInspector();
        Guid usbId, nasId;
        StorageIdentity usbIdentity;
        {
            var lib = await CreateAsync(dir, start: false, configure: s => ScriptedStorageInspector.Register(s, storage));
            var sources = lib.Get<ISourceService>();
            usbId = (await sources.RegisterAsync(usb, "USB", Ct)).Id;
            nasId = (await sources.RegisterAsync(nas, "NAS", Ct)).Id;
            await lib.Get<IFolderScanner>().ScanAsync(usbId, null, Ct);
            await lib.Get<IFolderScanner>().ScanAsync(nasId, null, Ct);
            var tag = await lib.Tags.CreateAsync("tatil", null, Ct);
            await lib.Tags.AssignAsync(tag.Id, (await lib.Catalog.QueryItemsAsync(new ItemQuery(), Ct)).Items.Select(i => i.Id).ToList(), Ct);
            usbIdentity = (await sources.GetAsync(usbId, Ct))!.Identity;
            var health = lib.Get<IDatabaseHealth>();
            var backup = await health.CreateVerifiedBackupAsync("manual", Ct);
            await health.ScheduleRestoreAsync(backup, Ct);
            var paths = lib.Paths;
            lib.CloseKeepingFiles();
            Assert.True(DatabaseRestorer.ApplyPendingRestore(paths, TestLibrary.Start.AddHours(1), NullLogger.Instance)!.Succeeded);
        }

        var usbBefore = HybridFixture.Snapshot(usb);
        var nasBefore = HybridFixture.Snapshot(nas);
        storage.Override = path => path.StartsWith(usb, StringComparison.OrdinalIgnoreCase) ? ScriptedStorageInspector.Absent()
            : path.StartsWith(nas, StringComparison.OrdinalIgnoreCase) ? ScriptedStorageInspector.Unreachable()
            : null;
        using var restored = await CreateAsync(dir, start: false, configure: s => ScriptedStorageInspector.Register(s, storage));
        var service = restored.Get<SourceStorageService>();

        Assert.Equal(usbIdentity, (await restored.Get<ISourceService>().GetAsync(usbId, Ct))!.Identity);
        await service.CheckAsync(usbId, false, Ct);
        await service.CheckAsync(nasId, false, Ct);

        Assert.Equal(SourceState.Offline, (await restored.Get<ISourceService>().GetAsync(usbId, Ct))!.State);
        Assert.Equal(SourceState.Unreachable, (await restored.Get<ISourceService>().GetAsync(nasId, Ct))!.State);
        var items = (await restored.Catalog.QueryItemsAsync(new ItemQuery(), Ct)).Items;
        Assert.Equal(2, items.Count);
        Assert.All(items, i => Assert.Equal(AvailabilityStatus.Offline, i.Availability));
        foreach (var item in items)
        {
            Assert.Single(await restored.Tags.GetTagsForItemAsync(item.Id, Ct));
        }

        // A different device now answers at the USB path: never scanned, never attached.
        var real = await storage.RealProbeAsync(usb);
        storage.Override = path => path.StartsWith(usb, StringComparison.OrdinalIgnoreCase) ? ScriptedStorageInspector.OtherDevice(real) : null;
        var scan = await restored.Get<IFolderScanner>().ScanAsync(usbId, null, Ct);
        Assert.Equal(ScanOutcome.IdentityMismatch, scan.Outcome);
        Assert.Equal(usbBefore, HybridFixture.Snapshot(usb)); // nothing written to any folder
        Assert.Equal(nasBefore, HybridFixture.Snapshot(nas));
    }
}
