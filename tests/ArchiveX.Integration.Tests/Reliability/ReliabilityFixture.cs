using ArchiveX.Application;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Storage;
using ArchiveX.Domain.Integrity;
using ArchiveX.Indexing;
using ArchiveX.Integration.Tests.Hybrid;
using ArchiveX.Preview;
using ArchiveX.Storage;
using ArchiveX.Storage.Vault;
using ArchiveX.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ArchiveX.Integration.Tests.Reliability;

/// <summary>Full composition (as in the app) inside an isolated temp directory, with a running job scheduler.</summary>
internal static class ReliabilityFixture
{
    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<TestLibrary> CreateAsync(TestDirectory? directory = null, JobSchedulerOptions? options = null, Action<IServiceCollection>? configure = null, bool start = true)
    {
        var lib = await TestLibrary.CreateAsync(directory ?? new TestDirectory(), s =>
        {
            s.AddArchiveXStorage().AddArchiveXIndexing().AddArchiveXPreview().AddArchiveXDiagnostics();
            s.Replace(ServiceDescriptor.Singleton(options ?? JobTestKit.FastOptions()));
            configure?.Invoke(s);
        });
        if (start)
        {
            await lib.Get<JobScheduler>().StartAsync(Ct);
        }

        return lib;
    }

    public static async Task<JobRecord> RunAsync(this TestLibrary lib, JobRequest request)
    {
        var scheduler = lib.Get<JobScheduler>();
        var job = (await scheduler.EnqueueAsync(request, Ct)).Job;
        return await scheduler.WaitAsync(job.Id, TimeSpan.FromMinutes(2));
    }

    public static async Task<VaultLayout> VaultAsync(this TestLibrary lib) => new(await lib.Get<IManagedStorageLocation>().GetRootAsync(Ct));

    /// <summary>Imports generated files directly (not through a job) and returns their hashes.</summary>
    public static async Task<List<ContentHash>> ImportAsync(this TestLibrary lib, params (string Name, int Size, int Seed)[] files)
    {
        var hashes = new List<ContentHash>();
        foreach (var (name, size, seed) in files)
        {
            var path = HybridFixture.WriteFile(lib.Directory.Combine("originals", name), size, seed);
            hashes.Add((await lib.Get<IManagedImporter>().ImportAsync(new ImportRequest(path), null, Ct)).Hash);
        }

        return hashes;
    }

    /// <summary>Flips one byte in the middle of a (read-only) blob file — test corruption only, inside the test directory.</summary>
    public static void Corrupt(string path)
    {
        File.SetAttributes(path, FileAttributes.Normal);
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite))
        {
            stream.Position = stream.Length / 2;
            var b = stream.ReadByte();
            stream.Position = stream.Length / 2;
            stream.WriteByte((byte)(b ^ 0xFF));
        }

        File.SetAttributes(path, FileAttributes.ReadOnly);
    }

    public static async Task WaitForStateAsync(this TestLibrary lib, Guid id, Domain.Jobs.JobState state)
    {
        var store = lib.Get<IJobStore>();
        await JobTestKit.WaitUntilAsync(async () => (await store.GetAsync(id, Ct))?.State == state, TimeSpan.FromMinutes(1));
    }
}
