using System.Security.Cryptography;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.FileOperations;
using ArchiveX.Application.Integrity;
using ArchiveX.Application.Sources;
using ArchiveX.Domain.FileOperations;
using ArchiveX.Domain.Library;
using ArchiveX.Indexing;
using ArchiveX.Storage;
using ArchiveX.Storage.FileOperations;
using ArchiveX.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArchiveX.Integration.Tests.FileOperations;

/// <summary>
/// The Phase 19 test classes run one after another (not in parallel with each other): together they copy, hash and flush thousands of
/// files and start helper processes, so running them as one sequence keeps the suite's peak load lower. They still run in parallel with
/// the rest of the suite. (The PDF preview latency test of ArchiveX.Preview.Tests is load-sensitive on its own: it also fails
/// intermittently on the unchanged Phase 18 baseline under full-suite load — PROGRESS, Phase 19.)
/// </summary>
[CollectionDefinition(FileOperationTestGroup.Name)]
public sealed class FileOperationTestGroup
{
    public const string Name = "Phase 19 file operations";
}

/// <summary>
/// Phase 19 test file system: the real Windows primitives (<see cref="WindowsFileOperationFileSystem"/>) for every read, copy, rename
/// and delete, with two substitutions: the Recycle Bin is simulated by moving the file into a folder of the test directory (so tests
/// never fill the user's real Recycle Bin), and faults can be injected per path. It refuses any path outside the test directory.
/// </summary>
internal sealed class TestFileSystem(string testRoot) : IFileOperationFileSystem
{
    private readonly WindowsFileOperationFileSystem _inner = new();
    private readonly string _root = Path.GetFullPath(testRoot);

    public string Root => _root;
    private int _recycles;
    private int _recycleCalls;

    /// <summary>Where "recycled" files go (inside the test directory).</summary>
    public string RecycleBin { get; } = Path.Combine(testRoot, "$simulated-recycle-bin");

    public bool RecycleAvailable { get; set; } = true;

    public bool DeclineRecycle { get; set; }

    /// <summary>RA-06: the file is deleted permanently and the call reports <see cref="RecycleResult.NotFoundInRecycleBin"/> (the post-check's finding).</summary>
    public bool DeleteInsteadOfRecycle { get; set; }

    public int Recycles => Volatile.Read(ref _recycles);

    /// <summary>Every call that reached the (simulated) shell, whatever it reported.</summary>
    public int RecycleCalls => Volatile.Read(ref _recycleCalls);

    /// <summary>Paths "recycled", in order.</summary>
    public List<string> Recycled { get; } = [];

    public Func<string, Exception?>? OnOpenSource { get; set; }

    public Func<string, Exception?>? OnMove { get; set; }

    public Func<string, Exception?>? OnRecycle { get; set; }

    /// <summary>Wraps the staging stream (inject disk-full or corrupted writes).</summary>
    public Func<string, Stream, Stream>? WrapStaging { get; set; }

    /// <summary>Check #2 round 2: behave like a FAT/exFAT volume, where no file ids are reported (CHECK2-025).</summary>
    public bool NoFileIds { get; set; }

    public FileFacts Probe(string path) => NoFileIds ? _inner.Probe(path) with { FileId = null } : _inner.Probe(path);

    /// <summary>Free bytes reported for every volume (simulates a nearly full drive without filling one).</summary>
    public long? FreeBytes { get; set; }

    public VolumeFacts? GetVolume(string path) =>
        _inner.GetVolume(path) is { } v && FreeBytes is { } free ? v with { FreeBytes = free } : _inner.GetVolume(path);

    public bool CanRecycle(string path) => RecycleAvailable && Inside(path);

    public Stream OpenSource(string path)
    {
        Guard(path);
        return OnOpenSource?.Invoke(path) is { } ex ? throw ex : _inner.OpenSource(path);
    }

    public Stream CreateStaging(string path, long size)
    {
        Guard(path);
        var stream = _inner.CreateStaging(path, size);
        return WrapStaging is null ? stream : WrapStaging(path, stream);
    }

    public void MoveNoReplace(string source, string destination, string? expectedFileId)
    {
        Guard(source);
        Guard(destination);
        if (OnMove?.Invoke(source) is { } ex)
        {
            throw ex;
        }

        _inner.MoveNoReplace(source, destination, expectedFileId);
    }

    public RecycleResult Recycle(string path)
    {
        Guard(path);
        if (OnRecycle?.Invoke(path) is { } ex)
        {
            throw ex;
        }

        if (!CanRecycle(path))
        {
            return RecycleResult.Unavailable;
        }

        Interlocked.Increment(ref _recycleCalls);
        if (DeclineRecycle)
        {
            return RecycleResult.Declined;
        }

        if (DeleteInsteadOfRecycle)
        {
            // What a Windows setting ArchiveX could not see does: the shell reports success, the file is gone, the Recycle Bin has nothing.
            File.Delete(path);
            return RecycleResult.NotFoundInRecycleBin;
        }

        Directory.CreateDirectory(RecycleBin);
        File.Move(path, Path.Combine(RecycleBin, $"{Guid.NewGuid():N}-{Path.GetFileName(path)}"));
        lock (Recycled)
        {
            Recycled.Add(path);
        }

        Interlocked.Increment(ref _recycles);
        return RecycleResult.Recycled;
    }

