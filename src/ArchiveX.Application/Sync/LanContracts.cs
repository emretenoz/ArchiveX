using System.Globalization;

namespace ArchiveX.Application.Sync;

/// <summary>Version domains other than the catalog schema and the portable format (ADR-124, ADR-125).</summary>
public static class LanProtocolVersions
{
    /// <summary>LAN protocol versions this build speaks (negotiated: the highest common one).</summary>
    public const int Min = 1;

    public const int Max = 1;

    /// <summary>Transfer checkpoint format (SyncTransfers / SyncTransferFiles rows).</summary>
    public const int CheckpointFormat = 1;
}

public enum LanState
{
    /// <summary>LAN transfer is switched off: no socket is open and none is opened.</summary>
    Disabled = 0,

    /// <summary>Allowed, but nothing listens. Outgoing connections are made only when the user sends or pairs.</summary>
    Idle = 1,

    /// <summary>A receiving session started by the user is listening until it expires or is stopped.</summary>
    Receiving = 2,
}

/// <summary>An address typed by the user (no discovery, no broadcast: ADR-124).</summary>
public sealed record LanEndpoint(string Host, int Port)
{
    public override string ToString() => Host.Contains(':', StringComparison.Ordinal) ? $"[{Host}]:{Port}" : $"{Host}:{Port}";

    public static bool TryParse(string? text, out LanEndpoint endpoint)
    {
        endpoint = new LanEndpoint(string.Empty, 0);
        var t = (text ?? string.Empty).Trim();
        if (t.Length is 0 or > 300)
        {
            return false;
        }

        string host;
        string port;
        if (t.StartsWith('['))
        {
            var close = t.IndexOf(']', StringComparison.Ordinal);
            if (close < 0 || close + 2 > t.Length || t[close + 1] != ':')
            {
                return false;
            }

            host = t[1..close];
            port = t[(close + 2)..];
        }
        else
        {
            var colon = t.LastIndexOf(':');
            if (colon <= 0 || t.IndexOf(':', StringComparison.Ordinal) != colon)
            {
                return false;
            }

            host = t[..colon];
            port = t[(colon + 1)..];
        }

        if (!int.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out var p) || p is < 1 or > 65535
            || host.Length == 0 || host.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '/' or '\\' or '@'))
        {
            return false;
        }

        endpoint = new LanEndpoint(host, p);
        return true;
    }
}

/// <summary>A device whose LAN key this installation trusts (pinned during a confirmed pairing).</summary>
public sealed record PairedDevice(Guid DeviceId, string Label, string KeyPin, DateTimeOffset PairedUtc)
{
    /// <summary>The key fingerprint as shown to users: four groups of four hex digits.</summary>
    public string ShortPin => string.Join(' ', Enumerable.Range(0, 4).Select(i => KeyPin.Substring(i * 4, 4).ToUpperInvariant()));
}

public sealed record LanReceiveOptions
{
    public const int MaxMinutes = 60;

    public TimeSpan Duration { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Accept pairing requests during this session (each still needs the code confirmed on both devices).</summary>
    public bool AllowPairing { get; init; }

    /// <summary>Listen on the loopback interface only (tests, or two installations on one PC).</summary>
    public bool LoopbackOnly { get; init; }
}

public sealed record ReceiveSessionInfo(int Port, IReadOnlyList<string> Addresses, DateTimeOffset ExpiresUtc, bool PairingAllowed, bool LoopbackOnly);

/// <summary>
/// One side of a pairing (ADR-125). Both users compare <see cref="Code"/>; pairing completes only when both confirm. The code is derived
/// from both key fingerprints and two nonces exchanged with a commitment, so a device in the middle cannot make the codes agree
/// except by guessing (one in a million per attempt; attempts per session are limited).
/// </summary>
public sealed class PairingPrompt
{
    private readonly TaskCompletionSource<bool> _local = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public PairingPrompt(Guid remoteDeviceId, string remoteLabel, string remotePin, string code, bool isInitiator)
    {
        RemoteDeviceId = remoteDeviceId;
        RemoteLabel = remoteLabel;
        RemotePin = remotePin;
        Code = code;
        IsInitiator = isInitiator;
    }

