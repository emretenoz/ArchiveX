using ArchiveX.Application.Sources;
using ArchiveX.Domain.Library;
using ArchiveX.Infrastructure.Storage;
using ArchiveX.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArchiveX.Infrastructure.Tests.Storage;

/// <summary>
/// Phase 15: the real Windows storage inspector on disposable folders under %TEMP% (and the loopback administrative share when
/// this account can reach it). No device is connected, removed or re-lettered.
/// </summary>
public class WindowsStorageInspectorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static WindowsStorageInspector Inspector() => new(NullLogger<WindowsStorageInspector>.Instance);

    [Fact]
    public async Task A_local_folder_is_reachable_with_a_stable_identity_and_facts()
    {
        using var dir = new TestDirectory();
        var folder = dir.Combine("Arşiv");
        Directory.CreateDirectory(folder);

        var probe = await Inspector().ProbeAsync(folder, Ct);

        Assert.Equal(StorageReachability.Reachable, probe.Reachability);
        Assert.NotNull(probe.Identity.VolumeSerial);
        Assert.Matches("^[0-9A-F]{32}$", probe.Identity.RootFileId!);
        Assert.Equal(PathKey.From(folder), probe.Identity.ResolvedKey);
        Assert.Equal(StorageClass.Fixed, probe.Facts.Class);
        Assert.False(string.IsNullOrEmpty(probe.Facts.FileSystem));
        Assert.True(probe.Facts.FreeBytes > 0);
        Assert.True(probe.Facts.TotalBytes >= probe.Facts.FreeBytes);
        Assert.Equal(Path.GetPathRoot(folder), probe.Facts.MountPoint, StringComparer.OrdinalIgnoreCase);
        Assert.StartsWith(@"\\?\Volume{", probe.Identity.VolumeGuid);
    }

    [Fact]
    public async Task Renaming_a_folder_keeps_its_identity_recreating_it_does_not()
    {
        using var dir = new TestDirectory();
        var folder = dir.Combine("a");
        Directory.CreateDirectory(folder);
        var inspector = Inspector();
        var first = (await inspector.ProbeAsync(folder, Ct)).Identity;

        Directory.Move(folder, dir.Combine("b"));
        var renamed = (await inspector.ProbeAsync(dir.Combine("b"), Ct)).Identity;
        Directory.Delete(dir.Combine("b"));
        Directory.CreateDirectory(folder);
        var recreated = (await inspector.ProbeAsync(folder, Ct)).Identity;

        Assert.Equal(IdentityMatch.Verified, StorageIdentities.Compare(first, renamed));
        Assert.Equal(IdentityMatch.Uncertain, StorageIdentities.Compare(first, recreated));
    }

    /// <summary>
    /// Phase 14 finding (full-suite runs under load): a finished probe was still in the in-flight table because its removal is a
    /// thread-pool continuation, and the next check of the same folder returned that old result. A finished probe is never reused.
    /// </summary>
    [Fact]
    public async Task A_finished_probe_is_never_handed_to_a_later_check()
    {
        using var dir = new TestDirectory();
        var folder = dir.Combine("a");
        Directory.CreateDirectory(folder);
        var inspector = Inspector();
        var stale = new StorageProbe(StorageReachability.Reachable, new StorageIdentity { VolumeSerial = 42, RootFileId = new string('f', 32) }, new StorageFacts());
        inspector.InjectFinishedProbe(folder, stale);

        var probe = await inspector.ProbeAsync(folder, Ct);

        Assert.NotEqual(stale.Identity, probe.Identity);
        Assert.Equal(StorageReachability.Reachable, probe.Reachability);
        Directory.Delete(folder);
        inspector.InjectFinishedProbe(folder, stale);
        Assert.Equal(StorageReachability.FolderMissing, (await inspector.ProbeAsync(folder, Ct)).Reachability);
    }

    [Fact]
    public async Task A_missing_folder_on_a_present_volume_reports_that_volume()
    {
        using var dir = new TestDirectory();
        var inspector = Inspector();
        var serial = (await inspector.ProbeAsync(dir.Path, Ct)).Identity.VolumeSerial!.Value;

        var probe = await inspector.ProbeAsync(dir.Combine("yok", "hiç"), Ct);

        Assert.Equal(StorageReachability.FolderMissing, probe.Reachability);
        Assert.True(StorageIdentities.SameSerial(serial, probe.VolumeSerialOfMissingFolder!.Value));
    }

    [Fact]
    public async Task An_unused_drive_letter_is_an_absent_volume()
    {
        var letter = FreeDriveLetter();
        Assert.SkipWhen(letter is null, "Every drive letter is in use on this machine.");

        var probe = await Inspector().ProbeAsync($@"{letter}:\Photos", Ct);

        Assert.Equal(StorageReachability.VolumeAbsent, probe.Reachability);
        Assert.True(probe.Elapsed < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_file_is_not_a_folder()
    {
        using var dir = new TestDirectory();
        var file = dir.Combine("x.txt");
        await File.WriteAllTextAsync(file, "x", Ct);

        Assert.Equal(StorageReachability.FolderMissing, (await Inspector().ProbeAsync(file, Ct)).Reachability);
    }

    [Fact]
    public async Task A_hung_device_is_reported_as_timed_out_and_probes_of_it_share_one_thread()
    {
        using var release = new ManualResetEventSlim();
        var calls = 0;
        var inspector = Inspector();
        inspector.TimeoutOverride = TimeSpan.FromMilliseconds(200);
        inspector.ProbeOverride = (_, storageClass) =>
        {
            Interlocked.Increment(ref calls);
            release.Wait(TimeSpan.FromSeconds(30));
            return new StorageProbe(StorageReachability.Reachable, StorageIdentity.None, new StorageFacts { Class = storageClass });
        };
        try
        {
            var started = DateTime.UtcNow;
            var probes = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => inspector.ProbeAsync(@"\\nas.invalid\arşiv", Ct)));

            Assert.All(probes, p => Assert.Equal(StorageReachability.TimedOut, p.Reachability));
            Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));
            Assert.Equal(1, Volatile.Read(ref calls)); // the call Windows has not returned from is joined, not repeated
            Assert.Equal(1, inspector.InFlight);
            Assert.Equal(StorageClass.Network, probes[0].Facts.Class);
        }
        finally
        {
            release.Set();
        }

        for (var i = 0; i < 100 && inspector.InFlight > 0; i++)
        {
            await Task.Delay(20, Ct);
        }

        Assert.Equal(0, inspector.InFlight);
    }

    [Fact]
    public async Task The_folder_chain_identifies_every_parent_up_to_the_volume_root()
    {
        using var dir = new TestDirectory();
        var deep = dir.Combine("a", "b");
        Directory.CreateDirectory(deep);
        var inspector = Inspector();

        var chain = await inspector.GetFolderChainAsync(deep, Ct);
        var parent = (await inspector.ProbeAsync(dir.Combine("a"), Ct)).Identity;

        Assert.True(chain.Count >= 3);
        Assert.Equal(parent.RootFileId, chain[1].FileId);
        Assert.All(chain, f => Assert.True(StorageIdentities.SameSerial(f.Serial, parent.VolumeSerial!.Value)));
    }

    [Fact]
    public async Task Local_volumes_include_the_system_drive()
    {
        var volumes = await Inspector().ListLocalVolumesAsync(Ct);
        var system = Path.GetPathRoot(Environment.SystemDirectory)!;

        Assert.Contains(volumes, v => string.Equals(v.MountPoint, system, StringComparison.OrdinalIgnoreCase) && v.Serial is not null);
        Assert.DoesNotContain(volumes, v => v.Class == StorageClass.Network);
    }

    [Fact]
    public async Task The_loopback_share_is_network_storage_with_the_same_folder_identity()
    {
        using var dir = new TestDirectory();
        var unc = LoopbackShare.ToUnc(dir.Path);
        Assert.SkipWhen(unc is null, LoopbackShare.SkipReason);

        var inspector = Inspector();
        var local = await inspector.ProbeAsync(dir.Path, Ct);
        var remote = await inspector.ProbeAsync(unc!, Ct);

        Assert.Equal(StorageReachability.Reachable, remote.Reachability);
        Assert.Equal(StorageClass.Network, remote.Facts.Class);
        Assert.False(remote.Facts.UsesFileIds); // file IDs are trusted only on local NTFS
        Assert.Null(remote.Identity.VolumeGuid);
        Assert.Equal(IdentityMatch.Verified, StorageIdentities.Compare(local.Identity, remote.Identity));
    }

    internal static char? FreeDriveLetter()
    {
        var used = new HashSet<char>(DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])));
        for (var c = 'Z'; c >= 'M'; c--)
        {
            if (!used.Contains(c))
            {
                return c;
            }
        }

        return null;
    }
}
