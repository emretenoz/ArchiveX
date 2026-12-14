using ArchiveX.Application.Sync;
using ArchiveX.Infrastructure.Sync.Lan;
using ArchiveX.Tests.Support;
using static ArchiveX.Integration.Tests.Sync.LanTestKit;

namespace ArchiveX.Integration.Tests.Sync;

/// <summary>
/// Phase 16 acceptance criteria 3 and 4: an interrupted transfer resumes and the received file's SHA-256 matches the source; no file is
/// copied without a preview and the receiving user's approval. Synthetic files only, two installations on one PC over loopback TLS
/// (through a relay that can cut, slow down or delay the connection).
/// </summary>
[Collection(LanTestGroup.Name)]
public class FileTransferTests
{
    private sealed class Pair : IAsyncDisposable
    {
        public required TestLibrary A { get; init; }

        public required TestLibrary B { get; init; }

        public required LanEndpoint Endpoint { get; set; }

        public required string Destination { get; init; }

        public TestDirectory? BDir { get; init; }

        public ValueTask DisposeAsync()
        {
            A.Dispose();
            B.Dispose();
            BDir?.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private static async Task<Pair> PairAsync(TestDirectory? bDir = null)
    {
        var a = await DeviceAsync();
        var b = await DeviceAsync(bDir);
        var endpoint = await LanTestKit.PairAsync(a, b);
        var destination = b.Directory.Combine("Gelen");
        Directory.CreateDirectory(destination);
        return new Pair { A = a, B = b, Endpoint = endpoint, Destination = destination, BDir = bDir };
    }

    [Fact]
    public async Task An_approved_transfer_arrives_verified_registered_and_leaves_the_source_untouched()
    {
        await using var p = await PairAsync();
        var files = await FilesAsync(p.A, 0, 1, 300_000, 3 * 1024 * 1024 + 17);
        var before = files.Select(f => (File.ReadAllBytes(f.Path), File.GetLastWriteTimeUtc(f.Path))).ToList();
        var offers = ApproveInto(p.B, p.Destination);

        var plan = await p.A.Get<ITransferPlanner>().PlanAsync(files.Select(f => f.Id).ToList(), null, Ct);
        Assert.Equal(4, plan.Files.Count);
        Assert.Empty(plan.Excluded);
        Assert.Equal(files.Select(f => f.Sha), plan.Files.Select(f => f.Sha256));
        var summary = await p.A.Lan().SendFilesAsync(p.B.Identity().DeviceId, p.Endpoint, plan, null, Ct);

        Assert.Equal(TransferState.Completed, summary.State);
        Assert.Equal(4, summary.Verified);
        Assert.Equal(1, offers());
        foreach (var f in files)
        {
            var received = Path.Combine(p.Destination, Path.GetFileName(f.Path));
            Assert.Equal(f.Sha, Sha(received));
            var item = await p.B.Catalog.FindByPathAsync(received, Ct);
            Assert.NotNull(item);
            // Check #2 (CHECK2-006): a received file is marked like a download; the sender's file is not.
            Assert.Equal(ArchiveX.Application.Security.ZoneIdentifier.Internet, ArchiveX.Application.Security.ZoneIdentifier.Read(received));
            Assert.Null(ArchiveX.Application.Security.ZoneIdentifier.Read(f.Path));
        }

        // Sources: same bytes, same time, nothing deleted or moved; the staging folder is gone.
        for (var i = 0; i < files.Count; i++)
        {
            Assert.Equal(before[i].Item1, File.ReadAllBytes(files[i].Path));
            Assert.Equal(before[i].Item2, File.GetLastWriteTimeUtc(files[i].Path));
        }

        Assert.Empty(Directory.EnumerateDirectories(p.Destination));
        var journal = Assert.Single(await p.B.Get<ITransferPlanner>().ListAsync(10, Ct));
        Assert.Equal(TransferState.Completed, journal.State);
    }

    [Fact]
    public async Task Without_approval_nothing_is_written_and_a_decline_is_reported()
    {
        await using var p = await PairAsync();
        var files = await FilesAsync(p.A, 1000);
        var plan = await p.A.Get<ITransferPlanner>().PlanAsync([files[0].Id], null, Ct);

        // No handler on the receiving device (nobody looking): declined.
        var summary = await p.A.Lan().SendFilesAsync(p.B.Identity().DeviceId, p.Endpoint, plan, null, Ct);
        Assert.Equal(TransferState.Cancelled, summary.State);

        // Explicitly declined.
        p.B.Lan().TransferRequested += (_, r) =>
        {
            Assert.Equal(p.A.Identity().DeviceId, r.From.DeviceId);
            Assert.Equal(1000, r.TotalBytes);
            r.Decline();
        };
        var again = await p.A.Get<ITransferPlanner>().PlanAsync([files[0].Id], null, Ct);
        summary = await p.A.Lan().SendFilesAsync(p.B.Identity().DeviceId, p.Endpoint, again, null, Ct);
        Assert.Equal(TransferState.Cancelled, summary.State);
        Assert.Empty(Directory.EnumerateFileSystemEntries(p.Destination));
        Assert.Equal("0", SyncKit.Dump(p.B, "SELECT count(*) FROM LibraryItems"));
    }

    [Fact]
    public async Task A_destination_inside_the_data_folder_or_a_missing_folder_is_refused()
    {
        await using var p = await PairAsync();
        var files = await FilesAsync(p.A, 10);
        var target = p.B.Paths.Root;
        p.B.Lan().TransferRequested += (_, r) => r.Approve(target);
        var summary = await p.A.Lan().SendFilesAsync(p.B.Identity().DeviceId, p.Endpoint, await p.A.Get<ITransferPlanner>().PlanAsync([files[0].Id], null, Ct), null, Ct);
        Assert.Equal(TransferState.Cancelled, summary.State);
        target = p.B.Directory.Combine("yok");
        summary = await p.A.Lan().SendFilesAsync(p.B.Identity().DeviceId, p.Endpoint, await p.A.Get<ITransferPlanner>().PlanAsync([files[0].Id], null, Ct), null, Ct);
        Assert.Equal(TransferState.Cancelled, summary.State);
        Assert.False(Directory.Exists(target));
    }

    [Fact]
    public async Task An_interrupted_transfer_resumes_where_the_verified_bytes_end_and_the_hash_matches()
    {
        await using var p = await PairAsync();
        var files = await FilesAsync(p.A, 20 * 1024 * 1024);
        var offers = ApproveInto(p.B, p.Destination);
        var plan = await p.A.Get<ITransferPlanner>().PlanAsync([files[0].Id], null, Ct);

        // A sudden disconnect after ~12 MB (more than one flush interval).
        await using (var relay = new TcpRelay(p.Endpoint.Port) { CutAfterBytes = 12L * 1024 * 1024 })
        {
            await Assert.ThrowsAnyAsync<Exception>(() => p.A.Lan().SendFilesAsync(p.B.Identity().DeviceId, relay.Endpoint, plan, null, Ct));
        }

        await WaitForStateAsync(p.B, TransferState.Interrupted);
        Assert.False(File.Exists(Path.Combine(p.Destination, "dosya-00.bin"))); // nothing unverified is presented as received
        var staged = Directory.EnumerateFiles(Path.Combine(p.Destination, LanSyncService.StagingFolderName(plan.TransferId))).Single();
        Assert.InRange(new FileInfo(staged).Length, 1, 20 * 1024 * 1024 - 1);

        // Resume with the same plan (reloaded from the journal, as after a restart of the sending app); the receiver approves again.
        var reloaded = await p.A.Get<ITransferPlanner>().ReloadAsync(plan.TransferId, Ct);
        Assert.NotNull(reloaded);
        long firstOffset = -1;
        p.B.Lan().AfterChunkHook = (_, _, position) => Interlocked.CompareExchange(ref firstOffset, position, -1);
        await using var counting = new TcpRelay(p.Endpoint.Port);
        var summary = await p.A.Lan().SendFilesAsync(p.B.Identity().DeviceId, counting.Endpoint, reloaded!, null, Ct);

        Assert.Equal(TransferState.Completed, summary.State);
        Assert.Equal(files[0].Sha, Sha(Path.Combine(p.Destination, "dosya-00.bin")));
        Assert.True(firstOffset > 8 * 1024 * 1024, $"resumed at {firstOffset}"); // at least one flushed interval was not sent again
        Assert.True(counting.Forwarded < 20L * 1024 * 1024, $"{counting.Forwarded} bytes on the resumed connection");
        Assert.Equal(2, offers());
    }

    [Fact]
    public async Task Bytes_that_do_not_match_the_planned_hash_are_discarded_and_never_reach_the_destination()
    {
        await using var p = await PairAsync();
        var files = await FilesAsync(p.A, 100_000, 100_000);
        ApproveInto(p.B, p.Destination);
        var plan = await p.A.Get<ITransferPlanner>().PlanAsync(files.Select(f => f.Id).ToList(), null, Ct);
        // The source is changed after planning in a way size and time do not show (same length, time restored).
        var time = File.GetLastWriteTimeUtc(files[0].Path);
        var bytes = File.ReadAllBytes(files[0].Path);
        bytes[500] ^= 0x5A;
        File.WriteAllBytes(files[0].Path, bytes);
        File.SetLastWriteTimeUtc(files[0].Path, time);

        var summary = await p.A.Lan().SendFilesAsync(p.B.Identity().DeviceId, p.Endpoint, plan, null, Ct);

        Assert.Equal(TransferState.Failed, summary.State);
        Assert.Equal(TransferFileState.Failed, summary.Files[0].State);
        Assert.Equal(TransferFileState.Verified, summary.Files[1].State);
        Assert.False(File.Exists(Path.Combine(p.Destination, "dosya-00.bin")));
        Assert.True(File.Exists(Path.Combine(p.Destination, "dosya-01.bin")));
    }

    [Fact]
    public async Task A_source_changed_after_planning_is_skipped_by_the_sender()
    {
        await using var p = await PairAsync();
        var files = await FilesAsync(p.A, 5000);
        ApproveInto(p.B, p.Destination);
        var plan = await p.A.Get<ITransferPlanner>().PlanAsync([files[0].Id], null, Ct);
        await File.AppendAllTextAsync(files[0].Path, "more", Ct);
        var summary = await p.A.Lan().SendFilesAsync(p.B.Identity().DeviceId, p.Endpoint, plan, null, Ct);
        Assert.Equal(TransferFileState.Skipped, Assert.Single(summary.Files).State);
        Assert.Empty(Directory.EnumerateFileSystemEntries(p.Destination));
    }

    [Fact]
    public async Task An_existing_file_of_the_same_name_is_kept_and_the_received_one_gets_a_free_name()
    {
        await using var p = await PairAsync();
        var files = await FilesAsync(p.A, 2000);
        var existing = Path.Combine(p.Destination, "dosya-00.bin");
        await File.WriteAllTextAsync(existing, "already here", Ct);
        ApproveInto(p.B, p.Destination);
        var summary = await p.A.Lan().SendFilesAsync(p.B.Identity().DeviceId, p.Endpoint, await p.A.Get<ITransferPlanner>().PlanAsync([files[0].Id], null, Ct), null, Ct);
        Assert.Equal(TransferState.Completed, summary.State);
        Assert.Equal("already here", await File.ReadAllTextAsync(existing, Ct));
        Assert.Equal(files[0].Sha, Sha(Path.Combine(p.Destination, "dosya-00 (2).bin")));
    }

    [Fact]
    public async Task A_completed_transfer_offered_again_is_refused_and_duplicates_nothing()
    {
        await using var p = await PairAsync();
        var files = await FilesAsync(p.A, 1234);
        var offers = ApproveInto(p.B, p.Destination);
        var plan = await p.A.Get<ITransferPlanner>().PlanAsync([files[0].Id], null, Ct);
        Assert.Equal(TransferState.Completed, (await p.A.Lan().SendFilesAsync(p.B.Identity().DeviceId, p.Endpoint, plan, null, Ct)).State);
        var again = await p.A.Lan().SendFilesAsync(p.B.Identity().DeviceId, p.Endpoint, plan, null, Ct);
        Assert.Equal(TransferState.Cancelled, again.State);
        Assert.Single(Directory.EnumerateFiles(p.Destination));
        Assert.Equal(1, offers());
    }

    [Fact]
    public async Task A_full_destination_drive_interrupts_the_transfer_and_it_can_be_resumed()
    {
        await using var p = await PairAsync();
        var files = await FilesAsync(p.A, 2 * 1024 * 1024);
        ApproveInto(p.B, p.Destination);
        var plan = await p.A.Get<ITransferPlanner>().PlanAsync([files[0].Id], null, Ct);
        var fail = true;
        p.B.Lan().AfterChunkHook = (_, _, position) =>
        {
            if (fail && position > 512 * 1024)
            {
                throw new IOException("There is not enough space on the disk.", unchecked((int)0x80070070));
            }
        };
        await Assert.ThrowsAnyAsync<Exception>(() => p.A.Lan().SendFilesAsync(p.B.Identity().DeviceId, p.Endpoint, plan, null, Ct));
        var stored = await WaitForStateAsync(p.B, TransferState.Interrupted);
        Assert.Contains("full", stored.Error, StringComparison.OrdinalIgnoreCase);
        fail = false;
        var summary = await p.A.Lan().SendFilesAsync(p.B.Identity().DeviceId, p.Endpoint, (await p.A.Get<ITransferPlanner>().ReloadAsync(plan.TransferId, Ct))!, null, Ct);
        Assert.Equal(TransferState.Completed, summary.State);
        Assert.Equal(files[0].Sha, Sha(Path.Combine(p.Destination, "dosya-00.bin")));
    }

    [Theory]
    [InlineData(TransferFileState.Transferring)]
    [InlineData(TransferFileState.Received)]
    [InlineData(TransferFileState.Verified)]
    [InlineData(TransferFileState.Finalized)]
    [InlineData(TransferFileState.Registered)]
    public async Task A_receiver_killed_at_any_stage_never_presents_unverified_data_and_recovers(TransferFileState stage)
    {
        var bDir = new TestDirectory();
        await using var p = await PairAsync(bDir);
        var files = await FilesAsync(p.A, 600_000);
        ApproveInto(p.B, p.Destination);
        var plan = await p.A.Get<ITransferPlanner>().PlanAsync([files[0].Id], null, Ct);
        p.B.Lan().ReceiveStageHook = (_, _, state) =>
        {
            if (state == stage)
            {
                throw new SimulatedKillException(); // no cleanup code catches this: like a killed process
            }
        };
        await Assert.ThrowsAnyAsync<Exception>(() => p.A.Lan().SendFilesAsync(p.B.Identity().DeviceId, p.Endpoint, plan, null, Ct));
        var finalPath = Path.Combine(p.Destination, "dosya-00.bin");
        if (stage is TransferFileState.Transferring or TransferFileState.Received or TransferFileState.Verified)
        {
            Assert.False(File.Exists(finalPath)); // not verified, or verified but not finalized: never in the destination
        }

        // Restart the receiving installation and run start-up recovery.
        p.B.CloseKeepingFiles();
        using var restarted = await TestLibrary.CreateAsync(bDir);
        await restarted.Lan().SetEnabledAsync(true, Ct);
        await restarted.Lan().RecoverAsync(Ct);
        var row = (await restarted.Get<ITransferPlanner>().ListAsync(10, Ct)).Single();
        if (stage is TransferFileState.Verified or TransferFileState.Finalized or TransferFileState.Registered)
        {
            // Verified bytes are verified again, finalized and recorded: the transfer is complete without sending anything again.
            Assert.Equal(TransferState.Completed, row.State);
            Assert.Equal(files[0].Sha, Sha(finalPath));
            Assert.NotNull(await restarted.Catalog.FindByPathAsync(finalPath, Ct));
        }
        else
        {
            Assert.Equal(TransferState.Interrupted, row.State);
            Assert.False(File.Exists(finalPath));
            // Resume after the restart: the receiving user approves again, the sender continues.
            var endpoint = await ReceiveAsync(restarted);
            ApproveInto(restarted, p.Destination);
            var summary = await p.A.Lan().SendFilesAsync(restarted.Identity().DeviceId, endpoint, (await p.A.Get<ITransferPlanner>().ReloadAsync(plan.TransferId, Ct))!, null, Ct);
            Assert.Equal(TransferState.Completed, summary.State);
            Assert.Equal(files[0].Sha, Sha(finalPath));
        }

        Assert.Single(Directory.EnumerateFiles(p.Destination)); // exactly one copy, never a duplicate
    }

    [Fact]
    public async Task Slow_and_high_latency_connections_still_complete_and_progress_is_real()
    {
        await using var p = await PairAsync();
        var files = await FilesAsync(p.A, 1024 * 1024, 10);
        ApproveInto(p.B, p.Destination);
        await using var relay = new TcpRelay(p.Endpoint.Port) { LatencyMs = 40, BytesPerSecond = 4 * 1024 * 1024 };
        var reports = new List<TransferProgress>();
        var summary = await p.A.Lan().SendFilesAsync(p.B.Identity().DeviceId, relay.Endpoint, await p.A.Get<ITransferPlanner>().PlanAsync(files.Select(f => f.Id).ToList(), null, Ct),
            new SyncProgress<TransferProgress>(reports.Add), Ct);
        Assert.Equal(TransferState.Completed, summary.State);
        Assert.Equal(1024 * 1024 + 10, reports[^1].BytesDone);
        Assert.True(reports.Select(r => r.BytesDone).SequenceEqual(reports.Select(r => r.BytesDone).Order()));
    }

    [Fact]
    public async Task Planning_excludes_metadata_only_and_missing_items_with_a_reason()
    {
        await using var p = await PairAsync();
        var files = await FilesAsync(p.A, 10, 10);
        File.Delete(files[1].Path);
        await SyncKit.SeedAsync(p.B, items: 3);
        var placeholder = await SyncKit.ExportAsync(p.B);
        await SyncKit.ImportAsync(p.A, placeholder);
        var metadataOnly = Guid.Parse(SyncKit.Dump(p.A, "SELECT item_id FROM SyncItemState LIMIT 1"));
        var plan = await p.A.Get<ITransferPlanner>().PlanAsync([files[0].Id, files[1].Id, metadataOnly], null, Ct);
        Assert.Single(plan.Files);
        Assert.Equal(["metadata-only", "missing"], plan.Excluded.Select(e => e.Reason).Order());
    }

    private static async Task<TransferRecord> WaitForStateAsync(TestLibrary lib, TransferState state)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < until)
        {
            var row = (await lib.Get<ITransferPlanner>().ListAsync(10, Ct)).FirstOrDefault(r => r.Direction == 1);
            if (row?.State == state)
            {
                return row;
            }

            await Task.Delay(50, Ct);
        }

        throw new TimeoutException($"The receiving journal did not reach {state}.");
    }

    private sealed class SimulatedKillException : Exception
    {
    }

    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
