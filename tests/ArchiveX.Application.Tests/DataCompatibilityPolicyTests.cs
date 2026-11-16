using ArchiveX.Application.Versioning;

namespace ArchiveX.Application.Tests;

/// <summary>Version compatibility, downgrade rejection and marker bookkeeping (ADR-056).</summary>
public sealed class DataCompatibilityPolicyTests
{
    private const int Schema = 4;
    private static readonly DateTimeOffset Now = new(2026, 11, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly AppVersion Current = AppVersion.Parse("0.1.0-preview");

    private static DataVersionMarkerRead Marker(string last, string highest, int schema = Schema, int format = DataCompatibilityPolicy.CurrentDataFormatVersion) =>
        new(DataVersionMarkerStatus.Read, new DataVersionMarker(format, last, highest, schema, Now.AddDays(-1), []));

    [Fact]
    public void Empty_directory_is_new()
    {
        var r = DataCompatibilityPolicy.Evaluate(Current, Schema, DataVersionMarkerRead.Missing, libraryExists: false);

        Assert.Equal(DataCompatibilityKind.NewDataDirectory, r.Kind);
        Assert.True(r.CanOpen);
    }

    [Fact]
    public void Library_without_marker_is_opened_as_unknown_history()
    {
        // Data created before Phase 7: the migration runner's schema check still protects it.
        var r = DataCompatibilityPolicy.Evaluate(Current, Schema, DataVersionMarkerRead.Missing, libraryExists: true);

        Assert.Equal(DataCompatibilityKind.UnknownHistory, r.Kind);
        Assert.True(r.CanOpen);
    }

    [Fact]
    public void Unreadable_marker_does_not_block_and_explains()
    {
        var read = new DataVersionMarkerRead(DataVersionMarkerStatus.Unreadable, Problem: "invalid JSON");

        var r = DataCompatibilityPolicy.Evaluate(Current, Schema, read, libraryExists: true);

        Assert.Equal(DataCompatibilityKind.UnknownHistory, r.Kind);
        Assert.True(r.CanOpen);
        Assert.Contains("invalid JSON", r.Explanation, StringComparison.Ordinal);
    }

    [Fact]
    public void Same_version_is_recognised()
    {
        var r = DataCompatibilityPolicy.Evaluate(Current, Schema, Marker("0.1.0-preview", "0.1.0-preview"), true);

        Assert.Equal(DataCompatibilityKind.SameVersion, r.Kind);
    }

    [Theory]
    [InlineData("0.0.9", "0.0.9")]
    [InlineData("0.1.0-alpha", "0.1.0-alpha")]
    public void Newer_build_is_an_upgrade(string last, string highest)
    {
        var r = DataCompatibilityPolicy.Evaluate(Current, Schema, Marker(last, highest, schema: 3), true);

        Assert.Equal(DataCompatibilityKind.Upgrade, r.Kind);
        Assert.True(r.CanOpen);
        Assert.Equal(AppVersion.Parse(last).ToDisplayString(), r.PreviousVersion);
    }

    [Fact]
    public void Older_build_on_same_schema_is_a_compatible_downgrade()
    {
        var r = DataCompatibilityPolicy.Evaluate(Current, Schema, Marker("0.1.0", "0.1.0"), true);

        Assert.Equal(DataCompatibilityKind.CompatibleDowngrade, r.Kind);
        Assert.True(r.CanOpen);
        Assert.Equal("0.1.0", r.PreviousVersion);
    }

    [Fact]
    public void Older_build_on_newer_schema_is_blocked()
    {
        var r = DataCompatibilityPolicy.Evaluate(Current, Schema, Marker("0.2.0", "0.2.0", schema: Schema + 1), true);

        Assert.Equal(DataCompatibilityKind.BlockedNewerData, r.Kind);
        Assert.False(r.CanOpen);
        Assert.Contains("0.2.0", r.Explanation, StringComparison.Ordinal);
        Assert.Contains("nothing was changed", r.Explanation, StringComparison.Ordinal);
    }

    [Fact]
    public void Newer_data_format_is_blocked_even_when_the_schema_matches()
    {
        var r = DataCompatibilityPolicy.Evaluate(Current, Schema,
            Marker("0.3.0", "0.3.0", format: DataCompatibilityPolicy.CurrentDataFormatVersion + 1), true);

        Assert.Equal(DataCompatibilityKind.BlockedNewerData, r.Kind);
        Assert.False(r.CanOpen);
    }

    [Fact]
    public void Downgrade_is_judged_against_the_highest_version_ever_used()
    {
        // 0.2.0 used the data, then 0.1.5 (same schema) opened it last; 0.1.8 is still older than the newest user.
        var r = DataCompatibilityPolicy.Evaluate(AppVersion.Parse("0.1.8"), Schema, Marker("0.1.5", "0.2.0"), true);

        Assert.Equal(DataCompatibilityKind.CompatibleDowngrade, r.Kind);
        Assert.Equal("0.2.0", r.PreviousVersion);
    }

    [Fact]
    public void Unrecognised_version_text_is_unknown_history()
    {
        var r = DataCompatibilityPolicy.Evaluate(Current, Schema, Marker("banana", "banana"), true);

        Assert.Equal(DataCompatibilityKind.UnknownHistory, r.Kind);
        Assert.True(r.CanOpen);
    }

    [Fact]
    public void Next_marker_keeps_the_highest_version_and_appends_history_once()
    {
        var previous = new DataVersionMarker(1, "0.2.0", "0.2.0", Schema, Now.AddDays(-2), [new("0.2.0", Schema, Now.AddDays(-2))]);

        var next = DataCompatibilityPolicy.NextMarker(previous, Current, Schema, Now);
        var again = DataCompatibilityPolicy.NextMarker(next, Current, Schema, Now.AddMinutes(5));

        Assert.Equal("0.1.0-preview", next.LastAppVersion);
        Assert.Equal("0.2.0", next.HighestAppVersion);
        Assert.Equal(2, next.History.Count);
        Assert.Equal(2, again.History.Count);
        Assert.Equal(Now.AddMinutes(5), again.LastOpenedUtc);
    }

    [Fact]
    public void Next_marker_raises_highest_on_upgrade_and_caps_history()
    {
        var history = Enumerable.Range(0, 60).Select(i => new DataVersionEntry($"0.0.{i}", 1, Now)).ToList();
        var previous = new DataVersionMarker(1, "0.0.59", "0.0.59", 1, Now, history);

        var next = DataCompatibilityPolicy.NextMarker(previous, Current, Schema, Now, historyLimit: 50);

        Assert.Equal("0.1.0-preview", next.HighestAppVersion);
        Assert.Equal(50, next.History.Count);
        Assert.Equal("0.1.0-preview", next.History[^1].AppVersion);
        Assert.Equal(Schema, next.SchemaVersion);
        Assert.Equal(DataCompatibilityPolicy.CurrentDataFormatVersion, next.FormatVersion);
    }

    [Fact]
    public void Build_metadata_is_not_stored()
    {
        var next = DataCompatibilityPolicy.NextMarker(null, AppVersion.Parse("0.1.0-preview+abcdef12"), Schema, Now);

        Assert.Equal("0.1.0-preview", next.LastAppVersion);
        Assert.Single(next.History);
    }
}
