using System.Diagnostics;
using ArchiveX.Application.FileOperations;
using ArchiveX.Domain.FileOperations;
using ArchiveX.Integration.Tests.FileOperations;

namespace ArchiveX.Integration.Tests.Performance;

/// <summary>
/// Phase 19 measurements (PERFORMANCE §24). Run with ARCHIVEX_BENCH=1. Synthetic files in the test directory only; the largest file is
/// 512 MiB (about 1.5 GiB of temporary disk at the peak, removed afterwards). Numbers are from this machine and its file cache state:
/// the source file was just written, so its first read may come from the cache — the verification re-read of the copy is the cold part.
/// </summary>
public class FileOperationBenchmarks
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void Report(string text) => TestContext.Current.TestOutputHelper?.WriteLine("BENCH " + text);

    [Fact]
    public async Task File_operation_throughput()
    {
        Bench.SkipUnlessEnabled();
        using var s = await FileOperationSetup.CreateAsync(new FileOperationOptions { ForceCrossVolume = true });

        // One large file: copy with verification, then a (forced) cross-volume move of it.
        const int Size = 512 * 1024 * 1024;
        var large = Path.Combine(s.A, "büyük.bin");
        await using (var stream = File.Create(large))
        {
            var block = new byte[4 * 1024 * 1024];
            new Random(5).NextBytes(block);
            for (var written = 0; written < Size; written += block.Length)
            {
                await stream.WriteAsync(block, Ct);
            }
        }

        await s.ScanAsync(s.SourceA);
        var clock = Stopwatch.StartNew();
        var (_, rows, _) = await s.RunAsync(new FileOperationRequest(FileOperationKind.Copy, await s.TargetsAsync(large)) { Destination = s.Outside });
        var copy = clock.Elapsed;
        Assert.Equal(OperationItemOutcome.Succeeded, rows[0].Outcome);
        File.Delete(Path.Combine(s.Outside, "büyük.bin"));
        clock.Restart();
        (_, rows, _) = await s.RunAsync(new FileOperationRequest(FileOperationKind.Move, await s.TargetsAsync(large)) { Destination = s.B });
        var move = clock.Elapsed;
        Assert.Equal(OperationItemOutcome.Succeeded, rows[0].Outcome);
        Report($"512 MiB copy+verify {copy.TotalSeconds:F1} s ({Size / 1048576.0 / copy.TotalSeconds:F0} MiB/s of source), cross-volume move (copy, verify, recycle, catalog) {move.TotalSeconds:F1} s ({Size / 1048576.0 / move.TotalSeconds:F0} MiB/s)");
        File.Delete(Path.Combine(s.B, "büyük.bin"));

        // 2,000 small files (4 KiB): copy, then same-volume moves.
        var small = new List<string>();
        for (var i = 0; i < 2000; i++)
        {
            small.Add(FileOperationSetup.Write(Path.Combine(s.A, "küçük", $"f{i:D4}.bin"), 4096, i));
        }

        await s.ScanAsync(s.SourceA);
        var targets = await s.TargetsAsync([.. small]);
        clock.Restart();
        var plan = await s.Service.PlanAsync(new FileOperationRequest(FileOperationKind.Copy, targets) { Destination = s.Outside }, Ct);
        var planTime = clock.Elapsed;
        await s.Store.ApproveAsync(plan.Id, Ct);
        clock.Restart();
        var counts = await s.Executor.RunAsync(plan.Id, null, null, Ct);
        var copyTime = clock.Elapsed;
        Assert.True(counts.IsCompleteSuccess);
        Report($"2,000 x 4 KiB copy: plan {planTime.TotalMilliseconds:F0} ms, run {copyTime.TotalSeconds:F1} s ({copyTime.TotalMilliseconds / 2000:F1} ms per file)");

        using var renames = await FileOperationSetup.CreateAsync();
        var names = new List<string>();
        for (var i = 0; i < 2000; i++)
        {
            names.Add(FileOperationSetup.Write(Path.Combine(renames.A, $"f{i:D4}.bin"), 4096, i));
        }

        await renames.ScanAsync(renames.SourceA);
        var renameTargets = await renames.TargetsAsync([.. names]);
        var renamePlan = await renames.Service.PlanAsync(new FileOperationRequest(FileOperationKind.Move, renameTargets) { Destination = renames.B }, Ct);
        await renames.Store.ApproveAsync(renamePlan.Id, Ct);
        clock.Restart();
        Assert.True((await renames.Executor.RunAsync(renamePlan.Id, null, null, Ct)).IsCompleteSuccess);
        var renameTime = clock.Elapsed;
        Report($"2,000 same-volume moves: run {renameTime.TotalSeconds:F1} s ({renameTime.TotalMilliseconds / 2000:F1} ms per file, catalog and search updated)");
    }
}
