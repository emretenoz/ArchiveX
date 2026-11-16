using System.Security.Cryptography;
using System.Text.Json;
using ArchiveX.Application;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Organization;
using ArchiveX.Application.Persistence;
using ArchiveX.Application.Sources;
using ArchiveX.Application.Storage;
using ArchiveX.Indexing;
using ArchiveX.Infrastructure;
using ArchiveX.Infrastructure.Paths;
using ArchiveX.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace ArchiveX.Integration.Tests.Release;

/// <summary>
/// Controlled development upgrade fixture for the INSTALLED package (Phase 7, docs/RELEASE_CHECKLIST.md). Opt-in only:
/// every step skips itself unless <c>ARCHIVEX_FIXTURE_DIR</c> names a folder under %TEMP%. Never point it at real data.
/// <list type="number">
/// <item><c>ARCHIVEX_FIXTURE_STEP=seed</c>: synthetic referenced folder + managed imports + collection/tag/favorite.</item>
/// <item>Run the OLD installed package on <c>&lt;dir&gt;\data</c>, then <c>snapshot</c>: records counts, job ids and file hashes.</item>
/// <item>Upgrade the package, run the NEW one on the same data, then <c>verify</c>: everything recorded must be unchanged.</item>
/// </list>
/// </summary>
public sealed class InstalledUpgradeFixture
{
    private static readonly string? FixtureDir = Environment.GetEnvironmentVariable("ARCHIVEX_FIXTURE_DIR");
    private static readonly string? Step = Environment.GetEnvironmentVariable("ARCHIVEX_FIXTURE_STEP");
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string DataDir => Path.Combine(FixtureDir!, "data");

    private static string Expectations => Path.Combine(FixtureDir!, "expectations.json");

