using ArchiveX.Domain.Library;

namespace ArchiveX.Domain.Tests;

/// <summary>Phase 15 (ADR-107): identity comparison is conservative — only a verified match lets ArchiveX act on its own.</summary>
public class StorageIdentityTests
{
    private static readonly StorageIdentity Registered = new() { VolumeSerial = 0x1234_5678_9ABC_DEF0, RootFileId = "00112233445566778899AABBCCDDEEFF" };

    [Fact]
    public void Same_serial_and_folder_id_is_verified()
    {
        Assert.Equal(IdentityMatch.Verified, StorageIdentities.Compare(Registered, Registered with { VolumeGuid = @"\\?\Volume{x}\" }));
    }

    [Fact]
    public void A_source_without_a_record_adopts_what_it_finds()
    {
        Assert.Equal(IdentityMatch.NotRecorded, StorageIdentities.Compare(StorageIdentity.None, Registered));
    }

    [Fact]
    public void Another_volume_at_the_same_letter_is_different()
    {
        Assert.Equal(IdentityMatch.Different, StorageIdentities.Compare(Registered, Registered with { VolumeSerial = 0x1111_2222_3333_4444 }));
    }

    [Fact]
    public void A_recreated_folder_on_the_same_volume_is_uncertain()
    {
        Assert.Equal(IdentityMatch.Uncertain, StorageIdentities.Compare(Registered, Registered with { RootFileId = "FF112233445566778899AABBCCDDEE00" }));
    }

    [Fact]
    public void Folder_id_without_serials_is_not_enough()
    {
        var idOnly = new StorageIdentity { RootFileId = Registered.RootFileId };
        Assert.Equal(IdentityMatch.Uncertain, StorageIdentities.Compare(idOnly, idOnly));
    }

    [Fact]
    public void A_server_that_reports_no_folder_id_is_matched_by_serial()
    {
        var share = new StorageIdentity { VolumeSerial = 0xCAFE };
        Assert.Equal(IdentityMatch.Verified, StorageIdentities.Compare(share, share));
        Assert.Equal(IdentityMatch.Verified, StorageIdentities.Compare(Registered, Registered with { RootFileId = null }));
    }

    [Fact]
    public void Nothing_readable_now_is_unknown_never_verified()
    {
        Assert.Equal(IdentityMatch.Unknown, StorageIdentities.Compare(Registered, StorageIdentity.None));
    }

    [Fact]
    public void Thirty_two_bit_serials_match_the_low_half_of_sixty_four_bit_ones()
    {
        Assert.True(StorageIdentities.SameSerial(0x1234_5678_9ABC_DEF0, 0x9ABC_DEF0));
        Assert.True(StorageIdentities.SameSerial(0x9ABC_DEF0, 0x1234_5678_9ABC_DEF0));
        Assert.False(StorageIdentities.SameSerial(0x1234_5678_9ABC_DEF0, 0x9ABC_DEF1));
        Assert.False(StorageIdentities.SameSerial(0x1234_5678_9ABC_DEF0, 0x1234_5679_9ABC_DEF0)); // both 64-bit: all bits count
    }

    [Fact]
    public void Unavailable_states_never_include_available_or_removed()
    {
        Assert.True(StorageIdentities.IsUnavailable(SourceState.Offline));
        Assert.True(StorageIdentities.IsUnavailable(SourceState.Unreachable));
        Assert.True(StorageIdentities.IsUnavailable(SourceState.IdentityMismatch));
        Assert.False(StorageIdentities.IsUnavailable(SourceState.Available));
        Assert.False(StorageIdentities.IsUnavailable(SourceState.Removed));
    }

    [Fact]
    public void Persisted_storage_enums_are_pinned()
    {
        Assert.Equal([0, 1, 2, 3, 4, 5], Enum.GetValues<StorageClass>().Select(v => (int)v));
        Assert.Equal(3, (int)StorageClass.Network);
        Assert.Equal([0, 1, 2, 3, 4, 5, 6, 7], Enum.GetValues<SourceState>().Select(v => (int)v));
        Assert.Equal(6, (int)SourceState.IdentityMismatch);
        Assert.Equal(7, (int)SourceState.Removed);
    }
}
