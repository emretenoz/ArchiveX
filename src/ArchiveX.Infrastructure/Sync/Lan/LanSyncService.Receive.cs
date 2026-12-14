using System.Buffers.Binary;
using System.Text.Json;
using ArchiveX.Application.Security;
using ArchiveX.Application.Sync;
using ArchiveX.Infrastructure.Catalog;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Infrastructure.Sync.Lan;

/// <summary>
/// The receiving side of a file transfer (ADR-126): validate the offer → ask the user (destination, preview) → write into a staging folder
/// inside the destination (<c>.archivex-incoming-&lt;id&gt;</c>, opened as an owned folder: no links followed) → after the last byte,
/// hash the staged file from disk → only on a SHA-256 match, rename it next to the staging folder under a name that exists nowhere yet
/// (never overwriting) → record it in the catalog. The journal row of each file moves Pending → Transferring → Received → Verified →
/// Finalized → Registered; a crash at any point resumes from there and an unverified file never reaches the destination.
/// </summary>
public sealed partial class LanSyncService
{
    public static string StagingFolderName(Guid transferId) => ".archivex-incoming-" + transferId.ToString("N")[..12];

    private async Task ReceiveTransferAsync(Connection connection, JsonElement offer)
    {
        var peer = connection.Peer!;
        var transferId = LanFrames.ReqId(offer, "transferId");
        var planSha = LanFrames.ReqHex(offer, "planSha256", 64);
        var files = ParseOfferFiles(offer, transferId, planSha);

        var existing = await _transfers.GetAsync(transferId, connection.Token);
        if (existing is { } e && (e.Transfer.Direction != 1 || e.Transfer.PeerDevice != peer.DeviceId || !string.Equals(e.Transfer.PlanSha256, planSha, StringComparison.Ordinal)))
        {
            await connection.Frames.WriteJsonAsync(FrameType.TransferDecision, new { approved = false, reason = "A different transfer with this id exists." }, connection.Token);
            return;
        }

        if (existing is { Transfer.State: TransferState.Completed })
        {
            await connection.Frames.WriteJsonAsync(FrameType.TransferDecision, new { approved = false, reason = "This transfer was already completed." }, connection.Token);
            return;
        }

        // Every offer — new or resumed — needs the receiving user's approval and destination; a pairing alone never authorizes files.
        var request = new IncomingTransferRequest(transferId, peer, files, existing is not null, existing?.Transfer.Destination);
        var handler = TransferRequested;
        if (handler is null)
        {
            request.Decline();
        }
        else
        {
            handler(this, request);
        }

        string? destination;
        try
        {
            destination = await request.Decision.WaitAsync(DecisionTimeout, connection.Token);
        }
        catch (TimeoutException)
        {
            destination = null;
        }

        var refusal = destination is null ? "The transfer was declined on the receiving device." : CheckDestination(destination, files.Sum(f => f.SizeBytes) - (existing?.Files.Sum(x => x.DoneBytes) ?? 0));
        if (refusal is not null)
        {
            if (existing is null)
            {
                await _transfers.CreateAsync(new TransferRecord(transferId, 1, peer.DeviceId, peer.Label, TransferState.Cancelled, planSha, null, files.Count, files.Sum(f => f.SizeBytes),
                    refusal, _clock.UtcNow, null, null, 0), files.Select(ToRow).ToList(), CancellationToken.None);
            }

            await connection.Frames.WriteJsonAsync(FrameType.TransferDecision, new { approved = false, reason = refusal }, connection.Token);
            return;
        }

        destination = Path.GetFullPath(destination!);
        if (existing is null)
        {
            await _transfers.CreateAsync(new TransferRecord(transferId, 1, peer.DeviceId, peer.Label, TransferState.Approved, planSha, destination, files.Count,
                files.Sum(f => f.SizeBytes), null, _clock.UtcNow, _clock.UtcNow, null, 0), files.Select(ToRow).ToList(), CancellationToken.None);
        }
        else
        {
            await _transfers.SetStateAsync(transferId, TransferState.Approved, null, destination, true, CancellationToken.None);
        }

        var journal = (await _transfers.GetAsync(transferId, CancellationToken.None))!.Value;
        using var target = OwnedDirectory.Open(destination, null, create: false);
        bool clean;
        using (var staging = OwnedDirectory.Open(destination, StagingFolderName(transferId)))
        {

        // Resume points: verified files are done; partial files continue from the last flushed position recorded in the journal.
        var resume = new List<object>();
        foreach (var row in journal.Files)
        {
            var done = row.State is TransferFileState.Verified or TransferFileState.Finalized or TransferFileState.Registered;
            long offset = 0;
            if (!done)
            {
                var part = PartName(row.Index);
                if (staging.FileExists(part) && row.DoneBytes > 0)
                {
                    await using var stream = new FileStream(staging.PathOf(part), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    offset = Math.Min(row.DoneBytes, stream.Length);
                    stream.SetLength(offset); // anything after the last recorded flush is discarded
                }
                else
                {
                    staging.DeleteFile(part);
                }
            }

            resume.Add(new { idx = row.Index, offset, done });
        }

        await _transfers.SetStateAsync(transferId, TransferState.Transferring, null, null, true, CancellationToken.None);
        await connection.Frames.WriteJsonAsync(FrameType.TransferDecision, new { approved = true, resume }, connection.Token);
        clean = await ReceiveFilesAsync(connection, transferId, journal.Files.ToDictionary(f => f.Index), target, staging);
        }

        if (clean)
        {
            TryDeleteStaging(target, transferId);
        }

        // Acknowledge the end only after the journal and the staging folder are settled (the sender's summary then reflects this side).
        await connection.Frames.WriteJsonAsync(FrameType.TransferDone, new { done = true }, connection.Token);
    }

    private void TryDeleteStaging(OwnedDirectory target, Guid transferId)
    {
        try
        {
            target.DeleteEmptyDirectory(StagingFolderName(transferId));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or UnsafePathException)
        {
            _logger.LogInformation("The staging folder of transfer {Transfer} was left in place: {Reason}", transferId, ex.Message);
        }
    }

    private static TransferFileRow ToRow(TransferFileInfo f) => new(f.Index, f.ItemId, f.Name, f.SizeBytes, f.Sha256, null, null, 0, TransferFileState.Pending, null, null);

    private static string PartName(int index) => index.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".part";

    /// <summary>The same canonical plan checksum the sending side computes.</summary>
    /// <summary>
    /// Validates the file list of a transfer offer from a paired peer (untrusted): plain names, bounded sizes and total (CHECK2-008), no
    /// repeated index, and the plan checksum. Throws <see cref="LanProtocolException"/> for anything else.
    /// </summary>
    internal static List<TransferFileInfo> ParseOfferFiles(JsonElement offer, Guid transferId, string planSha)
    {
        if (!offer.TryGetProperty("files", out var filesElement) || filesElement.ValueKind != JsonValueKind.Array || filesElement.GetArrayLength() is 0 or > MaxTransferFiles)
        {
            throw new LanProtocolException("The transfer offer has no valid file list.");
        }

        var files = new List<TransferFileInfo>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in filesElement.EnumerateArray())
        {
            var name = LanFrames.ReqStr(f, "name", 255);
            if (!PathPolicy.IsSafeName(name) || name is "." or ".." || name.StartsWith(".archivex-", StringComparison.OrdinalIgnoreCase))
            {
                throw new LanProtocolException("A file name in the offer is not a plain file name.");
            }

            var itemText = LanFrames.Str(f, "itemId", 36);
            files.Add(new TransferFileInfo((int)LanFrames.ReqLong(f, "idx", 0, MaxTransferFiles - 1), Guid.TryParseExact(itemText, "D", out var item) ? item : null,
                Domain.Search.UntrustedText.RequireSafeName(name, "file name", "name"), LanFrames.ReqLong(f, "size", 0, MaxTransferBytes), LanFrames.ReqHex(f, "sha256", 64)));
        }

        if (files.Select(f => f.Index).Distinct().Count() != files.Count)
        {
            throw new LanProtocolException("The transfer offer lists a file twice.");
        }

        // Check #2 (CHECK2-008): every size is bounded and so is the total, so no later sum (the approval prompt, progress, free-space
        // checks) can overflow. A peer that offers more is refused as a protocol error; the app never sees the offer.
        long total = 0;
        foreach (var file in files)
        {
            total += file.SizeBytes; // each size is at most MaxTransferBytes and there are at most MaxTransferFiles: no overflow here
            if (total > MaxTransferBytes)
            {
                throw new LanProtocolException("The transfer offer is larger than ArchiveX accepts in one transfer.");
            }
        }

        // The plan id binds exactly this list: a resumed offer must present the same files and hashes.
        if (!string.Equals(PlanHash(transferId, files), planSha, StringComparison.Ordinal))
        {
            throw new LanProtocolException("The transfer offer does not match its plan checksum.");
        }

        return files;
    }

