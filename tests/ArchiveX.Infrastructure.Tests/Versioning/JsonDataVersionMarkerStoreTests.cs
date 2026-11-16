using ArchiveX.Application.Versioning;
using ArchiveX.Infrastructure.Paths;
using ArchiveX.Infrastructure.Versioning;
using ArchiveX.Tests.Support;

namespace ArchiveX.Infrastructure.Tests.Versioning;

public sealed class JsonDataVersionMarkerStoreTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 17, 9, 0, 0, TimeSpan.Zero);
    private readonly TestDirectory _dir = new();
    private readonly JsonDataVersionMarkerStore _store;

    public JsonDataVersionMarkerStoreTests() => _store = new JsonDataVersionMarkerStore(new AppPaths(_dir.Path));

    public void Dispose() => _dir.Dispose();

    private static DataVersionMarker Sample(string version = "0.1.0-preview") =>
        new(1, version, version, 4, Now, [new DataVersionEntry(version, 4, Now)]);

    [Fact]
    public void Lives_in_the_data_root()
    {
        Assert.Equal(Path.Combine(_dir.Path, "archivex-data.json"), _store.Location);
    }

    [Fact]
    public void Missing_file_reads_as_missing()
    {
        Assert.Equal(DataVersionMarkerStatus.Missing, _store.Read().Status);
    }

    [Fact]
    public void Round_trips_and_keeps_the_previous_file_as_backup()
    {
        _store.Write(Sample("0.0.9"));
        _store.Write(Sample());

        var read = _store.Read();

        Assert.Equal(DataVersionMarkerStatus.Read, read.Status);
        Assert.Equal("0.1.0-preview", read.Marker!.LastAppVersion);
        Assert.Equal(4, read.Marker.SchemaVersion);
        Assert.Single(read.Marker.History);
        Assert.Contains("0.0.9", File.ReadAllText(_store.Location + ".bak"), StringComparison.Ordinal);
        Assert.False(File.Exists(_store.Location + ".tmp"));
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("null")]
    [InlineData("{\"FormatVersion\":1}")]
    [InlineData("{\"FormatVersion\":0,\"LastAppVersion\":\"0.1.0\",\"HighestAppVersion\":\"0.1.0\",\"SchemaVersion\":4}")]
    public void Damaged_marker_is_reported_and_left_in_place(string content)
    {
        File.WriteAllText(_store.Location, content);

        var read = _store.Read();

        Assert.Equal(DataVersionMarkerStatus.Unreadable, read.Status);
        Assert.False(string.IsNullOrEmpty(read.Problem));
        Assert.Equal(content, File.ReadAllText(_store.Location));
    }

    [Fact]
    public void Missing_history_is_treated_as_empty()
    {
        File.WriteAllText(_store.Location,
            "{\"FormatVersion\":1,\"LastAppVersion\":\"0.1.0\",\"HighestAppVersion\":\"0.1.0\",\"SchemaVersion\":4,\"LastOpenedUtc\":\"2026-11-17T09:00:00+00:00\"}");

        var read = _store.Read();

        Assert.Equal(DataVersionMarkerStatus.Read, read.Status);
        Assert.Empty(read.Marker!.History);
    }
}