    public bool DeleteOwnFile(string path, string? expectedFileId)
    {
        Guard(path);
        return _inner.DeleteOwnFile(path, expectedFileId);
    }

    /// <summary>Further roots that lead into the test directory (a <c>subst</c> drive or loopback share a test created). Nothing else.</summary>
    public List<string> ExtraRoots { get; } = [];

    private bool Inside(string path)
    {
        var full = Path.GetFullPath(path);
        if (full.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        lock (ExtraRoots)
        {
            return ExtraRoots.Any(r => full.StartsWith(r.EndsWith(Path.DirectorySeparatorChar) ? r : r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        }
    }

    private void Guard(string path)
    {
        if (!Inside(path))
        {
            throw new InvalidOperationException($"Test file system refuses '{path}' outside the test directory.");
        }
    }
}

/// <summary>A stream that fails with a disk-full error after a number of bytes, or flips one byte (a bad write).</summary>
internal sealed class FaultStream(Stream inner, long failAfter = long.MaxValue, long corruptAt = -1) : Stream
{
    private long _written;

    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => inner.Length;

    public override long Position { get => inner.Position; set => throw new NotSupportedException(); }

    public override void Flush() => inner.Flush();

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => inner.SetLength(value);

    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_written + buffer.Length > failAfter)
        {
            throw new IOException("There is not enough space on the disk. (injected)", unchecked((int)0x80070070));
        }

        if (corruptAt >= _written && corruptAt < _written + buffer.Length)
        {
            var copy = buffer.ToArray();
            copy[corruptAt - _written] ^= 0xFF;
            buffer = copy;
        }

        await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        _written += buffer.Length;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }
}

/// <summary>A library with two registered folders (A, B) and an unregistered folder (Outside), all inside one test directory.</summary>
internal sealed class FileOperationSetup : IDisposable
{
    private readonly List<string> _hookLog = [];

    private FileOperationSetup(TestLibrary library, TestFileSystem fs)
    {
        Library = library;
        Fs = fs;
    }

    public TestLibrary Library { get; private set; }

    public TestFileSystem Fs { get; }

    public string A => Library.Directory.Combine("A");

    public string B => Library.Directory.Combine("B");

    public string Outside => Library.Directory.Combine("Outside");

    public Source SourceA { get; private set; } = null!;

    public Source SourceB { get; private set; } = null!;

    public FileOperationOptions Options { get; private set; } = new();

    /// <summary>Called at each executor hook point (operation, row, point); throw to simulate a crash.</summary>
    public Action<Guid, int, string>? Hook { get; set; }

    public IReadOnlyList<string> HookLog => _hookLog;

    public IFileOperationService Service => Library.Get<IFileOperationService>();

    public IFileOperationStore Store => Library.Get<IFileOperationStore>();

    public FileOperationExecutor Executor => Library.Get<FileOperationExecutor>();

    public ISourceService Sources => Library.Get<ISourceService>();

    public static async Task<FileOperationSetup> CreateAsync(FileOperationOptions? options = null, TestDirectory? directory = null)
    {
        directory ??= new TestDirectory();
        var fs = new TestFileSystem(directory.Path);
        FileOperationSetup? setup = null;
        var library = await TestLibrary.CreateAsync(directory, s => Configure(s, fs, options ?? new FileOperationOptions(), () => setup));
        setup = new FileOperationSetup(library, fs) { Options = options ?? new FileOperationOptions() };
        Directory.CreateDirectory(setup.A);
        Directory.CreateDirectory(setup.B);
        Directory.CreateDirectory(setup.Outside);
        setup.SourceA = await setup.Sources.RegisterAsync(setup.A, "A", TestContext.Current.CancellationToken);
        setup.SourceB = await setup.Sources.RegisterAsync(setup.B, "B", TestContext.Current.CancellationToken);
        return setup;
    }

    /// <summary>Opens a library another process created in <paramref name="directory"/> (sources A and B already registered).</summary>
    public static async Task<FileOperationSetup> OpenAsync(TestDirectory directory, FileOperationOptions? options = null)
    {
        var fs = new TestFileSystem(directory.Path);
        FileOperationSetup? setup = null;
        var library = await TestLibrary.CreateAsync(directory, s => Configure(s, fs, options ?? new FileOperationOptions(), () => setup));
        setup = new FileOperationSetup(library, fs) { Options = options ?? new FileOperationOptions() };
        var sources = await setup.Sources.ListSourcesAsync(TestContext.Current.CancellationToken);
        setup.SourceA = sources.Single(x => x.DisplayName == "A");
        setup.SourceB = sources.Single(x => x.DisplayName == "B");
        return setup;
    }