    internal static string PlanHash(Guid transferId, IEnumerable<TransferFileInfo> files)
    {
        var text = transferId.ToString("D") + "\n" + string.Join('\n', files.OrderBy(f => f.Index)
            .Select(f => string.Join('|', f.Index.ToString(System.Globalization.CultureInfo.InvariantCulture), f.ItemId?.ToString("D") ?? string.Empty, f.Name,
                f.SizeBytes.ToString(System.Globalization.CultureInfo.InvariantCulture), f.Sha256)));
        return SyncHash.Sha256Hex(System.Text.Encoding.UTF8.GetBytes(text));
    }

    /// <summary>Phase 9 rules for the folder the user chose: a plain existing folder, outside ArchiveX's own data, with room for the files.</summary>
    private string? CheckDestination(string destination, long remainingBytes)
    {
        var check = PathPolicy.Check(destination);
        if (!check.IsValid)
        {
            return PathPolicy.Describe(check, "destination folder");
        }

        if (!Directory.Exists(check.FullPath))
        {
            return "The destination folder does not exist.";
        }

        if (SafeFileSystem.Inspect(check.FullPath!).IsReparsePoint)
        {
            return "The destination folder is a link; choose a plain folder.";
        }

        if (PathPolicy.Overlaps(check.FullPath!, _paths.Root))
        {
            return "Files cannot be received into ArchiveX's own data folder.";
        }

        if (FreeBytes(check.FullPath!) is { } free && free < remainingBytes + (64L * 1024 * 1024))
        {
            return "There is not enough free space in the destination folder.";
        }

        return null;
    }

