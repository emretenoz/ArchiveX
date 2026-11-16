using ArchiveX.Application;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Integrity;
using ArchiveX.Application.Preview;
using ArchiveX.Application.Settings;
using ArchiveX.Indexing;
using ArchiveX.Infrastructure;
using ArchiveX.Infrastructure.Paths;
using ArchiveX.Preview;
using ArchiveX.Storage;
using ArchiveX.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Integration.Tests;

/// <summary>Builds the same non-UI service graph the desktop app composes at startup.</summary>
public class CompositionTests
{
    private static ServiceProvider Build(string root)
    {
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        services
            .AddArchiveXInfrastructure(new AppPaths(root))
            .AddArchiveXApplication()
            .AddArchiveXStorage()
            .AddArchiveXIndexing()
            .AddArchiveXPreview()
            .AddArchiveXDiagnostics();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    [Fact]
    public void Service_graph_validates_and_resolves()
    {
        using var dir = new TestDirectory();
        using var provider = Build(dir.Path);

        Assert.NotNull(provider.GetRequiredService<IAppPaths>());
        Assert.NotNull(provider.GetRequiredService<IClock>());
        Assert.NotNull(provider.GetRequiredService<ISettingsService>());
        Assert.NotNull(provider.GetRequiredService<IContentHasher>());
        Assert.NotNull(provider.GetRequiredService<IPreviewService>());
        Assert.NotNull(provider.GetRequiredService<IThumbnailService>());
        Assert.NotNull(provider.GetRequiredService<IThumbnailCache>());
        Assert.NotNull(provider.GetRequiredService<IItemMetadataStore>());

        // Every format family has exactly one provider, in the documented selection order.
        var providers = provider.GetServices<IPreviewProvider>().Select(p => p.Kind).ToArray();
        Assert.Equal([PreviewKind.Image, PreviewKind.Pdf, PreviewKind.Media, PreviewKind.Text], providers);
        var formats = provider.GetServices<IPreviewProvider>().SelectMany(p => p.SupportedFormats).ToArray();
        Assert.Equal(formats.Length, formats.Distinct().Count());
    }

    [Fact]
    public async Task Thumbnail_cache_lives_under_the_cache_folder_not_the_vault()
    {
        using var dir = new TestDirectory();
        using var provider = Build(dir.Path);
        var paths = provider.GetRequiredService<IAppPaths>();

        var usage = await provider.GetRequiredService<IThumbnailCache>().GetUsageAsync(TestContext.Current.CancellationToken);

        Assert.StartsWith(paths.CacheDirectory + Path.DirectorySeparatorChar, usage.Directory, StringComparison.OrdinalIgnoreCase);
        Assert.False(usage.Directory.StartsWith(paths.DefaultVaultDirectory, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(AppSettings.DefaultThumbnailCacheMegabytes * 1024L * 1024, usage.LimitBytes);
    }

    [Fact]
    public async Task Settings_survive_a_simulated_restart()
    {
        using var dir = new TestDirectory();

        using (var first = Build(dir.Path))
        {
            await first.GetRequiredService<ISettingsService>()
                .UpdateAsync(s => s with { Theme = ThemePreference.Light, Language = LanguagePreference.Turkish }, TestContext.Current.CancellationToken);
        }

        using var second = Build(dir.Path);
        var current = second.GetRequiredService<ISettingsService>().Current;
        Assert.Equal(ThemePreference.Light, current.Theme);
        Assert.Equal(LanguagePreference.Turkish, current.Language);
    }
}

/// <summary>The job engine as composed in the app.</summary>
public class JobCompositionTests
{
    [Fact]
    public void Every_job_kind_has_exactly_one_handler_and_the_scheduler_resolves()
    {
        using var dir = new TestDirectory();
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        services.AddArchiveXInfrastructure(new AppPaths(dir.Path)).AddArchiveXApplication().AddArchiveXStorage()
            .AddArchiveXIndexing().AddArchiveXPreview().AddArchiveXDiagnostics();
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

        var kinds = provider.GetServices<ArchiveX.Application.Jobs.IJobHandler>().Select(h => h.Kind).ToArray();
        Assert.Equal(Enum.GetValues<ArchiveX.Domain.Jobs.JobKind>().Order(), kinds.Order());
        Assert.Same(provider.GetRequiredService<ArchiveX.Application.Jobs.IJobScheduler>(), provider.GetRequiredService<ArchiveX.Application.Jobs.JobScheduler>());
        Assert.NotNull(provider.GetRequiredService<ArchiveX.Application.Diagnostics.DiagnosticsService>());
        Assert.Equal(2, provider.GetServices<ArchiveX.Application.Recovery.ITemporaryArtifactSource>().Count());
    }
}
