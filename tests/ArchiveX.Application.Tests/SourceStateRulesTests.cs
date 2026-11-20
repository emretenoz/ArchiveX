using ArchiveX.Application.Sources;
using ArchiveX.Domain.Library;

namespace ArchiveX.Application.Tests;

/// <summary>Phase 15 (ADR-108): the availability model. No rule ever produces Deleted; unverified storage is never scanned.</summary>
public class SourceStateRulesTests
{
    private static readonly StorageIdentity Registered = new() { VolumeSerial = 0xAABB_CCDD_0011_2233, RootFileId = "0000000000000000000000000000ABCD" };

    private static Source Source(StorageIdentity? identity = null) => new()
    {
        Id = Guid.NewGuid(),
        RootPath = @"E:\Fotoğraflar",
        DisplayName = "Fotoğraflar",
        AddedUtc = DateTimeOffset.UnixEpoch,
        Identity = identity ?? Registered,
    };

    private static StorageProbe Probe(StorageReachability reachability, StorageIdentity? identity = null, ulong? missingSerial = null) =>
        new(reachability, identity ?? StorageIdentity.None, new StorageFacts { Class = StorageClass.Removable })
        {
            VolumeSerialOfMissingFolder = missingSerial,
        };

    [Fact]
    public void Verified_storage_is_available_and_scannable()
    {
        var check = SourceStateRules.Evaluate(Source(), Probe(StorageReachability.Reachable, Registered));
        Assert.Equal(SourceState.Available, check.State);
        Assert.True(check.CanScan);
        Assert.Null(check.LocationAvailability); // a scan decides file by file
    }

    [Fact]
    public void Unrecorded_identity_is_adopted()
    {
        var check = SourceStateRules.Evaluate(Source(StorageIdentity.None), Probe(StorageReachability.Reachable, Registered));
        Assert.Equal(IdentityMatch.NotRecorded, check.Match);
        Assert.Equal(Registered, check.Identity);
        Assert.True(check.CanScan);
    }

    [Theory]
    [InlineData(0x1111_1111_1111_1111UL, null, "different-volume")]
    [InlineData(0xAABB_CCDD_0011_2233UL, "0000000000000000000000000000FFFF", "different-folder")]
    public void Different_storage_at_the_registered_path_is_a_mismatch_with_files_offline(ulong serial, string? folderId, string detail)
    {
        var observed = new StorageIdentity { VolumeSerial = serial, RootFileId = folderId ?? Registered.RootFileId };
        var check = SourceStateRules.Evaluate(Source(), Probe(StorageReachability.Reachable, observed));
        Assert.Equal(SourceState.IdentityMismatch, check.State);
        Assert.Equal(AvailabilityStatus.Offline, check.LocationAvailability);
        Assert.False(check.CanScan);
        Assert.Equal(detail, check.Detail);
        Assert.Null(check.Identity); // the recorded identity is kept
    }

    [Fact]
    public void Absent_volume_is_offline_never_missing()
    {
        var check = SourceStateRules.Evaluate(Source(), Probe(StorageReachability.VolumeAbsent));
        Assert.Equal(SourceState.Offline, check.State);
        Assert.Equal(AvailabilityStatus.Offline, check.LocationAvailability);
    }

    [Theory]
    [InlineData(StorageReachability.Unreachable)]
    [InlineData(StorageReachability.TimedOut)]
    public void Silent_network_is_unreachable_and_files_are_offline(StorageReachability reachability)
    {
        var check = SourceStateRules.Evaluate(Source(), Probe(reachability));
        Assert.Equal(SourceState.Unreachable, check.State);
        Assert.Equal(AvailabilityStatus.Offline, check.LocationAvailability);
    }

    [Fact]
    public void Access_denied_makes_files_inaccessible_not_missing()
    {
        var check = SourceStateRules.Evaluate(Source(), Probe(StorageReachability.AccessDenied));
        Assert.Equal(SourceState.AccessDenied, check.State);
        Assert.Equal(AvailabilityStatus.Inaccessible, check.LocationAvailability);
    }

    [Fact]
    public void A_missing_folder_on_another_device_at_the_old_letter_is_offline()
    {
        var check = SourceStateRules.Evaluate(Source(), Probe(StorageReachability.FolderMissing, missingSerial: 0x0BAD_F00D));
        Assert.Equal(SourceState.Offline, check.State);
        Assert.Equal(AvailabilityStatus.Offline, check.LocationAvailability);
        Assert.Equal("other-volume", check.Detail);
    }