    public Guid RemoteDeviceId { get; }

    public string RemoteLabel { get; }

    public string RemotePin { get; }

    /// <summary>Six digits, shown as "123 456".</summary>
    public string Code { get; }

    public bool IsInitiator { get; }

    public string RemoteShortPin => string.Join(' ', Enumerable.Range(0, 4).Select(i => RemotePin.Substring(i * 4, 4).ToUpperInvariant()));

    public Task<bool> LocalDecision => _local.Task;

    public void Confirm(bool codesMatch) => _local.TrySetResult(codesMatch);
}

public sealed record PairingResult(bool Paired, PairedDevice? Device, string? Reason);

/// <summary>A metadata package received over the LAN, waiting in the inbox for the usual import review (never applied automatically).</summary>
public sealed record ReceivedPackage(Guid PackageId, string Path, Guid FromDevice, string FromLabel, long SizeBytes, DateTimeOffset ReceivedUtc);

public enum TransferState
{
    Planned = 0,
    AwaitingApproval = 1,
    Approved = 2,
    Transferring = 3,
    Completed = 4,
    Failed = 5,
    Cancelled = 6,
    Interrupted = 7,
}

public enum TransferFileState
{
    Pending = 0,
    Transferring = 1,
    Received = 2,
    Verified = 3,
    Finalized = 4,
    Registered = 5,
    Failed = 6,
    Skipped = 7,
}

public sealed record TransferFileInfo(int Index, Guid? ItemId, string Name, long SizeBytes, string Sha256);

/// <summary>Files the sending user selected, hashed and checked before anything is offered (Plan → Preview → Approve).</summary>
public sealed record TransferPlan(Guid TransferId, IReadOnlyList<TransferPlanFile> Files, IReadOnlyList<TransferExclusion> Excluded, string PlanSha256)
{
    public long TotalBytes => Files.Sum(f => f.SizeBytes);
}

public sealed record TransferPlanFile(int Index, Guid ItemId, string Name, string LocalPath, long SizeBytes, DateTimeOffset LastWriteUtc, string Sha256);

public sealed record TransferExclusion(Guid ItemId, string Name, string Reason);

/// <summary>An offer that reached this device. Nothing is written until the receiving user approves with a destination folder.</summary>
public sealed class IncomingTransferRequest
{
    private readonly TaskCompletionSource<string?> _decision = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public IncomingTransferRequest(Guid transferId, PairedDevice from, IReadOnlyList<TransferFileInfo> files, bool isResume, string? previousDestination)
    {
        TransferId = transferId;
        From = from;
        Files = files;
        IsResume = isResume;
        PreviousDestination = previousDestination;
    }

    public Guid TransferId { get; }

    public PairedDevice From { get; }

    public IReadOnlyList<TransferFileInfo> Files { get; }

    public long TotalBytes => Files.Sum(f => f.SizeBytes);

    /// <summary>The same plan was approved before and was interrupted.</summary>
    public bool IsResume { get; }

    public string? PreviousDestination { get; }

    public Task<string?> Decision => _decision.Task;

    /// <summary>Approve, writing into <paramref name="destinationFolder"/> (an existing folder the user chose).</summary>
    public void Approve(string destinationFolder) => _decision.TrySetResult(destinationFolder ?? throw new ArgumentNullException(nameof(destinationFolder)));

    public void Decline() => _decision.TrySetResult(null);
}

public sealed record TransferProgress(Guid TransferId, int FilesDone, int FileCount, long BytesDone, long TotalBytes, int? CurrentIndex, TransferFileState CurrentState);

public sealed record TransferFileOutcome(int Index, string Name, TransferFileState State, string? FinalPath, string? Reason);

public sealed record TransferSummary(Guid TransferId, TransferState State, IReadOnlyList<TransferFileOutcome> Files, string? Reason)
{
    public int Verified => Files.Count(f => f.State is TransferFileState.Verified or TransferFileState.Finalized or TransferFileState.Registered);

