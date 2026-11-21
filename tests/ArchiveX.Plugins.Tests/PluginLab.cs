using System.IO.Compression;
using System.Text;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Plugins;
using ArchiveX.Domain.Jobs;
using ArchiveX.Infrastructure.Plugins;
using ArchiveX.Plugin;
using ArchiveX.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ArchiveX.Plugins.Tests;

/// <summary>
/// An isolated ArchiveX library (data root under %TEMP%\ArchiveX.Tests) with the real plugin stack: registry, AppContainer sandbox,
/// restricted host (the real ArchiveX.PluginHost.exe from the test output), job engine. Disposing deletes every AppContainer profile
/// the lab created and the data root.
/// </summary>
public sealed class PluginLab : IDisposable
{
    public const string ClassifierId = "samples.metadata-classifier";
    public const string ExporterId = "samples.metadata-exporter";
    public const string FaultId = "tests.fault-sample";

    public static readonly string PackagesDirectory = Path.Combine(AppContext.BaseDirectory, "plugins");

    private readonly HashSet<string> _ids = new(StringComparer.Ordinal) { ClassifierId, ExporterId, FaultId };
    private readonly bool _ownsDirectory;

    private PluginLab(TestDirectory directory, TestLibrary library, bool ownsDirectory)
    {
        Directory = directory;
        Library = library;
        _ownsDirectory = ownsDirectory;
    }

    public TestDirectory Directory { get; }

    public TestLibrary Library { get; private set; }

    public PluginService Plugins => Library.Get<PluginService>();

    public IPluginCatalog PluginCatalog => Library.Get<IPluginCatalog>();

    public JobScheduler Jobs => Library.Get<JobScheduler>();

    public PluginLayout Layout => Plugins.Layout;

    public static string Package(string fileName) => Path.Combine(PackagesDirectory, fileName);

    public static string ClassifierPackage => Package("ArchiveX.Sample.MetadataClassifier.axplugin");

    public static string ExporterPackage => Package("ArchiveX.Sample.MetadataExporter.axplugin");

    public static string FaultPackage => Package("ArchiveX.Plugin.FaultSample.axplugin");

    public static Task<PluginLab> CreateAsync(PluginDeadlines? deadlines = null) => CreateAsync(new TestDirectory(), ownsDirectory: true, deadlines);

    public static async Task<PluginLab> CreateAsync(TestDirectory directory, bool ownsDirectory, PluginDeadlines? deadlines = null)
    {
        var library = await TestLibrary.CreateAsync(directory, Configure);
        var lab = new PluginLab(directory, library, ownsDirectory);
        if (deadlines is not null)
        {
            lab.Plugins.Deadlines = deadlines;
        }

        await lab.Jobs.StartAsync();
        return lab;
    }

    private static void Configure(IServiceCollection services)
    {
        services.Replace(ServiceDescriptor.Singleton(new PluginHostOptions { HostDirectory = AppContext.BaseDirectory }));
        services.Replace(ServiceDescriptor.Singleton(JobTestKit.FastOptions()));
    }

    /// <summary>Short deadlines for hang tests (the host is ended after them).</summary>
    public static PluginDeadlines ShortDeadlines { get; } = new(TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(1));

    public void Track(string id) => _ids.Add(id);

    /// <summary>Simulates an ArchiveX restart on the same data root.</summary>
    public async Task RestartAsync()
    {
        await Jobs.StopAsync();
        Plugins.StopAll();
        Library.CloseKeepingFiles();
        Library = await TestLibrary.CreateAsync(Directory, Configure);
        await Jobs.StartAsync();
    }

    public async Task<PluginRecord> InstallAsync(string package)
    {
        var preview = await Plugins.PreviewPackageAsync(package);
        Assert.True(preview.CanInstall, $"package {Path.GetFileName(package)} not installable: {preview.PackageError} {string.Join(",", preview.ManifestProblems)}");
        return await Plugins.InstallAsync(preview.Token);
    }