    private async Task<bool> ReceiveFilesAsync(Connection connection, Guid transferId, Dictionary<int, TransferFileRow> rows, OwnedDirectory target, OwnedDirectory staging)
    {
        connection.Frames.ReadTimeout = TimeSpan.FromSeconds(120);
        FileStream? current = null;
        var currentIndex = -1;
        var finished = new HashSet<int>(); // files completed (or skipped) in this session
        long position = 0, lastFlush = 0;
        var total = rows.Values.Sum(r => r.SizeBytes);
        long received = rows.Values.Sum(r => r.DoneBytes);
        var filesDone = rows.Values.Count(r => r.State is TransferFileState.Verified or TransferFileState.Finalized or TransferFileState.Registered);
        try
        {
            while (true)
            {
                var (type, payload) = await connection.Frames.ReadAsync(connection.Token);
                switch (type)
                {
                    case FrameType.FileChunk:
                    {
                        if (payload.Length < 13)
                        {
                            throw new LanProtocolException("A file chunk is too short.");
                        }

                        var index = BinaryPrimitives.ReadInt32BigEndian(payload);
                        var offset = BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan(4));
                        if (!rows.TryGetValue(index, out var row) || row.State is TransferFileState.Verified or TransferFileState.Finalized or TransferFileState.Registered)
                        {
                            throw new LanProtocolException("A chunk names a file that is not expected.");
                        }

                        if (index != currentIndex)
                        {
                            if (current is not null)
                            {
                                throw new LanProtocolException("Files must be sent one after another.");
                            }

                            current = new FileStream(staging.PathOf(PartName(index)), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 128 * 1024);
                            currentIndex = index;
                            position = lastFlush = current.Length;
                            current.Seek(position, SeekOrigin.Begin);
                            await _transfers.SetFileAsync(transferId, index, TransferFileState.Transferring, position, null, null, CancellationToken.None);
                            ReceiveStageHook?.Invoke(transferId, index, TransferFileState.Transferring);
                        }

                        var data = payload.AsMemory(12);
                        if (offset != position || position + data.Length > row.SizeBytes)
                        {
                            throw new LanProtocolException("A chunk does not continue the file where it left off.");
                        }

                        await current!.WriteAsync(data, connection.Token);
                        position += data.Length;
                        received += data.Length;
                        if (position - lastFlush >= FlushEvery)
                        {
                            current.Flush(flushToDisk: true);
                            lastFlush = position;
                            await _transfers.SetFileAsync(transferId, index, TransferFileState.Transferring, position, null, null, CancellationToken.None);
                        }

                        AfterChunkHook?.Invoke(transferId, index, position);
                        ReceiveProgress?.Invoke(this, new TransferProgress(transferId, filesDone, rows.Count, received, total, index, TransferFileState.Transferring));
                        break;
                    }

                    case FrameType.FileDone:
                    {
                        var done = LanFrames.Parse(payload);
                        var index = (int)LanFrames.ReqLong(done, "idx", 0, MaxTransferFiles);
                        if (!rows.TryGetValue(index, out var row) || (currentIndex != -1 && currentIndex != index) || !finished.Add(index))
                        {
                            // CHECK2-026: a second FileDone for a file already completed in this session is a protocol error, not a
                            // reason to finalize and register it again.
                            throw new LanProtocolException("FileDone names an unexpected file.");
                        }

                        if (current is not null)
                        {
                            current.Flush(flushToDisk: true);
                            await current.DisposeAsync();
                            current = null;
                        }

                        currentIndex = -1;
                        var (state, reason, finalPath) = done.TryGetProperty("skip", out var s) && s.ValueKind == JsonValueKind.True
                            ? (TransferFileState.Skipped, LanFrames.Str(done, "reason", 500) ?? "Skipped by the sender.", (string?)null)
                            : await CompleteFileAsync(transferId, row, target, staging, connection.Token);
                        if (state == TransferFileState.Skipped)
                        {
                            staging.DeleteFile(PartName(index));
                            await _transfers.SetFileAsync(transferId, index, TransferFileState.Skipped, null, null, reason, CancellationToken.None);
                        }

                        rows[index] = row with { State = state };
                        filesDone++;
                        ReceiveProgress?.Invoke(this, new TransferProgress(transferId, filesDone, rows.Count, received, total, index, state));
                        await connection.Frames.WriteJsonAsync(FrameType.FileResult, new { idx = index, ok = state == TransferFileState.Registered, reason, path = (string?)null }, connection.Token);
                        _ = finalPath;
                        break;
                    }

                    case FrameType.TransferDone:
                    {
                        var all = rows.Values.All(r => r.State is TransferFileState.Registered or TransferFileState.Finalized or TransferFileState.Verified);
                        await _transfers.SetStateAsync(transferId, all ? TransferState.Completed : TransferState.Failed, all ? null : "Some files were not received or not verified.", null, false, CancellationToken.None);
                        StateChanged?.Invoke(this, EventArgs.Empty);
                        return rows.Values.All(r => r.State is not (TransferFileState.Pending or TransferFileState.Transferring or TransferFileState.Received));
                    }

                    default:
                        throw new LanProtocolException($"{type} is not allowed during a file transfer.");
                }
            }
        }
        catch (IOException ex) when (IsDiskFull(ex))
        {
            await _transfers.SetStateAsync(transferId, TransferState.Interrupted, "The destination drive is full. Free some space and resume the transfer.", null, false, CancellationToken.None);
            await SendErrorAsync(connection, "The destination drive on the receiving device is full.");
            throw;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or LanProtocolException or OperationCanceledException or UnauthorizedAccessException)
        {
            await _transfers.SetStateAsync(transferId, TransferState.Interrupted, ex.Message, null, false, CancellationToken.None);
            throw;
        }
        finally
        {
            if (current is not null)
            {
                await current.DisposeAsync(); // the journal keeps the last flushed position; the rest is discarded on resume
            }
        }
    }

    private static bool IsDiskFull(IOException ex) => (ex.HResult & 0xFFFF) is 0x70 or 0x27;

    /// <summary>Verify (SHA-256 of the staged bytes on disk) → finalize (rename, never overwrite) → register. Mismatch: discarded.</summary>
    private async Task<(TransferFileState State, string? Reason, string? FinalPath)> CompleteFileAsync(Guid transferId, TransferFileRow row, OwnedDirectory target, OwnedDirectory staging, CancellationToken ct)
    {
        var part = PartName(row.Index);
        if (!staging.FileExists(part) && row.SizeBytes > 0)
        {
            await _transfers.SetFileAsync(transferId, row.Index, TransferFileState.Failed, 0, null, "No data was received.", CancellationToken.None);
            return (TransferFileState.Failed, "No data was received.", null);
        }

        if (!staging.FileExists(part))
        {
            await using (staging.CreateNew(part))
            {
            }
        }

        long length;
        string hash;
        await using (var stream = new FileStream(staging.PathOf(part), FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.SequentialScan))
        {
            length = stream.Length;
            await _transfers.SetFileAsync(transferId, row.Index, TransferFileState.Received, length, null, null, CancellationToken.None);
            ReceiveStageHook?.Invoke(transferId, row.Index, TransferFileState.Received);
            hash = await SyncHash.Sha256Async(stream, ct);
        }

        if (length != row.SizeBytes || !string.Equals(hash, row.Sha256, StringComparison.Ordinal))
        {
            staging.DeleteFile(part);
            const string reason = "The received bytes do not match the sender's SHA-256; the file was discarded.";
            await _transfers.SetFileAsync(transferId, row.Index, TransferFileState.Failed, 0, null, reason, CancellationToken.None);
            _logger.LogWarning("Transfer {Transfer}: file {Index} failed SHA-256 verification and was discarded", transferId, row.Index);
            return (TransferFileState.Failed, reason, null);
        }

        await _transfers.SetFileAsync(transferId, row.Index, TransferFileState.Verified, length, null, null, CancellationToken.None);
        ReceiveStageHook?.Invoke(transferId, row.Index, TransferFileState.Verified);
        var finalPath = await FinalizeAsync(transferId, row, target, staging);
        return (TransferFileState.Registered, null, finalPath);
    }

    private async Task<string> FinalizeAsync(Guid transferId, TransferFileRow row, OwnedDirectory target, OwnedDirectory staging)
    {
        var name = UniqueName(target, row.Name);

        // Check #2 (CHECK2-006): a file received from another device is marked like a download (Internet zone) before it gets its final
        // name, so Windows warns before running or opening it with trust. The stream moves with the file; writing it again on resume is
        // harmless. Best effort on file systems without streams (FAT, some shares).
        ZoneIdentifier.Write(staging.PathOf(PartName(row.Index)), ZoneIdentifier.Internet);
        staging.MoveFile(PartName(row.Index), target, name, replace: false);
        var finalPath = target.PathOf(name);
        await _transfers.SetFileAsync(transferId, row.Index, TransferFileState.Finalized, null, finalPath, null, CancellationToken.None);
        ReceiveStageHook?.Invoke(transferId, row.Index, TransferFileState.Finalized);
        await RegisterAsync(transferId, row, finalPath);
        return finalPath;
    }

    private async Task RegisterAsync(Guid transferId, TransferFileRow row, string finalPath)
    {
        var info = new FileInfo(finalPath);
        await _transfers.RegisterAsync(transferId, row, finalPath, new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero), CancellationToken.None);
        ReceiveStageHook?.Invoke(transferId, row.Index, TransferFileState.Registered);
    }

    /// <summary>"name.ext", then "name (2).ext", … — the first name that does not exist (an existing file is never replaced).</summary>
    private static string UniqueName(OwnedDirectory folder, string name)
    {
        if (!folder.FileExists(name) && !Directory.Exists(folder.PathOf(name)))
        {
            return name;
        }

        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        for (var i = 2; i < 10_000; i++)
        {
            var candidate = $"{stem} ({i}){extension}";
            if (!folder.FileExists(candidate) && !Directory.Exists(folder.PathOf(candidate)))
            {
                return candidate;
            }
        }

        throw new IOException("No free file name was found in the destination folder.");
    }

    /// <summary>
    /// Start-up recovery of received files (ADR-126): transfers left running become interrupted; a file whose bytes were verified is
    /// verified again and finalized; a finalized file is registered; nothing unverified is ever moved out of the staging folder.
    /// </summary>
    public async Task<int> RecoverAsync(CancellationToken cancellationToken = default)
    {
        var interrupted = await _transfers.MarkInterruptedAsync(cancellationToken);
        var completed = 0;
        foreach (var transfer in await _transfers.ListAsync(500, cancellationToken))
        {
            if (transfer.Direction != 1 || transfer.Destination is null || transfer.State is TransferState.Completed or TransferState.Cancelled)
            {
                continue;
            }

            var journal = await _transfers.GetAsync(transfer.Id, cancellationToken);
            if (journal is null || !Directory.Exists(transfer.Destination))
            {
                continue;
            }

            using var target = OwnedDirectory.Open(transfer.Destination, null, create: false);
            using (var staging = OwnedDirectory.Open(transfer.Destination, StagingFolderName(transfer.Id)))
            {
            foreach (var row in journal.Value.Files)
            {
                try
                {
                    if (row.State == TransferFileState.Verified)
                    {
                        if (staging.FileExists(PartName(row.Index)))
                        {
                            // Verify again: only bytes that match the sender's hash leave the staging folder.
                            var result = await CompleteFileAsync(transfer.Id, row, target, staging, cancellationToken);
                            completed += result.State == TransferFileState.Registered ? 1 : 0;
                        }
                        else
                        {
                            await _transfers.SetFileAsync(transfer.Id, row.Index, TransferFileState.Pending, 0, null, "The verified data was lost; it will be transferred again.", cancellationToken);
                        }
                    }
                    else if (row.State == TransferFileState.Finalized && row.FinalPath is { } final)
                    {
                        if (File.Exists(final) && await HashOfAsync(final, cancellationToken) == row.Sha256)
                        {
                            await RegisterAsync(transfer.Id, row, final);
                            completed++;
                        }
                        else
                        {
                            await _transfers.SetFileAsync(transfer.Id, row.Index, TransferFileState.Failed, 0, null, "The received file was changed or removed before it was recorded.", cancellationToken);
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or UnsafePathException)
                {
                    _logger.LogWarning(ex, "Recovery of received file {Index} of transfer {Transfer} failed", row.Index, transfer.Id);
                }
            }
            }

            var after = await _transfers.GetAsync(transfer.Id, cancellationToken);
            if (after is { } a && a.Files.All(f => f.State is TransferFileState.Registered or TransferFileState.Skipped))
            {
                await _transfers.SetStateAsync(transfer.Id, a.Files.All(f => f.State == TransferFileState.Registered) ? TransferState.Completed : TransferState.Failed, null, null, false, cancellationToken);
                TryDeleteStaging(target, transfer.Id);
            }
        }

        return interrupted + completed;
    }

    private static async Task<string> HashOfAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024);
        return await SyncHash.Sha256Async(stream, ct);
    }

    /// <summary>Discards an interrupted incoming transfer: its staged partial files are deleted (finished files stay).</summary>
    public async Task DiscardIncomingAsync(Guid transferId, CancellationToken cancellationToken = default)
    {
        var journal = await _transfers.GetAsync(transferId, cancellationToken);
        if (journal is not { } j || j.Transfer.Direction != 1)
        {
            return;
        }

        if (j.Transfer.Destination is { } destination && Directory.Exists(destination))
        {
            using var target = OwnedDirectory.Open(destination, null, create: false);
            if (Directory.Exists(target.PathOf(StagingFolderName(transferId))))
            {
                using (var staging = OwnedDirectory.Open(destination, StagingFolderName(transferId), create: false))
                {
                    foreach (var row in j.Files)
                    {
                        staging.DeleteFile(PartName(row.Index));
                    }
                }

                target.DeleteEmptyDirectory(StagingFolderName(transferId));
            }
        }

        await _transfers.SetStateAsync(transferId, TransferState.Cancelled, "Discarded on this device.", null, false, cancellationToken);
    }
}
