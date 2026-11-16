using ArchiveX.Domain.Jobs;
using ArchiveX.Domain.Library;

namespace ArchiveX.Domain.Tests;

/// <summary>
/// Enum values will be persisted in SQLite. Changing a numeric value would silently
/// reinterpret stored data, so the values are pinned here.
/// </summary>
public class EnumContractTests
{
    [Fact]
    public void StorageKind_values_are_stable()
    {
        Assert.Equal(1, (int)StorageKind.Managed);
        Assert.Equal(2, (int)StorageKind.Referenced);
        Assert.Equal(2, Enum.GetValues<StorageKind>().Length);
    }

    [Fact]
    public void AvailabilityStatus_values_are_stable_and_distinguish_offline_from_deleted()
    {
        Assert.Equal(0, (int)AvailabilityStatus.Unknown);
        Assert.Equal(1, (int)AvailabilityStatus.Available);
        Assert.Equal(2, (int)AvailabilityStatus.Missing);
        Assert.Equal(3, (int)AvailabilityStatus.Offline);
        Assert.Equal(4, (int)AvailabilityStatus.Inaccessible);
        Assert.Equal(5, (int)AvailabilityStatus.Deleted);
        Assert.NotEqual(AvailabilityStatus.Offline, AvailabilityStatus.Deleted);
    }

    [Fact]
    public void JobState_values_are_stable()
    {
        int[] expected = [0, 1, 2, 3, 4, 5, 6];
        Assert.Equal(expected, Enum.GetValues<JobState>().Select(v => (int)v));
        Assert.Equal(6, (int)JobState.Interrupted);
    }

    [Fact]
    public void FileKind_values_are_stable()
    {
        // Persisted inside smart collection filters.
        int[] expected = [0, 1, 2, 3, 4, 5];
        Assert.Equal(expected, Enum.GetValues<Search.FileKind>().Select(v => (int)v));
        Assert.Equal(0, (int)Search.FileKind.Other);
        Assert.Equal(4, (int)Search.FileKind.Document);
    }
}