    private static void Configure(IServiceCollection s, TestFileSystem fs, FileOperationOptions options, Func<FileOperationSetup?> setup)
    {
        s.AddArchiveXStorage().AddArchiveXIndexing();
        s.Replace(ServiceDescriptor.Singleton<IFileOperationFileSystem>(fs));
        // ADR-165: the "system folders" of these tests are folders inside source A; only tests that create them are affected.
        var system = Path.Combine(fs.Root, "A", "system");
        s.Replace(ServiceDescriptor.Singleton(new ArchiveX.Application.Security.SystemFolders(Path.Combine(system, "Windows"),
            Path.Combine(system, "Program Files"), Path.Combine(system, "Program Files (x86)"), Path.Combine(system, "ProgramData"),
            Path.Combine(system, "Users"), Path.Combine(system, "Local"))));
        s.Replace(ServiceDescriptor.Singleton(options));
        s.Replace(ServiceDescriptor.Singleton(sp => new FileOperationExecutor(
            sp.GetRequiredService<IFileOperationStore>(), fs, sp.GetRequiredService<IContentHasher>(), options,
            NullLogger<FileOperationExecutor>.Instance, sp.GetRequiredService<ArchiveX.Application.Security.PathProtection>(), new FileOperationHooks
            {
                At = (op, seq, point) =>
                {
                    if (setup() is { } st)
                    {
                        lock (st._hookLog)
                        {
                            st._hookLog.Add($"{seq}:{point}");
                        }

                        st.Hook?.Invoke(op, seq, point);
                    }
                },
            }, sp.GetService<Application.Preview.IItemMetadataStore>())));
    }

    /// <summary>Closes and reopens the library on the same folder (an application restart). Hooks stay attached.</summary>
    public async Task RestartAsync()
    {
        var directory = Library.Directory;
        Library.CloseKeepingFiles();
        var options = Options;
        Library = await TestLibrary.CreateAsync(directory, s => Configure(s, Fs, options, () => this));
    }

    public async Task ScanAsync(Source source)
    {
        var result = await Library.Get<IFolderScanner>().ScanAsync(source.Id, null, TestContext.Current.CancellationToken);
        Assert.Equal(ScanOutcome.Completed, result.Outcome);
    }

    public static string Write(string path, int size, int seed)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        File.WriteAllBytes(path, data);
        return path;
    }

    public static string Hash(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    public async Task<LibraryItem> ItemAtAsync(string path) =>
        await Library.Catalog.FindByPathAsync(path, TestContext.Current.CancellationToken) ?? throw new InvalidOperationException("not catalogued: " + path);

    /// <summary>Plans, approves and runs the operation in this process (no scheduler), returning the plan and the final rows.</summary>
    public async Task<(FileOperationPlan Plan, IReadOnlyList<OperationItemRecord> Rows, OperationCounts Counts)> RunAsync(FileOperationRequest request)
    {
        var plan = await Service.PlanAsync(request, TestContext.Current.CancellationToken);
        Assert.True(await Store.ApproveAsync(plan.Id, TestContext.Current.CancellationToken));
        var counts = await Executor.RunAsync(plan.Id, null, null, TestContext.Current.CancellationToken);
        return (plan, await AllRowsAsync(plan.Id), counts);
    }

    public async Task<IReadOnlyList<OperationItemRecord>> AllRowsAsync(Guid operationId)
    {
        var rows = new List<OperationItemRecord>();
        var after = -1;
        while (true)
        {
            var page = await Store.GetItemsAsync(operationId, after, 5000, false, TestContext.Current.CancellationToken);
            if (page.Count == 0)
            {
                return rows;
            }

            rows.AddRange(page);
            after = page[^1].Seq;
        }
    }

    public async Task<IReadOnlyList<OperationTarget>> TargetsAsync(params string[] paths)
    {
        var list = new List<OperationTarget>();
        foreach (var p in paths)
        {
            list.Add(new OperationTarget((await ItemAtAsync(p)).Id));
        }

        return list;
    }

    /// <summary>Asserts no staging file of any operation remains below <paramref name="root"/>.</summary>
    public static void AssertNoStaging(string root) =>
        Assert.Empty(Directory.EnumerateFiles(root, ".axop-*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }));

    public void Dispose() => Library.Dispose();
}

internal static class OperationAssert
{
    /// <summary>The acceptance invariant: the source is intact, or a destination with the source's content exists — never neither.</summary>
    public static void SourceOrVerifiedDestination(string source, string destination, string originalHash, TestFileSystem fs)
    {
        var sourceOk = File.Exists(source) && FileOperationSetup.Hash(source) == originalHash;
        var destOk = File.Exists(destination) && FileOperationSetup.Hash(destination) == originalHash;
        Assert.True(sourceOk || destOk, $"Neither the source nor a verified destination exists (recycled: {fs.Recycles}).");
        if (!sourceOk)
        {
            Assert.True(destOk);
        }
    }

    public static void Outcome(OperationItemRecord row, OperationItemOutcome outcome, OperationIssue issue = OperationIssue.None)
    {
        Assert.True(row.Outcome == outcome && row.OutcomeIssue == issue,
            $"Row {row.Seq} ({row.DisplayName}): expected {outcome}/{issue}, got {row.Outcome}/{row.OutcomeIssue} at step {row.Step}: {row.Detail}");
    }
}
