using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using ArchiveX.Application.Security;
using ArchiveX.Application.Sync;
using ArchiveX.Infrastructure.Catalog;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Infrastructure.Sync.Lan;

/// <summary>
/// Paired sessions (ADR-124, ADR-126). The only operations a remote device can start are offers: a metadata package (stored in the inbox,
/// never imported without the review) and a file transfer plan (nothing is written before the receiving user approves it and chooses
/// the folder). There is no operation that reads a file, lists a folder, runs a query or starts a process on the receiving device.
/// </summary>
public sealed partial class LanSyncService
{
    public const long MaxPackageBytes = 2L * 1024 * 1024 * 1024;
    public const int MaxTransferFiles = 10_000;

    /// <summary>CHECK2-008: largest single file and largest total of one transfer offer (16 TiB).</summary>
    public const long MaxTransferBytes = 16L * 1024 * 1024 * 1024 * 1024;
    public const int MaxInbox = 20;

    /// <summary>
    /// Check #2 (CHECK2-026): packages reach the inbox without a prompt (they change nothing until reviewed), so their total size is
    /// bounded too — 20 packages of 2 GiB each could otherwise take 40 GiB of the user's drive.
    /// </summary>
    public const long MaxInboxBytes = 4L * 1024 * 1024 * 1024;
    private const long FlushEvery = 8L * 1024 * 1024;

    private static string InboxFolder => Path.Combine("sync", "inbox");

    private async Task ServeSessionAsync(Connection connection)
    {
        connection.Frames.ReadTimeout = TimeSpan.FromSeconds(60);
        while (!connection.Token.IsCancellationRequested)
        {
            (FrameType Type, byte[] Payload) frame;
            try
            {
                frame = await connection.Frames.ReadAsync(connection.Token);
            }
            catch (IOException)
            {
                return; // the other device finished
            }

            switch (frame.Type)
            {
                case FrameType.MetaOffer:
                    await ReceiveMetadataAsync(connection, LanFrames.Parse(frame.Payload));
                    break;
                case FrameType.TransferOffer:
                    await ReceiveTransferAsync(connection, LanFrames.Parse(frame.Payload));
                    break;
                default:
                    await SendErrorAsync(connection, "That operation is not allowed.");
                    throw new LanProtocolException($"{frame.Type} is not allowed at the start of an operation.");
            }
        }
    }

    // ------------------------------------------------------------------ metadata packages
    public async Task SendMetadataAsync(Guid deviceId, LanEndpoint endpoint, string packagePath, IProgress<long>? progress = null, CancellationToken cancellationToken = default)
    {
        var peer = RequirePaired(deviceId);
        var path = PathPolicy.Require(packagePath, "package file");
        PortableManifest manifest;
        using (var reader = PortablePackageReader.Open(path))
        {
            manifest = reader.Manifest;
        }

        string sha;
        await using (var hashStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024))
        {
            sha = await SyncHash.Sha256Async(hashStream, cancellationToken);
        }

