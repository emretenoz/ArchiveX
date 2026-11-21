using ArchiveX.Application.Catalog;
using ArchiveX.Application.Security;
using ArchiveX.Application.Storage;
using ArchiveX.Application.Sync;
using ArchiveX.Domain.Library;
using ArchiveX.Infrastructure.Catalog;

namespace ArchiveX.Infrastructure.Sync.Lan;

/// <summary>
/// Plans an outgoing transfer (ADR-126): for each selected item, the copy to send (the managed copy when there is one, else an available
/// referenced copy), checked on disk now (a link, a cloud placeholder, an offline or missing file is excluded with the reason) and
/// hashed with SHA-256. Nothing is sent and nothing is changed; the plan is what the user reviews before approving.
/// </summary>
public sealed class TransferPlanner : ITransferPlanner
{
    public const int MaxFiles = LanSyncService.MaxTransferFiles;

    private readonly ILibraryCatalog _catalog;
    private readonly IManagedStorageLocation _vault;
    private readonly SqliteTransferStore _store;

    internal TransferPlanner(ILibraryCatalog catalog, IManagedStorageLocation vault, SqliteTransferStore store)
    {
        _catalog = catalog;
        _vault = vault;
        _store = store;
    }

    public async Task<TransferPlan> PlanAsync(IReadOnlyCollection<Guid> itemIds, IProgress<(int Done, int Total)>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(itemIds);
        if (itemIds.Count is 0 or > MaxFiles)
        {
            throw new ArgumentException($"Select between 1 and {MaxFiles} items.", nameof(itemIds));
        }

        var transferId = Guid.NewGuid();
        var files = new List<TransferPlanFile>();
        var excluded = new List<TransferExclusion>();
        var vaultRoot = await _vault.GetRootAsync(cancellationToken);
        var done = 0;
        foreach (var id in itemIds.Distinct())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = await _catalog.GetItemAsync(id, cancellationToken);
            if (item is null)
            {
                excluded.Add(new TransferExclusion(id, id.ToString("D")[..8], "not-found"));
                continue;
            }

            var (path, reason) = await ChooseCopyAsync(item, vaultRoot, cancellationToken);
            if (path is null)
            {
                excluded.Add(new TransferExclusion(id, item.DisplayName, reason!));
                continue;
            }

            try
            {
                using var handle = SafeFileSystem.OpenFileForReading(path);
                await using var stream = new FileStream(handle, FileAccess.Read, 128 * 1024, isAsync: false);
                var info = new FileInfo(path);
                var length = stream.Length;
                var sha = await SyncHash.Sha256Async(stream, cancellationToken);
                var name = PathPolicy.IsSafeName(item.DisplayName) && item.DisplayName.Length <= 255 ? item.DisplayName : Path.GetFileName(path);
                files.Add(new TransferPlanFile(files.Count, item.Id, name, path, length, new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero), sha));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                excluded.Add(new TransferExclusion(id, item.DisplayName, "unreadable"));
            }

            progress?.Report((++done, itemIds.Count));
        }

        var hash = LanSyncService.PlanHash(transferId, files.Select(f => new TransferFileInfo(f.Index, f.ItemId, f.Name, f.SizeBytes, f.Sha256)));
        return new TransferPlan(transferId, files, excluded, hash);
    }

    private async Task<(string? Path, string? Reason)> ChooseCopyAsync(LibraryItem item, string vaultRoot, CancellationToken ct)
    {
        var locations = await _catalog.GetLocationsAsync(item.Id, ct);
        if (locations.Count == 0)
        {
            return (null, "metadata-only");
        }

        foreach (var managed in locations.Where(l => l.Kind == StorageKind.Managed))
        {
            if (await _catalog.GetBlobAsync(managed.BlobHash, ct) is { } blob)
            {
                var path = Path.Combine(vaultRoot, blob.RelativePath);
                if (File.Exists(path))
                {
                    return (path, null);
                }
            }
        }

        var reason = "missing";
        foreach (var referenced in locations.Where(l => l.Kind == StorageKind.Referenced && l.Path is not null))
        {
            if (referenced.Availability == AvailabilityStatus.Offline)
            {
                reason = "offline";
                continue;
            }

            var entry = SafeFileSystem.Inspect(referenced.Path!);
            if (!entry.Exists)
            {
                continue;
            }

            if (entry.IsReparsePoint)
            {
                reason = "link-or-placeholder";
                continue;
            }

            return (referenced.Path, null);
        }

        return (null, reason);
    }

    public async Task<TransferPlan?> ReloadAsync(Guid transferId, CancellationToken cancellationToken = default)
    {
        var stored = await _store.GetAsync(transferId, cancellationToken);
        if (stored is not { } s || s.Transfer.Direction != 0)
        {
            return null;
        }

        var files = s.Files.Where(f => f.LocalPath is not null && f.ItemId is not null)
            .Select(f => new TransferPlanFile(f.Index, f.ItemId!.Value, f.Name, f.LocalPath!, f.SizeBytes, DateTimeOffset.FromUnixTimeMilliseconds(f.LastWriteUtcMs ?? 0), f.Sha256))
            .ToList();
        return new TransferPlan(transferId, files, [], s.Transfer.PlanSha256);
    }

    public Task<IReadOnlyList<TransferRecord>> ListAsync(int limit, CancellationToken cancellationToken = default) => _store.ListAsync(limit, cancellationToken);
}
