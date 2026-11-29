using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using ArchiveX.Application.Preview;
using ArchiveX.Domain.Library;
using ArchiveX.Preview.Isolation;
using ArchiveX.Preview.Tests.Fixtures;
using ArchiveX.Tests.Support;

namespace ArchiveX.Preview.Tests.Isolation;

/// <summary>
/// Phase 13.1: real worker processes (the fault-injection host, started exactly like the production worker) that crash, hang,
/// break the protocol or try to escape. Restrictions are checked with Windows APIs from outside the worker.
/// </summary>
public class WorkerContainmentTests
{
    private const ushort Crash = 0x7F01, Hang = 0x7F02, Garbage = 0x7F03, Oversize = 0x7F04, WrongId = 0x7F05, BadVersion = 0x7F06,
        TruncateAndExit = 0x7F07, AllocateMemory = 0x7F08, SpawnChild = 0x7F09, Report = 0x7F0A, BadImage = 0x7F0B, Slow = 0x7F0C,
        ExitMidResponse = 0x7F0D, WriteFile = 0x7F0E, ManyImages = 0x7F0F, BigJson = 0x7F10, Echo = 0x7F11;

    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(20);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static MediaWorkerOptions HostOptions => new()
    {
        ExecutablePath = Path.Combine(AppContext.BaseDirectory, "ArchiveX.MediaWorker.TestHost.exe"),
        MaxWorkers = 2,
        StartTimeout = TimeSpan.FromSeconds(15),
        DeadlineGrace = TimeSpan.FromMilliseconds(300),
        CancelGrace = TimeSpan.FromMilliseconds(300),
        BreakerThreshold = 100,
    };

    private static async Task<int> EchoAsync(MediaWorkerPool pool)
    {
        var response = await pool.ExecuteRawAsync(Echo, [], Generous, Ct);
        return JsonDocument.Parse(response.Json).RootElement.GetProperty("pid").GetInt32();
    }

    private static async Task<JsonElement> RawJsonAsync(MediaWorkerPool pool, ushort op, byte[] payload) =>
        JsonDocument.Parse((await pool.ExecuteRawAsync(op, payload, Generous, Ct)).Json).RootElement.Clone();