    public async Task EnableAsync(string id, params string[] grants)
    {
        var (result, detail) = await Plugins.EnableAsync(id, grants);
        Assert.True(result == PluginEnableResult.Enabled, $"enable failed: {result} {detail}");
    }

    public async Task<PluginRecord> InstallAndEnableClassifierAsync(params string[] extra)
    {
        var record = await InstallAsync(ClassifierPackage);
        await EnableAsync(ClassifierId, [PluginPermissions.ReadItems, PluginPermissions.WriteLabels, .. extra]);
        return record;
    }

    public async Task<PluginRecord> InstallFaultAsync(string mode, string argument = "", bool enable = true)
    {
        var record = await InstallAsync(FaultPackage);
        await SetModeAsync(mode, argument);
        if (enable)
        {
            await EnableAsync(FaultId, PluginPermissions.ReadItems, PluginPermissions.WriteLabels, PluginPermissions.WriteExport);
        }

        return record;
    }

    public Task SetModeAsync(string mode, string argument = "")
    {
        System.IO.Directory.CreateDirectory(Layout.DataFolder(FaultId));
        return File.WriteAllTextAsync(Path.Combine(Layout.DataFolder(FaultId), "mode.txt"), mode + "\n" + argument + "\n");
    }

    public async Task<List<Guid>> AddItemsAsync(int count, string prefix = "item")
    {
        var ids = new List<Guid>(count);
        for (var i = 0; i < count; i++)
        {
            var ext = (i % 4) switch { 0 => ".jpg", 1 => ".mp4", 2 => ".pdf", _ => ".bin" };
            var item = await Library.AddReferencedAsync($"{prefix}-{i:D5}{ext}", size: (i % 3) switch { 0 => 10, 1 => 5 * 1024 * 1024, _ => 300L * 1024 * 1024 });
            ids.Add(item.Id);
        }

        return ids;
    }

    /// <summary>Runs a classification job and waits for its end state.</summary>
    public async Task<JobRecord> ClassifyAsync(string id, PluginItemScope? scope = null, TimeSpan? timeout = null)
    {
        var enqueued = await Jobs.EnqueueAsync(PluginClassificationJobHandler.Request(id, scope ?? PluginItemScope.All, id));
        return await Jobs.WaitAsync(enqueued.Job.Id, timeout ?? TimeSpan.FromSeconds(90));
    }

    public async Task<IReadOnlyList<ItemPluginLabel>> LabelsOfAsync(Guid itemId) => await PluginCatalog.ReadItemLabelsAsync(itemId, CancellationToken.None);

    /// <summary>Repacks a package with a changed manifest (same code), for update and compatibility tests.</summary>
    public string Repack(string package, Func<string, string> changeManifest, string? name = null)
    {
        var target = Directory.Combine(name ?? (Guid.NewGuid().ToString("N") + ".axplugin"));
        using var source = ZipFile.OpenRead(package);
        using var output = ZipFile.Open(target, ZipArchiveMode.Create);
        foreach (var entry in source.Entries)
        {
            var copy = output.CreateEntry(entry.FullName);
            using var from = entry.Open();
            using var to = copy.Open();
            if (entry.FullName == PluginManifestParser.FileName)
            {
                using var reader = new StreamReader(from, Encoding.UTF8);
                var bytes = Encoding.UTF8.GetBytes(changeManifest(reader.ReadToEnd()));
                to.Write(bytes);
            }
            else
            {
                from.CopyTo(to);
            }
        }

        return target;
    }

    public void Dispose()
    {
        try
        {
            Jobs.StopAsync().GetAwaiter().GetResult();
        }
        catch (ObjectDisposedException)
        {
        }

        Plugins.StopAll();
        var sandbox = Library.Get<AppContainerPluginSandbox>();
        foreach (var id in _ids)
        {
            _ = sandbox.ReleaseAsync(id, CancellationToken.None);
        }

        Library.CloseKeepingFiles();
        if (_ownsDirectory)
        {
            Directory.Dispose();
        }
    }
}
