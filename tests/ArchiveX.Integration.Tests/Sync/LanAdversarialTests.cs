using ArchiveX.Application.Sync;
using ArchiveX.Infrastructure.Sync.Lan;
using ArchiveX.Tests.Support;
using static ArchiveX.Integration.Tests.Sync.LanTestKit;

namespace ArchiveX.Integration.Tests.Sync;

/// <summary>
/// Check #2 (CHECK2-026): a paired device that misbehaves, scripted deterministically over real loopback TLS — a repeated FileDone,
/// a pairing revoked while this device's own outgoing session runs, and metadata packages beyond the inbox's total size. Two
/// installations on one PC with synthetic data; not a two-device LAN test.
/// </summary>
[Collection(LanTestGroup.Name)]
public class LanAdversarialTests
{
    private static async Task<TransferRecord> WaitForReceiverStateAsync(TestLibrary lib, TransferState state)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        TransferRecord? row = null;
        while (DateTime.UtcNow < until)
        {
            row = (await lib.Get<ITransferPlanner>().ListAsync(10, Ct)).FirstOrDefault(r => r.Direction == 1);
            if (row?.State == state)
            {
                return row;
            }

            await Task.Delay(50, Ct);
        }

        throw new TimeoutException($"The receiving journal did not reach {state} (last: {row?.State}).");
    }

    [Fact]
    public async Task A_repeated_FileDone_is_a_protocol_error_and_the_file_is_registered_once()
    {
        using var a = await DeviceAsync();
        using var b = await DeviceAsync();
        var endpoint = await PairAsync(a, b);
        var destination = b.Directory.Combine("Gelen");
        Directory.CreateDirectory(destination);
        var files = await FilesAsync(a, 200_000, 300_000);
        ApproveInto(b, destination);
        var plan = await a.Get<ITransferPlanner>().PlanAsync(files.Select(f => f.Id).ToList(), null, Ct);
        a.Lan().RepeatFileDoneForTests = true;

        await Assert.ThrowsAnyAsync<Exception>(() => a.Lan().SendFilesAsync(b.Identity().DeviceId, endpoint, plan, null, Ct));

        var stored = await WaitForReceiverStateAsync(b, TransferState.Interrupted);
        Assert.Contains("FileDone", stored.Error ?? string.Empty, StringComparison.Ordinal);
        // The first file arrived, verified, exactly once; the repeated FileDone did not finalize or register it again, and the second
        // file was never accepted.
        Assert.Equal(["dosya-00.bin"], Directory.EnumerateFiles(destination).Select(Path.GetFileName).ToArray());
        Assert.Equal(files[0].Sha, Sha(Path.Combine(destination, "dosya-00.bin")));
        Assert.Equal("1", SyncKit.Dump(b, "SELECT count(*) FROM LibraryItems WHERE display_name = 'dosya-00.bin'"));
        Assert.Equal("0", SyncKit.Dump(b, "SELECT count(*) FROM LibraryItems WHERE display_name = 'dosya-01.bin'"));
    }

    [Fact]
    public async Task Revoking_a_pairing_closes_the_session_this_device_opened_to_it()
    {
        using var a = await DeviceAsync();
        using var b = await DeviceAsync();
        var endpoint = await PairAsync(a, b);
        var destination = b.Directory.Combine("Gelen");
        Directory.CreateDirectory(destination);
        var files = await FilesAsync(a, 6 * 1024 * 1024);
        ApproveInto(b, destination);
        var plan = await a.Get<ITransferPlanner>().PlanAsync([files[0].Id], null, Ct);

        // The receiver holds after the first chunk, so the transfer is certainly running when A revokes.
        using var firstChunk = new ManualResetEventSlim();
        using var revoked = new ManualResetEventSlim();
        b.Lan().AfterChunkHook = (_, _, _) =>
        {
            if (!firstChunk.IsSet)
            {
                firstChunk.Set();
                revoked.Wait(TimeSpan.FromSeconds(15));
            }
        };

        var send = a.Lan().SendFilesAsync(b.Identity().DeviceId, endpoint, plan, null, Ct);
        Assert.True(firstChunk.Wait(TimeSpan.FromSeconds(30), Ct), "the transfer did not start");
        await a.Lan().RevokeAsync(b.Identity().DeviceId);
        revoked.Set();

        // A's own outgoing session is closed by the revocation: the transfer ends interrupted instead of completing.
        await Assert.ThrowsAnyAsync<Exception>(() => send);
        Assert.DoesNotContain(a.Lan().PairedDevices, d => d.DeviceId == b.Identity().DeviceId);
        Assert.Equal(TransferState.Interrupted, (await a.Get<ITransferPlanner>().ListAsync(10, Ct)).Single(r => r.Direction == 0).State);
        await WaitForReceiverStateAsync(b, TransferState.Interrupted);
        Assert.False(File.Exists(Path.Combine(destination, "dosya-00.bin")));
    }

    [Fact]
    public async Task Metadata_beyond_the_inbox_total_is_refused_and_nothing_is_written()
    {
        using var a = await DeviceAsync();
        using var b = await DeviceAsync();
        await SyncKit.SeedAsync(a, items: 20);
        var endpoint = await PairAsync(a, b);
        var first = await SyncKit.ExportAsync(a, new ExportRequest { Categories = PortableCategories.Default }, name: "ilk");
        var second = await SyncKit.ExportAsync(a, new ExportRequest { Categories = PortableCategories.Default }, name: "ikinci");
        var size = new FileInfo(first).Length;
        b.Lan().InboxByteLimit = size + (size / 2); // room for one package, not two (the real limit is 4 GiB)

        await a.Lan().SendMetadataAsync(b.Identity().DeviceId, endpoint, first, null, Ct);
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => a.Lan().SendMetadataAsync(b.Identity().DeviceId, endpoint, second, null, Ct));

        Assert.Contains("inbox", refused.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Single(b.Lan().Inbox);
        Assert.Single(Directory.EnumerateFiles(Path.Combine(b.Paths.Root, "sync", "inbox"))); // no partial file of the refused package
    }

    [Fact]
    public void The_inbox_total_is_bounded_at_4_GiB_by_default()
    {
        Assert.Equal(4L * 1024 * 1024 * 1024, LanSyncService.MaxInboxBytes);
    }
}