    [Fact]
    public async Task The_worker_runs_at_low_integrity_in_a_job_and_the_restrictions_are_real()
    {
        using var dir = new TestDirectory();
        using var pool = new MediaWorkerPool(HostOptions);

        var pid = await EchoAsync(pool);

        Assert.Equal(WorkerOs.LowIntegrityRid, WorkerOs.IntegrityRid(pid));
        Assert.True(WorkerOs.InAnyJob(pid));
        var restrictions = pool.Statistics.Restrictions!;
        Assert.True(restrictions.LowIntegrity && restrictions.ChildProcessesBlocked && restrictions.InJob && restrictions.MitigationsApplied, restrictions.ToString());

        // Child processes: Windows refuses to create them.
        var spawn = (await RawJsonAsync(pool, SpawnChild, [])).GetProperty("result").GetString();
        Assert.StartsWith("blocked", spawn, StringComparison.Ordinal);
        Assert.Empty(WorkerOs.ChildrenOf(pid));

        // Writing into a normal (medium integrity) user folder is refused to a low-integrity process.
        var target = dir.Combine("worker-wrote-this.txt");
        var write = (await RawJsonAsync(pool, WriteFile, Encoding.UTF8.GetBytes(target))).GetProperty("result").GetString();
        Assert.StartsWith("denied", write, StringComparison.Ordinal);
        Assert.False(File.Exists(target));

        // Minimal environment: none of ArchiveX's own variables, diagnostics off, no console window.
        var report = await RawJsonAsync(pool, Report, []);
        Assert.True(report.GetProperty("inJob").GetBoolean());
        Assert.Equal("0", report.GetProperty("diagnostics").GetString());
        Assert.False(report.GetProperty("console").GetBoolean());
        var environment = report.GetProperty("environment").EnumerateArray().Select(e => e.GetString()!).ToArray();
        Assert.DoesNotContain(environment, e => e.StartsWith("ARCHIVEX", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(environment, e => e.Equals("USERNAME", StringComparison.OrdinalIgnoreCase));
        Assert.True(environment.Length <= 20, string.Join(",", environment));
    }

    [Fact]
    public async Task Without_low_integrity_the_worker_runs_at_the_users_level_and_says_so()
    {
        using var pool = new MediaWorkerPool(HostOptions with { LowIntegrity = false });

        var pid = await EchoAsync(pool);

        Assert.NotEqual(WorkerOs.LowIntegrityRid, WorkerOs.IntegrityRid(pid));
        Assert.False(pool.Statistics.Restrictions!.LowIntegrity);
        Assert.True(WorkerOs.InAnyJob(pid));
    }

    [Fact]
    public async Task A_crashing_worker_fails_only_its_request_and_the_next_request_gets_a_fresh_worker()
    {
        using var pool = new MediaWorkerPool(HostOptions);
        var first = await EchoAsync(pool);

        var ex = await Assert.ThrowsAsync<PreviewException>(() => pool.ExecuteRawAsync(Crash, [], Generous, Ct));

        Assert.Equal(PreviewFailure.Corrupt, ex.Reason);
        Assert.IsType<WorkerCrashedException>(ex.InnerException);
        Assert.True(await WorkerOs.ExitsWithinAsync(first, TimeSpan.FromSeconds(10)));
        var second = await EchoAsync(pool);
        Assert.NotEqual(first, second);
        Assert.Equal(1, pool.Statistics.Crashed);
    }

    [Fact]
    public async Task A_hanging_worker_is_ended_at_its_deadline()
    {
        using var pool = new MediaWorkerPool(HostOptions);
        var pid = await EchoAsync(pool);
        var started = DateTime.UtcNow;

        var ex = await Assert.ThrowsAsync<PreviewException>(() => pool.ExecuteRawAsync(Hang, [], TimeSpan.FromMilliseconds(700), Ct));

        Assert.Equal(PreviewFailure.TimedOut, ex.Reason);
        Assert.InRange(DateTime.UtcNow - started, TimeSpan.FromMilliseconds(900), TimeSpan.FromSeconds(8));
        Assert.True(await WorkerOs.ExitsWithinAsync(pid, TimeSpan.FromSeconds(5)), "the hung worker must be terminated");
        Assert.NotEqual(pid, await EchoAsync(pool));
    }

    [Theory]
    [InlineData(Garbage)]
    [InlineData(Oversize)]
    [InlineData(WrongId)]
    [InlineData(BadVersion)]
    [InlineData(TruncateAndExit)]
    [InlineData(ExitMidResponse)]
    [InlineData(BadImage)]
    [InlineData(ManyImages)]
    [InlineData(BigJson)]
    public async Task A_protocol_violation_ends_the_worker_and_fails_the_request(ushort violation)
    {
        using var pool = new MediaWorkerPool(HostOptions);
        var pid = await EchoAsync(pool);

        var ex = await Assert.ThrowsAsync<PreviewException>(() => pool.ExecuteRawAsync(violation, [], Generous, Ct));

        Assert.Equal(PreviewFailure.Corrupt, ex.Reason);
        Assert.True(ex.InnerException is WorkerProtocolException or WorkerCrashedException, ex.InnerException?.GetType().Name);
        Assert.True(await WorkerOs.ExitsWithinAsync(pid, TimeSpan.FromSeconds(5)), "a worker that broke the protocol is never reused");
        Assert.NotEqual(pid, await EchoAsync(pool));
    }

    [Fact]
    public async Task The_memory_limit_stops_a_worker_that_allocates_too_much()
    {
        using var pool = new MediaWorkerPool(HostOptions with { ProcessMemoryLimit = 256L * 1024 * 1024 });
        var payload = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(payload, 1024); // 1 GiB, four times the limit

        var ex = await Assert.ThrowsAsync<PreviewException>(() => pool.ExecuteRawAsync(AllocateMemory, payload, Generous, Ct));

        Assert.Equal(PreviewFailure.Corrupt, ex.Reason); // the worker died (out of memory), ArchiveX did not
        BinaryPrimitives.WriteInt32LittleEndian(payload, 16);
        Assert.Equal(16, (await RawJsonAsync(pool, AllocateMemory, payload)).GetProperty("allocated").GetInt32());
    }

    [Fact]
    public async Task Cancelling_returns_at_once_and_a_worker_that_keeps_going_is_ended_after_the_grace_period()
    {
        using var pool = new MediaWorkerPool(HostOptions);
        var pid = await EchoAsync(pool);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var payload = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(payload, 30_000);
        var started = DateTime.UtcNow;
        cts.CancelAfter(200);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pool.ExecuteRawAsync(Slow, payload, Generous, cts.Token));

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(3));
        Assert.True(await WorkerOs.ExitsWithinAsync(pid, TimeSpan.FromSeconds(5)), "the busy worker is ended after the cancel grace");
        Assert.NotEqual(pid, await EchoAsync(pool));
    }

    [Fact]
    public async Task A_short_slow_request_finishes_and_its_worker_is_reused()
    {
        using var pool = new MediaWorkerPool(HostOptions with { MaxWorkers = 1 });
        var pid = await EchoAsync(pool);
        var payload = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(payload, 100);

        Assert.True((await RawJsonAsync(pool, Slow, payload)).GetProperty("slow").GetBoolean());

        Assert.Equal(pid, await EchoAsync(pool));
        Assert.Equal(1, pool.Statistics.Started);
    }

