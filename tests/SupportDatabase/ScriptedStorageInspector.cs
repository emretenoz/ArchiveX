using ArchiveX.Application.Sources;
using ArchiveX.Domain.Library;
using ArchiveX.Infrastructure.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArchiveX.Tests.Support;

/// <summary>
/// Phase 15 test seam: the real Windows storage inspector, with scripted answers where a test simulates storage it must not touch
/// (an unplugged USB drive, a drive letter now used by another device, a share that stops answering). Nothing real is
/// disconnected, remounted or re-lettered.
/// </summary>
public sealed class ScriptedStorageInspector : IStorageInspector
{
    private readonly WindowsStorageInspector _real = new(NullLogger<WindowsStorageInspector>.Instance);
    private int _probes;

    /// <summary>Return a probe to replace the real answer for a folder, or null to use the real one.</summary>
    public Func<string, StorageProbe?>? Override { get; set; }

    /// <summary>Replaces the list of mounted local volumes.</summary>
    public Func<IReadOnlyList<MountedVolume>>? Volumes { get; set; }

    /// <summary>Replaces the drive-letter mask.</summary>
    public uint? Mask { get; set; }

    /// <summary>Added before every answer (slow storage).</summary>
    public TimeSpan Delay { get; set; }

    public int Probes => Volatile.Read(ref _probes);

    public static void Register(IServiceCollection services, ScriptedStorageInspector inspector) =>
        services.Replace(ServiceDescriptor.Singleton<IStorageInspector>(inspector));

    public static StorageProbe Absent(StorageClass storageClass = StorageClass.Removable) =>
        new(StorageReachability.VolumeAbsent, StorageIdentity.None, new StorageFacts { Class = storageClass }) { Detail = "win32:3" };

    public static StorageProbe Unreachable() =>
        new(StorageReachability.Unreachable, StorageIdentity.None, new StorageFacts { Class = StorageClass.Network }) { Detail = "win32:53" };

    public static StorageProbe Denied() =>
        new(StorageReachability.AccessDenied, StorageIdentity.None, new StorageFacts { Class = StorageClass.Fixed }) { Detail = "win32:5" };

    /// <summary>Another device answers: a reachable folder with a different volume serial.</summary>
    public static StorageProbe OtherDevice(StorageProbe real) =>
        real with { Identity = real.Identity with { VolumeSerial = (real.Identity.VolumeSerial ?? 0) ^ 0x5A5A_5A5A_0000_0001UL } };

    public async Task<StorageProbe> ProbeAsync(string folder, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _probes);
        if (Delay > TimeSpan.Zero)
        {
            await Task.Delay(Delay, cancellationToken).ConfigureAwait(false);
        }

        return Override?.Invoke(folder) ?? await _real.ProbeAsync(folder, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The real answer, bypassing <see cref="Override"/> (to build scripted answers from it).</summary>
    public Task<StorageProbe> RealProbeAsync(string folder) => _real.ProbeAsync(folder);

    public Task<IReadOnlyList<MountedVolume>> ListLocalVolumesAsync(CancellationToken cancellationToken = default) =>
        Volumes is { } volumes ? Task.FromResult(volumes()) : _real.ListLocalVolumesAsync(cancellationToken);

    public uint GetDriveMask() => Mask ?? _real.GetDriveMask();

    public Task<IReadOnlyList<FolderIdentity>> GetFolderChainAsync(string folder, CancellationToken cancellationToken = default) =>
        _real.GetFolderChainAsync(folder, cancellationToken);
}
