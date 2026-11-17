using ArchiveX.Application.Settings;
using ArchiveX.Infrastructure.Paths;
using ArchiveX.Infrastructure.Settings;
using ArchiveX.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArchiveX.Infrastructure.Tests;

public sealed class JsonSettingsStoreTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 16, 12, 0, 0, TimeSpan.Zero);
    private readonly TestDirectory _dir = new();
    private readonly AppPaths _paths;
    private readonly JsonSettingsStore _store;

    public JsonSettingsStoreTests()
    {
        _paths = new AppPaths(_dir.Path);
        _store = new JsonSettingsStore(_paths, new FakeClock(Now), NullLogger<JsonSettingsStore>.Instance);
    }

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void Load_returns_defaults_when_no_file_exists()
    {
        Assert.Equal(new AppSettings(), _store.Load());
        Assert.False(File.Exists(_paths.SettingsFile));
    }

    [Fact]
    public async Task Save_then_load_round_trips()
    {
        var settings = new AppSettings { Theme = ThemePreference.Dark, Language = LanguagePreference.Turkish };

        await _store.SaveAsync(settings, TestContext.Current.CancellationToken);

        Assert.Equal(settings, _store.Load());
        Assert.False(File.Exists(_store.TempPath));
    }

    [Fact]
    public async Task A_settings_file_written_before_Phase_11_keeps_its_values_and_gets_the_new_defaults()
    {
        // Exactly what 0.1.0 (Phases 1-10) writes: no layout or onboarding preference.
        Directory.CreateDirectory(Path.GetDirectoryName(_paths.SettingsFile)!);
        await File.WriteAllTextAsync(_paths.SettingsFile,
            """{ "SchemaVersion": 1, "Theme": "Dark", "Language": "Turkish", "ThumbnailCacheMegabytes": 1024 }""",
            TestContext.Current.CancellationToken);

        var loaded = _store.Load();

        Assert.Equal(ThemePreference.Dark, loaded.Theme);
        Assert.Equal(LanguagePreference.Turkish, loaded.Language);
        Assert.Equal(1024, loaded.ThumbnailCacheMegabytes);
        Assert.Equal(LibraryLayout.List, loaded.LibraryLayout);
        Assert.True(loaded.ShowGettingStarted);
        Assert.True(File.Exists(_paths.SettingsFile)); // not treated as corrupt
    }

    [Fact]
    public async Task Layout_and_onboarding_preferences_round_trip()
    {
        var settings = new AppSettings { LibraryLayout = LibraryLayout.Grid, ShowGettingStarted = false, Language = LanguagePreference.Turkish };

        await _store.SaveAsync(settings, TestContext.Current.CancellationToken);

        Assert.Equal(settings, _store.Load());
    }

    [Fact]
    public async Task Second_save_keeps_previous_version_as_backup()
    {
        await _store.SaveAsync(new AppSettings { Theme = ThemePreference.Light }, TestContext.Current.CancellationToken);
        await _store.SaveAsync(new AppSettings { Theme = ThemePreference.Dark }, TestContext.Current.CancellationToken);

        Assert.True(File.Exists(_store.BackupPath));
        Assert.Contains("Light", await File.ReadAllTextAsync(_store.BackupPath, TestContext.Current.CancellationToken), StringComparison.Ordinal);
        Assert.Equal(ThemePreference.Dark, _store.Load().Theme);
    }

    [Fact]
    public async Task Enums_are_stored_as_names_not_numbers()
    {
        await _store.SaveAsync(new AppSettings { Language = LanguagePreference.Turkish }, TestContext.Current.CancellationToken);

        var json = await File.ReadAllTextAsync(_paths.SettingsFile, TestContext.Current.CancellationToken);
        Assert.Contains("\"Turkish\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Corrupt_file_is_preserved_aside_and_defaults_are_returned()
    {
        const string garbage = "{ this is not json";
        await File.WriteAllTextAsync(_paths.SettingsFile, garbage, TestContext.Current.CancellationToken);

        var loaded = _store.Load();

        Assert.Equal(new AppSettings(), loaded);
        Assert.False(File.Exists(_paths.SettingsFile));
        var quarantined = Directory.GetFiles(_dir.Path, "settings.json.corrupt-*");
        var file = Assert.Single(quarantined);
        Assert.EndsWith("corrupt-20261116T120000Z", file, StringComparison.Ordinal);
        Assert.Equal(garbage, await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task An_oversized_settings_file_is_quarantined_without_being_parsed()
    {
        // Phase 9: a valid-looking but 2 MiB file (whitespace padding) is never read into memory and parsed.
        await File.WriteAllTextAsync(_paths.SettingsFile, "{\"theme\":2" + new string(' ', 2 * 1024 * 1024) + "}", TestContext.Current.CancellationToken);

        var loaded = _store.Load();

        Assert.Equal(new AppSettings(), loaded);
        Assert.Single(Directory.GetFiles(_dir.Path, "settings.json.corrupt-*"));
    }

    [Fact]
    public async Task Corrupt_file_falls_back_to_last_good_backup()
    {
        await _store.SaveAsync(new AppSettings { Theme = ThemePreference.Dark }, TestContext.Current.CancellationToken);
        await _store.SaveAsync(new AppSettings { Theme = ThemePreference.Light }, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(_paths.SettingsFile, "[]garbage", TestContext.Current.CancellationToken);

        var loaded = _store.Load();

        Assert.Equal(ThemePreference.Dark, loaded.Theme);
        Assert.Single(Directory.GetFiles(_dir.Path, "settings.json.corrupt-*"));
    }

    [Fact]
    public async Task Repeated_corruption_never_overwrites_earlier_quarantined_files()
    {
        await File.WriteAllTextAsync(_paths.SettingsFile, "bad-1", TestContext.Current.CancellationToken);
        _store.Load();
        await File.WriteAllTextAsync(_paths.SettingsFile, "bad-2", TestContext.Current.CancellationToken);
        _store.Load();

        var contents = Directory.GetFiles(_dir.Path, "settings.json.corrupt-*")
            .Select(File.ReadAllText)
            .Order(StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(["bad-1", "bad-2"], contents);
    }

    [Fact]
    public async Task Unknown_enum_value_is_treated_as_corrupt_and_preserved()
    {
        await File.WriteAllTextAsync(_paths.SettingsFile, """{ "Theme": "Neon" }""", TestContext.Current.CancellationToken);

        Assert.Equal(new AppSettings(), _store.Load());
        Assert.Single(Directory.GetFiles(_dir.Path, "settings.json.corrupt-*"));
    }

    [Fact]
    public async Task Missing_properties_use_defaults()
    {
        await File.WriteAllTextAsync(_paths.SettingsFile, """{ "Language": "English" }""", TestContext.Current.CancellationToken);

        var loaded = _store.Load();

        Assert.Equal(LanguagePreference.English, loaded.Language);
        Assert.Equal(ThemePreference.System, loaded.Theme);
    }

    [Fact]
    public async Task Phase_4_settings_files_load_with_the_default_thumbnail_cache_size()
    {
        await File.WriteAllTextAsync(_paths.SettingsFile, """{ "SchemaVersion": 1, "Theme": "Dark", "Language": "Turkish" }""", TestContext.Current.CancellationToken);

        var loaded = _store.Load();

        Assert.Equal(ThemePreference.Dark, loaded.Theme);
        Assert.Equal(AppSettings.DefaultThumbnailCacheMegabytes, loaded.ThumbnailCacheMegabytes);
    }

    [Fact]
    public async Task Thumbnail_cache_size_round_trips_and_only_the_setting_is_stored()
    {
        await _store.SaveAsync(new AppSettings { ThumbnailCacheMegabytes = 2048 }, TestContext.Current.CancellationToken);

        Assert.Equal(2048, _store.Load().ThumbnailCacheMegabytes);
        var json = await File.ReadAllTextAsync(_paths.SettingsFile, TestContext.Current.CancellationToken);
        Assert.DoesNotContain("LimitBytes", json, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(-5, AppSettings.MinThumbnailCacheMegabytes)]
    [InlineData(0, AppSettings.MinThumbnailCacheMegabytes)]
    [InlineData(1024, 1024)]
    [InlineData(int.MaxValue, AppSettings.MaxThumbnailCacheMegabytes)]
    public void Hand_edited_cache_sizes_are_clamped(int stored, int effectiveMegabytes) =>
        Assert.Equal(effectiveMegabytes * 1024L * 1024, new AppSettings { ThumbnailCacheMegabytes = stored }.ThumbnailCacheLimitBytes());

    [Fact]
    public async Task Save_creates_missing_directory()
    {
        var nested = new AppPaths(_dir.Combine("a", "b"));
        var store = new JsonSettingsStore(nested, new FakeClock(Now), NullLogger<JsonSettingsStore>.Instance);

        await store.SaveAsync(new AppSettings(), TestContext.Current.CancellationToken);

        Assert.True(File.Exists(nested.SettingsFile));
    }
}