    [Fact]
    public async Task Repeated_failures_pause_decoding_instead_of_restarting_workers_in_a_loop()
    {
        using var pool = new MediaWorkerPool(HostOptions with { BreakerThreshold = 3, BreakerCooldown = TimeSpan.FromSeconds(1) });
        for (var i = 0; i < 3; i++)
        {
            await Assert.ThrowsAsync<PreviewException>(() => pool.ExecuteRawAsync(Crash, [], Generous, Ct));
        }

        var started = pool.Statistics.Started;
        var paused = await Assert.ThrowsAsync<PreviewException>(() => pool.ExecuteRawAsync(Echo, [], Generous, Ct));

        Assert.Equal(PreviewFailure.NotSupported, paused.Reason);
        var unavailable = Assert.IsType<MediaDecoderUnavailableException>(paused.InnerException);
        // Round 4 (RA-05): it says how long the pause lasts, so a job can wait until a retry can help.
        Assert.NotNull(unavailable.RetryAfter);
        Assert.InRange(unavailable.RetryAfter.Value, TimeSpan.FromTicks(1), TimeSpan.FromSeconds(1));
        Assert.True(pool.Statistics.BreakerOpen);
        Assert.Equal(started, pool.Statistics.Started); // no worker was started while paused
        await Task.Delay(1200, Ct);
        await EchoAsync(pool);
        Assert.False(pool.Statistics.BreakerOpen);
    }

    [Fact]
    public async Task Disposing_the_pool_ends_every_worker()
    {
        var pool = new MediaWorkerPool(HostOptions);
        var a = pool.ExecuteRawAsync(Echo, [], Generous, Ct);
        var b = pool.ExecuteRawAsync(Echo, [], Generous, Ct);
        await Task.WhenAll(a, b);
        var pids = pool.WorkerProcessIds;
        Assert.NotEmpty(pids);

        pool.Dispose();

        foreach (var pid in pids)
        {
            Assert.True(await WorkerOs.ExitsWithinAsync(pid, TimeSpan.FromSeconds(5)), $"worker {pid} must exit with the pool");
        }

        await Assert.ThrowsAsync<ObjectDisposedException>(() => pool.ExecuteRawAsync(Echo, [], Generous, Ct));
    }