    private static void Require(string step)
    {
        Assert.SkipUnless(FixtureDir is not null && Step == step,
            $"Opt-in packaged upgrade fixture: set ARCHIVEX_FIXTURE_DIR (under %TEMP%) and ARCHIVEX_FIXTURE_STEP={step}.");
        var full = Path.GetFullPath(FixtureDir!);
        Assert.True(full.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase),
            "The fixture directory must be under %TEMP% so real ArchiveX data can never be used.");
    }

    [Fact]
    public async Task Seed()
    {
        Require("seed");
        Assert.False(Directory.Exists(DataDir), "Seed needs an empty fixture directory.");

        var paths = new AppPaths(DataDir);
        paths.EnsureDirectories();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddArchiveXInfrastructure(paths).AddArchiveXApplication().AddArchiveXStorage().AddArchiveXIndexing();
        await using var provider = services.BuildServiceProvider();
        var db = provider.GetRequiredService<ILibraryDatabase>();
        await db.InitializeAsync(Ct);
        Assert.Equal(DatabaseState.Ready, db.State);

        var referenced = Path.Combine(FixtureDir!, "Referenced Files");
        Write(Path.Combine(referenced, "rapor 2026.txt"), "ArchiveX upgrade fixture: referenced text, searchable word kehribar.");
        Write(Path.Combine(referenced, "Fotoğraflar", "ıslak zemin.csv"), "a;b\n1;2\n");
        WriteBytes(Path.Combine(referenced, "data.bin"), 4096, 7);
        var source = await provider.GetRequiredService<ISourceService>().RegisterAsync(referenced, "Fixture folder", Ct);
        await provider.GetRequiredService<IFolderScanner>().ScanAsync(source.Id, null, Ct);

        var originals = Path.Combine(FixtureDir!, "Import Originals");
        var importer = provider.GetRequiredService<IManagedImporter>();
        var imported = new List<Guid>();
        foreach (var (name, seed) in new[] { ("sözleşme.pdf", 11), ("arşiv notları.md", 12), ("görsel.raw", 13) })
        {
            var file = WriteBytes(Path.Combine(originals, name), 2048 + seed, seed);
            imported.Add((await importer.ImportAsync(new ImportRequest(file) { Description = "fixture import" }, null, Ct)).Item.Id);
        }

        var collections = provider.GetRequiredService<ICollectionService>();
        var collection = await collections.CreateAsync("Upgrade fixture", null, "synthetic", Ct);
        await collections.AddItemsAsync(collection.Id, imported.Take(2).ToArray(), Ct);
        var tags = provider.GetRequiredService<ITagService>();
        var tag = await tags.CreateAsync("fixture", null, Ct);
        await tags.AssignAsync(tag.Id, imported, Ct);
        await provider.GetRequiredService<ILibraryCatalog>().SetFavoriteAsync([imported[0]], true, Ct);

        await File.WriteAllTextAsync(paths.SettingsFile, "{\n  \"Theme\": \"Dark\",\n  \"Language\": \"Turkish\"\n}", Ct);
        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task Snapshot()
    {
        Require("snapshot");
        await File.WriteAllTextAsync(Expectations, JsonSerializer.Serialize(Capture(), Indented), Ct);
    }

    [Fact]
    public async Task Verify()
    {
        Require("verify");
        var before = JsonSerializer.Deserialize<State>(await File.ReadAllTextAsync(Expectations, Ct))!;
        var after = Capture();

        Assert.Equal(before.Counts, after.Counts);
        Assert.Equal(before.SchemaVersion, after.SchemaVersion);
        Assert.All(before.JobIds, id => Assert.Contains(id, after.JobIds));
        Assert.Equal(before.VaultFiles, after.VaultFiles);
        Assert.Equal(before.ReferencedFiles, after.ReferencedFiles);
        Assert.Equal(before.OriginalFiles, after.OriginalFiles);
        Assert.Equal(before.Settings, after.Settings);
        Assert.All(before.Backups, b => Assert.Contains(b, after.Backups));
        Assert.All(before.Thumbnails, t => Assert.Contains(t, after.Thumbnails));
    }

    private sealed record State(
        Dictionary<string, long> Counts,
        long SchemaVersion,
        List<string> JobIds,
        SortedDictionary<string, string> VaultFiles,
        SortedDictionary<string, string> ReferencedFiles,
        SortedDictionary<string, string> OriginalFiles,
        string Settings,
        List<string> Backups,
        List<string> Thumbnails);

    private static State Capture()
    {
        var builder = new SqliteConnectionStringBuilder { DataSource = Path.Combine(DataDir, "library", "archivex.db"), Mode = SqliteOpenMode.ReadOnly, Pooling = false };
        using var c = new SqliteConnection(builder.ToString());
        c.Open();
        long Scalar(string sql)
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            return Convert.ToInt64(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        }

        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var table in new[] { "LibraryItems", "FileLocations", "ManagedBlobs", "Sources", "Collections", "CollectionItems", "Tags", "ItemTags", "IndexDocuments" })
        {
            counts[table] = Scalar($"SELECT count(*) FROM {table}");
        }

        counts["Favorites"] = Scalar("SELECT count(*) FROM LibraryItems WHERE is_favorite = 1");
        var jobs = new List<string>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT id FROM BackgroundJobs ORDER BY id";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                jobs.Add(r.GetString(0));
            }
        }

        var schema = Scalar("SELECT max(version) FROM schema_migrations");
        c.Close();
        return new State(counts, schema, jobs,
            Hashes(Path.Combine(DataDir, "vault")), Hashes(Path.Combine(FixtureDir!, "Referenced Files")), Hashes(Path.Combine(FixtureDir!, "Import Originals")),
            File.ReadAllText(Path.Combine(DataDir, "settings.json")),
            Names(Path.Combine(DataDir, "library", "backups")), Hashes(Path.Combine(DataDir, "cache", "thumbnails")).Select(kv => kv.Key + "=" + kv.Value).ToList());
    }

    private static SortedDictionary<string, string> Hashes(string root)
    {
        var result = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(root))
        {
            return result;
        }

        foreach (var file in Directory.EnumerateFiles(root, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }))
        {
            result[Path.GetRelativePath(root, file)] = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file)));
        }

        return result;
    }

    private static List<string> Names(string root) =>
        Directory.Exists(root) ? Directory.EnumerateFiles(root).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal).ToList() : [];

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static string WriteBytes(string path, int size, int seed)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        File.WriteAllBytes(path, data);
        return path;
    }
}
