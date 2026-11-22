using ArchiveX.Application.Settings;
using ArchiveX.Infrastructure.Paths;
using ArchiveX.Infrastructure.Settings;
using ArchiveX.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArchiveX.Infrastructure.Tests;

/// <summary>
/// Phase 18 acceptance criterion "a stored language preference survives upgrade": settings files written by the real code of earlier
/// versions (Fixtures/Settings/README.md) are read by the current version.
/// </summary>
public sealed class SettingsUpgradeTests : IDisposable
{
    private readonly TestDirectory _dir = new();
    private readonly AppPaths _paths;
    private readonly JsonSettingsStore _store;

    public SettingsUpgradeTests()
    {
        _paths = new AppPaths(_dir.Path);
        _store = new JsonSettingsStore(_paths, new FakeClock(new DateTimeOffset(2026, 11, 22, 12, 0, 0, TimeSpan.Zero)), NullLogger<JsonSettingsStore>.Instance);
    }

    public void Dispose() => _dir.Dispose();

    public static TheoryData<string, bool, bool> Fixtures() => new()
    {
        { "0.1.0-phase7-20982c2.settings.json", false, false },
        { "phase11-9a1e29e.settings.json", true, false },
        { "phase17-6477eac.settings.json", true, true },
    };

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void The_language_and_every_other_preference_of_an_older_version_survive(string fixture, bool hasLayout, bool hasLan)
    {
        Install(fixture);

        var loaded = _store.Load();

        Assert.Equal(LanguagePreference.Turkish, loaded.Language);
        Assert.Equal(ThemePreference.Dark, loaded.Theme);
        Assert.Equal(1024, loaded.ThumbnailCacheMegabytes);
        Assert.Equal(hasLayout ? LibraryLayout.Grid : LibraryLayout.List, loaded.LibraryLayout);
        Assert.Equal(!hasLayout, loaded.ShowGettingStarted); // newer preferences get their defaults
        Assert.Equal(hasLan, loaded.LanTransferEnabled);
        Assert.Empty(Directory.GetFiles(_dir.Path, "settings.json.corrupt-*")); // never treated as damaged
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public async Task Changing_an_unrelated_setting_after_the_upgrade_keeps_the_language(string fixture, bool hasLayout, bool hasLan)
    {
        _ = hasLayout;
        _ = hasLan;
        Install(fixture);
        using var service = new SettingsService(_store, NullLogger<SettingsService>.Instance);

        await service.UpdateAsync(s => s with { Theme = ThemePreference.Light }, TestContext.Current.CancellationToken);

        var reread = new JsonSettingsStore(_paths, new FakeClock(DateTimeOffset.UtcNow), NullLogger<JsonSettingsStore>.Instance).Load();
        Assert.Equal(LanguagePreference.Turkish, reread.Language);
        Assert.Equal(ThemePreference.Light, reread.Theme);
        Assert.Equal(1024, reread.ThumbnailCacheMegabytes);
        Assert.Contains("\"Language\": \"Turkish\"", await File.ReadAllTextAsync(_paths.SettingsFile, TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    [Fact]
    public void The_fixtures_are_the_files_the_old_versions_wrote()
    {
        // Guards against "tidying" the fixtures by hand: the oldest one has exactly the fields 0.1.0 knew, in its order.
        var text = File.ReadAllText(FixturePath("0.1.0-phase7-20982c2.settings.json"));
        Assert.Equal(
            ["SchemaVersion", "Theme", "Language", "ThumbnailCacheMegabytes"],
            System.Text.Json.JsonDocument.Parse(text).RootElement.EnumerateObject().Select(p => p.Name));
    }

    private void Install(string fixture)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_paths.SettingsFile)!);
        File.Copy(FixturePath(fixture), _paths.SettingsFile);
    }

    private static string FixturePath(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "Settings", name);
}