    [Fact]
    public void A_missing_folder_on_the_registered_volume_is_folder_missing()
    {
        var check = SourceStateRules.Evaluate(Source(), Probe(StorageReachability.FolderMissing, missingSerial: 0x0011_2233)); // low 32 bits match
        Assert.Equal(SourceState.FolderMissing, check.State);
        Assert.Equal(AvailabilityStatus.Missing, check.LocationAvailability);
    }

    [Fact]
    public void No_rule_produces_deleted()
    {
        foreach (var reachability in Enum.GetValues<StorageReachability>())
        {
            foreach (var observed in new[] { StorageIdentity.None, Registered, Registered with { VolumeSerial = 1 } })
            {
                var check = SourceStateRules.Evaluate(Source(), Probe(reachability, observed, 1));
                Assert.NotEqual(AvailabilityStatus.Deleted, check.LocationAvailability);
            }
        }
    }

    [Fact]
    public void Reconnect_lifts_only_states_caused_by_the_storage()
    {
        Assert.Equal([AvailabilityStatus.Offline], SourceStateRules.RestorableOnReconnect(SourceState.Offline));
        Assert.Equal([AvailabilityStatus.Inaccessible, AvailabilityStatus.Offline], SourceStateRules.RestorableOnReconnect(SourceState.AccessDenied));
        Assert.DoesNotContain(AvailabilityStatus.Missing, SourceStateRules.RestorableOnReconnect(SourceState.FolderMissing));
    }

    [Fact]
    public void Merge_keeps_the_defining_facts_and_refreshes_the_rest()
    {
        var merged = SourceStateRules.Merge(Registered with { VolumeSerial = 0x0011_2233 },
            Registered with { VolumeGuid = "g2", ResolvedKey = @"F:\X", FileSystem = "exFAT" });
        Assert.Equal(Registered.VolumeSerial, merged.VolumeSerial); // the 64-bit serial replaces its 32-bit low half
        Assert.Equal(Registered.RootFileId, merged.RootFileId);
        Assert.Equal("g2", merged.VolumeGuid);
        Assert.Equal(@"F:\X", merged.ResolvedKey);
    }

    [Theory]
    [InlineData(@"E:\Fotoğraflar\2024", @"E:\", @"Fotoğraflar\2024")]
    [InlineData(@"E:\", @"E:\", "")]
    [InlineData(@"C:\Mount\Usb\Arşiv", @"C:\Mount\Usb\", "Arşiv")]
    [InlineData(@"\\nas\media\Filmler", @"\\nas\media\", "Filmler")]
    [InlineData(@"E:\Fotoğraflar", null, "Fotoğraflar")]
    [InlineData(@"E:\Fotoğraflar", @"F:\", null)]
    public void Relative_path_below_the_volume_root(string root, string? mount, string? expected)
    {
        Assert.Equal(expected, SourceStateRules.RelativeToMount(root, mount));
    }

    [Fact]
    public void Network_retries_back_off_and_are_capped()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), StorageTimeouts.RetryDelay(StorageClass.Network, 1));
        Assert.Equal(TimeSpan.FromSeconds(60), StorageTimeouts.RetryDelay(StorageClass.Network, 2));
        Assert.Equal(TimeSpan.FromMinutes(10), StorageTimeouts.RetryDelay(StorageClass.Network, 50));
        Assert.Equal(TimeSpan.FromMinutes(10), StorageTimeouts.RetryDelay(StorageClass.Removable, 1));
        Assert.True(StorageTimeouts.For(StorageClass.Network) > StorageTimeouts.For(StorageClass.Fixed));
        Assert.Equal(StorageTimeouts.Network, StorageTimeouts.For(StorageClass.Unknown)); // unknown: assume the slowest
    }

    [Theory]
    [InlineData(unchecked((int)0x80070015), true)]  // ERROR_NOT_READY
    [InlineData(unchecked((int)0x80070040), true)]  // ERROR_NETNAME_DELETED
    [InlineData(unchecked((int)0x800704CF), true)]  // ERROR_NETWORK_UNREACHABLE
    [InlineData(unchecked((int)0x80070020), false)] // ERROR_SHARING_VIOLATION: this file, not the drive
    [InlineData(unchecked((int)0x80070005), false)] // access denied
    public void Disconnect_errors_are_told_from_file_errors(int hresult, bool disconnect)
    {
        Assert.Equal(disconnect, StorageErrors.MayBeDisconnect(new IOException("x", hresult)));
    }
}
