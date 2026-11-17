using ArchiveX.Application;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Organization;
using ArchiveX.Application.Persistence;
using ArchiveX.Infrastructure;
using ArchiveX.Infrastructure.Paths;
using ArchiveX.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ArchiveX.Tests.Support;

/// <summary>
/// A fully initialized library (real SQLite file, real migrations) inside an isolated temp directory.
/// </summary>
public sealed class TestLibrary : IDisposable
{
    public static readonly DateTimeOffset Start = new(2026, 11, 16, 9, 0, 0, TimeSpan.Zero);

    private readonly ServiceProvider _provider;

    private TestLibrary(TestDirectory directory, Action<IServiceCollection>? configure)
    {
        Directory = directory;
        Paths = new AppPaths(directory.Combine("appdata"));
        Clock = new FakeClock(Start);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddArchiveXInfrastructure(Paths).AddArchiveXApplication();
        configure?.Invoke(services);
        services.Replace(ServiceDescriptor.Singleton<IClock>(Clock));
        _provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
    }

    public TestDirectory Directory { get; }

    public AppPaths Paths { get; }

    public FakeClock Clock { get; }

    public ILibraryDatabase Database => _provider.GetRequiredService<ILibraryDatabase>();

    public ILibraryCatalog Catalog => _provider.GetRequiredService<ILibraryCatalog>();

    public ICatalogSearch Search => _provider.GetRequiredService<ICatalogSearch>();

    public ICatalogStatistics Statistics => _provider.GetRequiredService<ICatalogStatistics>();

    public ICollectionService Collections => _provider.GetRequiredService<ICollectionService>();

    public ITagService Tags => _provider.GetRequiredService<ITagService>();

    public SqliteConnectionFactory Connections => _provider.GetRequiredService<SqliteConnectionFactory>();

    /// <summary>Resolves any registered service (for layers added through the configure callback).</summary>
    public T Get<T>() where T : notnull => _provider.GetRequiredService<T>();

    public static Task<TestLibrary> CreateAsync(Action<IServiceCollection>? configure = null) => CreateAsync(new TestDirectory(), configure);

    /// <summary>Opens (or reopens) a library rooted in <paramref name="directory"/>, simulating an app restart.</summary>
    public static async Task<TestLibrary> CreateAsync(TestDirectory directory, Action<IServiceCollection>? configure = null)
    {
        var library = new TestLibrary(directory, configure);
        await library.Database.InitializeAsync();
        if (library.Database.State != DatabaseState.Ready)
        {
            throw new InvalidOperationException("Test database failed to initialize: " + library.Database.FailureReason);
        }

        return library;
    }

    /// <summary>Opens a library like <see cref="CreateAsync(TestDirectory, Action{IServiceCollection}?)"/> but returns it even when the database is not Ready.</summary>
    public static async Task<TestLibrary> OpenAsync(TestDirectory directory, Action<IServiceCollection>? configure = null)
    {
        var library = new TestLibrary(directory, configure);
        await library.Database.InitializeAsync();
        return library;
    }

    /// <summary>A referenced file path inside the test directory (the file itself is not created).</summary>
    public string PathFor(string name) => Directory.Combine("files", name);

    /// <summary>Adds a referenced item; <paramref name="fileName"/> defaults to the display name.</summary>
    public Task<Domain.Library.LibraryItem> AddReferencedAsync(string name, long size = 100, string? description = null, string? fileName = null)
    {
        Clock.UtcNow = Clock.UtcNow.AddSeconds(1);
        return Catalog.AddItemAsync(
            new NewLibraryItem(name, size) { Description = description },
            new NewReferencedLocation(PathFor(fileName ?? name), size));
    }

    /// <summary>Releases the database without deleting the directory (for restart simulations).</summary>
    public void CloseKeepingFiles()
    {
        _provider.Dispose();
        SqliteConnection.ClearAllPools();
    }

    public void Dispose()
    {
        CloseKeepingFiles();
        Directory.Dispose();
    }
}