    [Fact]
    public async Task Concurrent_requests_never_use_more_workers_than_allowed()
    {
        using var pool = new MediaWorkerPool(HostOptions with { MaxWorkers = 2 });
        var payload = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(payload, 150);

        var answers = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => pool.ExecuteRawAsync(Slow, payload, Generous, Ct)));

        Assert.All(answers, a => Assert.Contains("slow", a.Json, StringComparison.Ordinal));
        Assert.InRange(pool.Statistics.Started, 1, 2);
    }

    [Fact]
    public async Task An_unknown_operation_is_refused_by_the_worker_which_stays_usable()
    {
        using var pool = new MediaWorkerPool(HostOptions);
        var pid = await EchoAsync(pool);

        var ex = await Assert.ThrowsAsync<PreviewException>(() => pool.ExecuteRawAsync(0x1234, [], Generous, Ct));

        Assert.Equal(PreviewFailure.NotSupported, ex.Reason);
        Assert.Equal(pid, await EchoAsync(pool));
    }

    [Fact]
    public async Task A_missing_worker_executable_fails_as_not_available_and_never_decodes_in_process()
    {
        using var dir = new TestDirectory();
        var source = TestSources.For(Synthetic.Write(dir.Combine("a.png"), await Synthetic.PngAsync(40, 30)), StorageKind.Referenced);
        var type = await TestSources.TypeOfAsync(source);
        using var pool = new MediaWorkerPool(HostOptions with { ExecutablePath = dir.Combine("missing.exe") });
        var provider = new IsolatedImageProvider(pool, PreviewLimits.Default);
        var analyzer = new IsolatedMediaAnalyzer(pool, PreviewLimits.Default);

        var ex = await Assert.ThrowsAsync<PreviewException>(() => provider.CreateThumbnailAsync(source, type, 32, Ct));

        Assert.Equal(PreviewFailure.NotSupported, ex.Reason);
        await Assert.ThrowsAsync<MediaDecoderUnavailableException>(() => analyzer.AnalyzeAsync(source, type, Ct));
    }

    // Check #2 final re-audit (RA-05): a worker process that ends before its handshake never saw the file. Analysis must report the
    // decoder as unavailable (the job defers), never record the file as damaged (cached for good, never tried again).
    [Fact]
    public async Task A_worker_that_dies_during_start_up_is_unavailable_not_a_damaged_file()
    {
        using var dir = new TestDirectory();
        var source = TestSources.For(Synthetic.Write(dir.Combine("a.png"), await Synthetic.PngAsync(40, 30)), StorageKind.Referenced);
        var type = await TestSources.TypeOfAsync(source);
        // where.exe rejects the worker's command-line switch and exits at once without a handshake: a start-up death.
        var exits = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "where.exe");
        Assert.True(File.Exists(exits));
        using var pool = new MediaWorkerPool(HostOptions with { ExecutablePath = exits, LowIntegrity = false });
        var analyzer = new IsolatedMediaAnalyzer(pool, PreviewLimits.Default);
        var provider = new IsolatedImageProvider(pool, PreviewLimits.Default);

        await Assert.ThrowsAsync<MediaDecoderUnavailableException>(() => analyzer.AnalyzeAsync(source, type, Ct));
        var thumb = await Assert.ThrowsAsync<PreviewException>(() => provider.CreateThumbnailAsync(source, type, 32, Ct));
        Assert.IsType<MediaDecoderUnavailableException>(thumb.InnerException); // thumbnails treat it as transient too (CHECK2-011)
    }

    [Fact]
    public async Task A_decoder_crash_during_analysis_is_recorded_as_damaged_for_that_file_only()
    {
        using var dir = new TestDirectory();
        var png = await Synthetic.PngAsync(40, 30);
        var bad = TestSources.For(Synthetic.Write(dir.Combine("crash-me.png"), png), StorageKind.Referenced);
        var good = TestSources.For(Synthetic.Write(dir.Combine("fine.png"), png), StorageKind.Referenced);
        using var pool = new MediaWorkerPool(HostOptions with { MaxWorkers = 1 });
        var analyzer = new IsolatedMediaAnalyzer(pool, PreviewLimits.Default);

        var crashed = await analyzer.AnalyzeAsync(bad, await TestSources.TypeOfAsync(bad), Ct);
        var fine = await analyzer.AnalyzeAsync(good, await TestSources.TypeOfAsync(good), Ct);

        Assert.Equal(Domain.Media.MediaAnalysisState.Damaged, crashed.State);
        Assert.Equal("decoder-crashed", crashed.Detail);
        Assert.Equal(Domain.Media.MediaAnalysisState.Analyzed, fine.State);
        Assert.Equal((40, 30), (fine.Width, fine.Height));
    }

    [Fact]
    public async Task A_decoder_that_hangs_on_a_thumbnail_is_ended_and_the_thumbnail_times_out()
    {
        using var dir = new TestDirectory();
        var source = TestSources.For(Synthetic.Write(dir.Combine("hang-me.png"), await Synthetic.PngAsync(40, 30)), StorageKind.Referenced);
        var type = await TestSources.TypeOfAsync(source);
        using var pool = new MediaWorkerPool(HostOptions);
        var provider = new IsolatedImageProvider(pool, PreviewLimits.Default with { ThumbnailTimeout = TimeSpan.FromMilliseconds(500) });

        var ex = await Assert.ThrowsAsync<PreviewException>(() => provider.CreateThumbnailAsync(source, type, 32, Ct));

        Assert.Equal(PreviewFailure.TimedOut, ex.Reason);
        Assert.Equal(1, pool.Statistics.TimedOut);
        Assert.Equal(0, pool.Statistics.Running);
    }
    /// <summary>Check #2 (CHECK2-012): a worker that cannot be lowered is not started at the user's level; the request fails transiently.</summary>
    [Fact]
    public async Task A_worker_that_cannot_get_low_integrity_is_not_started()
    {
        using var pool = new MediaWorkerPool(HostOptions);
        WorkerProcess.SimulateLowIntegrityFailure = true;
        try
        {
            var error = await Assert.ThrowsAnyAsync<Exception>(() => pool.ExecuteRawAsync(Echo, [], Generous, Ct));
            Assert.True(error is System.ComponentModel.Win32Exception || error.InnerException is System.ComponentModel.Win32Exception, error.ToString());
            Assert.Equal(0, pool.Statistics.Started);
            Assert.Null(pool.Statistics.Restrictions);
        }
        finally
        {
            WorkerProcess.SimulateLowIntegrityFailure = false;
        }

        Assert.True(WorkerOs.LowIntegrityRid == WorkerOs.IntegrityRid(await EchoAsync(pool))); // and it works again once possible
    }

    /// <summary>Check #2 (CHECK2-028): a pool disposed while a worker starts never leaves that worker running.</summary>
    [Fact]
    public async Task A_pool_disposed_during_a_start_leaves_no_worker_behind()
    {
        var pool = new MediaWorkerPool(HostOptions);
        var request = pool.ExecuteRawAsync(Echo, [], Generous, Ct);
        pool.Dispose();
        try
        {
            await request;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or PreviewException or IOException or System.ComponentModel.Win32Exception)
        {
        }

        await Assert.ThrowsAsync<ObjectDisposedException>(() => pool.ExecuteRawAsync(Echo, [], Generous, Ct));
        Assert.Equal(0, pool.Statistics.Running);
    }
}