    public int Failed => Files.Count(f => f.State == TransferFileState.Failed);
}

/// <summary>A stored transfer (either direction) for the history and for resuming.</summary>
public sealed record TransferRecord(Guid Id, int Direction, Guid PeerDevice, string PeerLabel, TransferState State, string PlanSha256, string? Destination,
    int FileCount, long TotalBytes, string? Error, DateTimeOffset CreatedUtc, DateTimeOffset? ApprovedUtc, DateTimeOffset? FinishedUtc, long DoneBytes);

/// <summary>
/// The opt-in LAN transport (ADR-124, ADR-125): TLS 1.2/1.3 with mutual authentication by pinned device keys, explicit pairing with a
/// short code compared by both users, a fixed allowlist of operations, bounded frames, and no listening socket unless the user
/// started a receiving session. Remote devices can only <i>offer</i>: a metadata package lands in the inbox for review, files are
/// written only after the receiving user approves the plan and chooses the folder.
/// </summary>
public interface ILanSyncService : IAsyncDisposable
{
    LanState State { get; }

    event EventHandler? StateChanged;

    ReceiveSessionInfo? Session { get; }

    Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default);

    /// <exception cref="InvalidOperationException">LAN transfer is disabled or the device identity cannot be used.</exception>
    Task<ReceiveSessionInfo> StartReceivingAsync(LanReceiveOptions options, CancellationToken cancellationToken = default);

    Task StopReceivingAsync();

    IReadOnlyList<PairedDevice> PairedDevices { get; }

    /// <summary>This device's key fingerprint (shown so users can compare it during pairing).</summary>
    string LocalKeyPin { get; }

    /// <summary>Raised on the receiving device when a pairing request arrives (only during a session that allows pairing).</summary>
    event EventHandler<PairingPrompt>? PairingRequested;

    /// <summary>Initiates pairing: <paramref name="onPrompt"/> receives the code to show and must get the user's decision.</summary>
    Task<PairingResult> PairAsync(LanEndpoint endpoint, Action<PairingPrompt> onPrompt, CancellationToken cancellationToken = default);

    /// <summary>Forgets a paired device's key; its next connection is refused during the TLS handshake. Open sessions with it close.</summary>
    Task RevokeAsync(Guid deviceId);

    /// <summary>Replaces this device's LAN key (all pairings must be made again).</summary>
    Task RenewKeyAsync();

    /// <summary>Sends a metadata package to a paired device (it lands in that device's inbox for review).</summary>
    Task SendMetadataAsync(Guid deviceId, LanEndpoint endpoint, string packagePath, IProgress<long>? progress = null, CancellationToken cancellationToken = default);

    IReadOnlyList<ReceivedPackage> Inbox { get; }

    void RemoveFromInbox(Guid packageId);

    /// <summary>Raised on the receiving device for every file offer (new or resumed).</summary>
    event EventHandler<IncomingTransferRequest>? TransferRequested;

    /// <summary>Sends an approved plan. Resumes where the receiver has verified bytes; the result reports per-file verification.</summary>
    Task<TransferSummary> SendFilesAsync(Guid deviceId, LanEndpoint endpoint, TransferPlan plan, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default);

    /// <summary>Raised on the receiving side as files progress.</summary>
    event EventHandler<TransferProgress>? ReceiveProgress;

    /// <summary>Start-up recovery: interrupted transfers are marked; verified received files are verified again, finalized and recorded.</summary>
    Task<int> RecoverAsync(CancellationToken cancellationToken = default);

    /// <summary>Deletes the staged partial files of an interrupted incoming transfer.</summary>
    Task DiscardIncomingAsync(Guid transferId, CancellationToken cancellationToken = default);
}

/// <summary>Plans an outgoing transfer: resolves readable copies of the selected items and hashes them (no network).</summary>
public interface ITransferPlanner
{
    Task<TransferPlan> PlanAsync(IReadOnlyCollection<Guid> itemIds, IProgress<(int Done, int Total)>? progress = null, CancellationToken cancellationToken = default);

    /// <summary>Recreates the plan of an interrupted outgoing transfer from its journal (same id, same files and hashes).</summary>
    Task<TransferPlan?> ReloadAsync(Guid transferId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<TransferRecord>> ListAsync(int limit, CancellationToken cancellationToken = default);
}
