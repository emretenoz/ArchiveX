using ArchiveX.Application;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Integrity;
using ArchiveX.Application.Settings;
using ArchiveX.Infrastructure;
using ArchiveX.Infrastructure.Paths;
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
            .AddArchiveXStorage();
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