        var (connection, remoteId, _) = await ConnectAsync(endpoint, "session", peer.KeyPin, cancellationToken);
        using (connection)
        {
            try
            {
                if (remoteId != peer.DeviceId)
                {
                    throw new LanProtocolException("The device at that address is not the paired device.");
                }

                await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024);
                await connection.Frames.WriteJsonAsync(FrameType.MetaOffer, new { packageId = manifest.PackageId.ToString("D"), size = file.Length, sha256 = sha }, connection.Token);
                var reply = await connection.Frames.ExpectJsonAsync(FrameType.MetaReply, connection.Token);
                if (!LanFrames.ReqBool(reply, "accepted"))
                {
                    throw new InvalidOperationException(LanFrames.Str(reply, "reason", 500) ?? "The other device declined the package.");
                }

                var buffer = new byte[LanFrames.ChunkSize];
                long sent = 0;
                int read;
                while ((read = await file.ReadAsync(buffer, connection.Token)) > 0)
                {
                    await connection.Frames.WriteAsync(FrameType.MetaChunk, buffer.AsMemory(0, read), connection.Token);
                    sent += read;
                    progress?.Report(sent);
                }

                await connection.Frames.WriteAsync(FrameType.MetaDone, ReadOnlyMemory<byte>.Empty, connection.Token);
                var result = await connection.Frames.ExpectJsonAsync(FrameType.MetaResult, connection.Token);
                if (!LanFrames.ReqBool(result, "ok"))
                {
                    throw new InvalidOperationException(LanFrames.Str(result, "reason", 500) ?? "The other device could not store the package.");
                }

                _logger.LogInformation("Sent metadata package {PackageId} ({Bytes} bytes) to paired device {Device}", manifest.PackageId, sent, peer.DeviceId);
            }
            finally
            {
                _connections.TryRemove(connection.Id, out _);
            }
        }
    }

    private async Task ReceiveMetadataAsync(Connection connection, JsonElement offer)
    {
        var packageId = LanFrames.ReqId(offer, "packageId");
        var size = LanFrames.ReqLong(offer, "size", 1, MaxPackageBytes);
        var sha = LanFrames.ReqHex(offer, "sha256", 64);
        using var folder = OwnedDirectory.Open(_paths.Root, InboxFolder);
        var name = packageId.ToString("N") + PortableFormat.FileExtension;
        string? refusal = null;
        var inbox = Inbox;
        if (inbox.Count >= MaxInbox || inbox.Sum(p => p.SizeBytes) + size > InboxByteLimit)
        {
            refusal = "The inbox of the other device is full.";
        }
        else if (folder.FileExists(name))
        {
            refusal = "This package was already received.";
        }
        else if (FreeBytes(folder.FullPath) is { } free && free < size + (64L * 1024 * 1024))
        {
            refusal = "There is not enough free space on the other device.";
        }

        await connection.Frames.WriteJsonAsync(FrameType.MetaReply, new { accepted = refusal is null, reason = refusal }, connection.Token);
        if (refusal is not null)
        {
            return;
        }

        var partial = packageId.ToString("N") + ".partial";
        folder.DeleteFile(partial);
        var ok = false;
        string? reason = null;
        try
        {
            using (var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            await using (var output = folder.CreateNew(partial, FileAccess.Write, FileOptions.None, 128 * 1024))
            {
                long received = 0;
                while (true)
                {
                    var (type, payload) = await connection.Frames.ReadAsync(connection.Token);
                    if (type == FrameType.MetaDone)
                    {
                        break;
                    }

                    if (type != FrameType.MetaChunk || received + payload.Length > size)
                    {
                        throw new LanProtocolException("Unexpected data in a package transfer.");
                    }

                    await output.WriteAsync(payload, connection.Token);
                    sha256.AppendData(payload);
                    received += payload.Length;
                }

                output.Flush(flushToDisk: true);
                if (received != size || !string.Equals(Convert.ToHexStringLower(sha256.GetHashAndReset()), sha, StringComparison.Ordinal))
                {
                    reason = "The package did not arrive complete (checksum mismatch).";
                }
            }

            if (reason is null)
            {
                // The package must have been written by the authenticated device that sent it.
                using var reader = PortablePackageReader.Open(folder.PathOf(partial));
                if (reader.Manifest.OriginDeviceId != connection.Peer!.DeviceId || reader.Manifest.PackageId != packageId)
                {
                    reason = "The package was not written by the device that sent it.";
                }
            }

            if (reason is null)
            {
                folder.MoveFile(partial, folder, name, replace: false);
                ok = true;
                _logger.LogInformation("Received metadata package {PackageId} from paired device {Device} into the inbox (not imported)", packageId, connection.Peer!.DeviceId);
            }
        }
        catch (PortablePackageException ex)
        {
            reason = "The package is not valid: " + ex.Message;
        }
        finally
        {
            if (!ok)
            {
                folder.DeleteFile(partial);
            }
        }

        await connection.Frames.WriteJsonAsync(FrameType.MetaResult, new { ok, reason }, connection.Token);
        if (ok)
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public IReadOnlyList<ReceivedPackage> Inbox
    {
        get
        {
            var list = new List<ReceivedPackage>();
            using var folder = OwnedDirectory.Open(_paths.Root, InboxFolder);
            foreach (var name in folder.EnumerateFiles("*" + PortableFormat.FileExtension))
            {
                var path = folder.PathOf(name);
                try
                {
                    using var reader = PortablePackageReader.Open(path);
                    var info = new FileInfo(path);
                    list.Add(new ReceivedPackage(reader.Manifest.PackageId, path, reader.Manifest.OriginDeviceId, reader.Manifest.OriginLabel, info.Length,
                        new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero)));
                }
                catch (Exception ex) when (ex is PortablePackageException or IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex, "An inbox package could not be read");
                }
            }

            return list.OrderByDescending(p => p.ReceivedUtc).ToList();
        }
    }

    public void RemoveFromInbox(Guid packageId)
    {
        using var folder = OwnedDirectory.Open(_paths.Root, InboxFolder);
        folder.DeleteFile(packageId.ToString("N") + PortableFormat.FileExtension);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private static long? FreeBytes(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            return root is null ? null : new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ file transfers: sending side
    public async Task<TransferSummary> SendFilesAsync(Guid deviceId, LanEndpoint endpoint, TransferPlan plan, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var peer = RequirePaired(deviceId);
        if (plan.Files.Count == 0)
        {
            throw new ArgumentException("The plan has no files.", nameof(plan));
        }

        if (await _transfers.GetAsync(plan.TransferId, cancellationToken) is null)
        {
            await _transfers.CreateAsync(new TransferRecord(plan.TransferId, 0, peer.DeviceId, peer.Label, TransferState.Approved, plan.PlanSha256, null, plan.Files.Count,
                plan.TotalBytes, null, _clock.UtcNow, _clock.UtcNow, null, 0),
                plan.Files.Select(f => new TransferFileRow(f.Index, f.ItemId, f.Name, f.SizeBytes, f.Sha256, f.LocalPath, f.LastWriteUtc.ToUnixTimeMilliseconds(), 0, TransferFileState.Pending, null, null)).ToList(),
                cancellationToken);
        }

        var outcomes = new Dictionary<int, TransferFileOutcome>();
        var (connection, remoteId, _) = await ConnectAsync(endpoint, "session", peer.KeyPin, cancellationToken);
        using (connection)
        {
            try
            {
                if (remoteId != peer.DeviceId)
                {
                    throw new LanProtocolException("The device at that address is not the paired device.");
                }

                await _transfers.SetStateAsync(plan.TransferId, TransferState.AwaitingApproval, null, null, false, CancellationToken.None);
                await connection.Frames.WriteJsonAsync(FrameType.TransferOffer, new
                {
                    transferId = plan.TransferId.ToString("D"),
                    planSha256 = plan.PlanSha256,
                    files = plan.Files.Select(f => new { idx = f.Index, itemId = f.ItemId.ToString("D"), name = f.Name, size = f.SizeBytes, sha256 = f.Sha256 }).ToArray(),
                }, connection.Token);
                connection.Frames.ReadTimeout = DecisionTimeout + TimeSpan.FromSeconds(30);
                var decision = await connection.Frames.ExpectJsonAsync(FrameType.TransferDecision, connection.Token);
                connection.Frames.ReadTimeout = TimeSpan.FromSeconds(120);
                if (!LanFrames.ReqBool(decision, "approved"))
                {
                    var why = LanFrames.Str(decision, "reason", 500) ?? "The other device declined the transfer.";
                    await _transfers.SetStateAsync(plan.TransferId, TransferState.Cancelled, why, null, false, CancellationToken.None);
                    return new TransferSummary(plan.TransferId, TransferState.Cancelled, [], why);
                }

                await _transfers.SetStateAsync(plan.TransferId, TransferState.Transferring, null, null, true, CancellationToken.None);
                var offsets = new Dictionary<int, (long Offset, bool Done)>();
                if (decision.TryGetProperty("resume", out var resume) && resume.ValueKind == JsonValueKind.Array)
                {
                    foreach (var r in resume.EnumerateArray().Take(MaxTransferFiles))
                    {
                        offsets[(int)LanFrames.ReqLong(r, "idx", 0, MaxTransferFiles)] = (LanFrames.ReqLong(r, "offset", 0, long.MaxValue), LanFrames.ReqBool(r, "done"));
                    }
                }

                long bytesDone = plan.Files.Where(f => offsets.TryGetValue(f.Index, out var o) && o.Done).Sum(f => f.SizeBytes);
                var filesDone = 0;
                var buffer = new byte[LanFrames.ChunkSize];
                foreach (var file in plan.Files)
                {
                    var (offset, done) = offsets.GetValueOrDefault(file.Index);
                    if (done)
                    {
                        outcomes[file.Index] = new TransferFileOutcome(file.Index, file.Name, TransferFileState.Verified, null, null);
                        filesDone++;
                        continue;
                    }

                    if (offset < 0 || offset > file.SizeBytes)
                    {
                        offset = 0;
                    }

                    var skip = SourceChanged(file);
                    if (skip is not null)
                    {
                        await connection.Frames.WriteJsonAsync(FrameType.FileDone, new { idx = file.Index, skip = true, reason = skip }, connection.Token);
                    }
                    else
                    {
                        await _transfers.SetFileAsync(plan.TransferId, file.Index, TransferFileState.Transferring, null, null, null, CancellationToken.None);
                        using (var handle = SafeFileSystem.OpenFileForReading(file.LocalPath))
                        await using (var input = new FileStream(handle, FileAccess.Read, 1, isAsync: false))
                        {
                            input.Seek(offset, SeekOrigin.Begin);
                            var header = new byte[12];
                            long position = offset;
                            bytesDone += offset;
                            while (position < file.SizeBytes)
                            {
                                var read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length - 12, file.SizeBytes - position)), connection.Token);
                                if (read == 0)
                                {
                                    break; // shorter than planned: the receiver's verification fails it
                                }

                                var payload = new byte[12 + read];
                                BinaryPrimitives.WriteInt32BigEndian(payload, file.Index);
                                BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(4), position);
                                buffer.AsSpan(0, read).CopyTo(payload.AsSpan(12));
                                await connection.Frames.WriteAsync(FrameType.FileChunk, payload, connection.Token);
                                position += read;
                                bytesDone += read;
                                progress?.Report(new TransferProgress(plan.TransferId, filesDone, plan.Files.Count, bytesDone, plan.TotalBytes, file.Index, TransferFileState.Transferring));
                            }
                        }

                        await connection.Frames.WriteJsonAsync(FrameType.FileDone, new { idx = file.Index, skip = false }, connection.Token);
                        if (RepeatFileDoneForTests)
                        {
                            await connection.Frames.WriteJsonAsync(FrameType.FileDone, new { idx = file.Index, skip = false }, connection.Token);
                        }
                    }

                    var result = await connection.Frames.ExpectJsonAsync(FrameType.FileResult, connection.Token);
                    var ok = LanFrames.ReqBool(result, "ok");
                    var reason = LanFrames.Str(result, "reason", 500) ?? skip;
                    var state = ok ? TransferFileState.Verified : skip is not null ? TransferFileState.Skipped : TransferFileState.Failed;
                    outcomes[file.Index] = new TransferFileOutcome(file.Index, file.Name, state, null, reason);
                    await _transfers.SetFileAsync(plan.TransferId, file.Index, state, ok ? file.SizeBytes : null, null, reason, CancellationToken.None);
                    filesDone++;
                    progress?.Report(new TransferProgress(plan.TransferId, filesDone, plan.Files.Count, bytesDone, plan.TotalBytes, file.Index, state));
                }

                await connection.Frames.WriteAsync(FrameType.TransferDone, ReadOnlyMemory<byte>.Empty, connection.Token);
                await connection.Frames.ExpectJsonAsync(FrameType.TransferDone, connection.Token);
                var final = outcomes.Values.All(o => o.State == TransferFileState.Verified) ? TransferState.Completed : TransferState.Failed;
                await _transfers.SetStateAsync(plan.TransferId, final, final == TransferState.Completed ? null : "Some files were not verified.", null, false, CancellationToken.None);
                _logger.LogInformation("Transfer {Transfer} to {Device}: {Verified} verified, {Failed} not", plan.TransferId, peer.DeviceId,
                    outcomes.Values.Count(o => o.State == TransferFileState.Verified), outcomes.Values.Count(o => o.State != TransferFileState.Verified));
                return new TransferSummary(plan.TransferId, final, outcomes.Values.OrderBy(o => o.Index).ToList(), null);
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or LanProtocolException or OperationCanceledException or System.Security.Authentication.AuthenticationException)
            {
                await _transfers.SetStateAsync(plan.TransferId, TransferState.Interrupted, ex.Message, null, false, CancellationToken.None);
                throw;
            }
            finally
            {
                _connections.TryRemove(connection.Id, out _);
            }
        }
    }

    /// <summary>The selected file must still be the one that was planned (size and modification time), or it is skipped.</summary>
    private static string? SourceChanged(TransferPlanFile file)
    {
        try
        {
            var info = new FileInfo(file.LocalPath);
            if (!info.Exists)
            {
                return "The file is no longer there.";
            }

            return info.Length != file.SizeBytes || new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero).ToUnixTimeMilliseconds() != file.LastWriteUtc.ToUnixTimeMilliseconds()
                ? "The file changed after the transfer was planned."
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "The file cannot be read.";
        }
    }
}
