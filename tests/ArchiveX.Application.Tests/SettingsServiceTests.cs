using ArchiveX.Application.Settings;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArchiveX.Application.Tests;

public class SettingsServiceTests
{
    private sealed class InMemoryStore(AppSettings initial) : ISettingsStore
    {
        public AppSettings Stored { get; private set; } = initial;

        public int SaveCount { get; private set; }

        public Exception? FailWith { get; set; }

        public AppSettings Load() => Stored;

        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
        {
            if (FailWith is not null)
            {
                return Task.FromException(FailWith);
            }

            SaveCount++;
            Stored = settings;
            return Task.CompletedTask;
        }
    }

    private static SettingsService Create(InMemoryStore store) =>
        new(store, NullLogger<SettingsService>.Instance);

    [Fact]
    public void Loads_current_settings_from_store_on_construction()
    {
        var store = new InMemoryStore(new AppSettings { Theme = ThemePreference.Dark });
        using var service = Create(store);

        Assert.Equal(ThemePreference.Dark, service.Current.Theme);
    }

    [Fact]
    public async Task Update_persists_and_raises_Changed()
    {
        var store = new InMemoryStore(new AppSettings());
        using var service = Create(store);
        AppSettings? raised = null;
        service.Changed += (_, s) => raised = s;

        await service.UpdateAsync(s => s with { Language = LanguagePreference.Turkish }, TestContext.Current.CancellationToken);

        Assert.Equal(LanguagePreference.Turkish, service.Current.Language);
        Assert.Equal(LanguagePreference.Turkish, store.Stored.Language);
        Assert.Equal(1, store.SaveCount);
        Assert.Equal(service.Current, raised);
    }

    [Fact]
    public async Task Update_without_change_does_not_write()
    {
        var store = new InMemoryStore(new AppSettings());
        using var service = Create(store);
        var raised = false;
        service.Changed += (_, _) => raised = true;

        await service.UpdateAsync(s => s with { }, TestContext.Current.CancellationToken);

        Assert.Equal(0, store.SaveCount);
        Assert.False(raised);
    }

    [Fact]
    public async Task Failed_save_leaves_current_settings_unchanged()
    {
        var store = new InMemoryStore(new AppSettings()) { FailWith = new IOException("disk full") };
        using var service = Create(store);
        var raised = false;
        service.Changed += (_, _) => raised = true;

        await Assert.ThrowsAsync<IOException>(() =>
            service.UpdateAsync(s => s with { Theme = ThemePreference.Light }, TestContext.Current.CancellationToken));

        Assert.Equal(ThemePreference.System, service.Current.Theme);
        Assert.False(raised);
    }

    [Fact]
    public async Task Concurrent_updates_are_serialized_and_none_are_lost()
    {
        var store = new InMemoryStore(new AppSettings());
        using var service = Create(store);

        await Task.WhenAll(
            Task.Run(() => service.UpdateAsync(s => s with { Theme = ThemePreference.Dark }), TestContext.Current.CancellationToken),
            Task.Run(() => service.UpdateAsync(s => s with { Language = LanguagePreference.English }), TestContext.Current.CancellationToken));

        Assert.Equal(ThemePreference.Dark, service.Current.Theme);
        Assert.Equal(LanguagePreference.English, service.Current.Language);
        Assert.Equal(service.Current, store.Stored);
    }
}
