using System.Collections.Concurrent;
using ArchiveX.Application.Preview;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32.SafeHandles;

namespace ArchiveX.Preview.Isolation;

/// <summary>Where and how decoder workers run (Phase 13.1). Tests may point <see cref="ExecutablePath"/> at a fault-injection host.</summary>
public sealed record MediaWorkerOptions
{
    public const string ExecutableName = "ArchiveX.MediaWorker.exe";

    /// <summary>The worker executable; by default next to ArchiveX's own binaries.</summary>
    public string ExecutablePath { get; init; } = Path.Combine(AppContext.BaseDirectory, ExecutableName);

    /// <summary>Workers running at the same time (each handles one request at a time).</summary>
    public int MaxWorkers { get; init; } = Math.Clamp(Environment.ProcessorCount / 4, 2, 4);

    /// <summary>Committed memory one worker may use; above it allocations fail inside the worker (job object limit).</summary>
    public long ProcessMemoryLimit { get; init; } = 1536L * 1024 * 1024;

    /// <summary>Run workers at Low integrity when Windows allows it (falls back to the user's integrity otherwise, recorded).</summary>
    public bool LowIntegrity { get; init; } = true;

    public TimeSpan StartTimeout { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>Added to every operation's own time limit before the worker is ended.</summary>
    public TimeSpan DeadlineGrace { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>After the caller cancels, the worker may finish for this long before it is ended.</summary>
    public TimeSpan CancelGrace { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Idle workers are closed after this time.</summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>This many worker crashes, timeouts or failed starts within <see cref="BreakerWindow"/> pause decoding.</summary>
    public int BreakerThreshold { get; init; } = 6;

    public TimeSpan BreakerWindow { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>How long decoding stays paused once the breaker opened (requests fail fast as "not available").</summary>
    public TimeSpan BreakerCooldown { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>Counters for tests, benchmarks and diagnostics (no file information).</summary>
public sealed record MediaWorkerStatistics(long Started, long Crashed, long TimedOut, long ProtocolErrors, long Requests, int Running, bool BreakerOpen,
    WorkerRestrictions? Restrictions, long PeakWorkerMemoryBytes);

/// <summary>
/// Runs decode requests in a bounded pool of worker processes (Phase 13.1, docs/MEDIA_WORKER.md). A request is a file handle (opened
/// by ArchiveX without following links, then duplicated into the worker) plus an operation from a closed set; the answer is
/// validated before anything is returned. Failures never escape as crashes: a worker that dies, hangs past its deadline or breaks
/// the protocol is ended and the request fails as a <see cref="PreviewException"/>; the next request starts a fresh worker. Too many
/// failures in a short time pause decoding for a while instead of restarting workers in a loop. The pool never falls back to
/// decoding inside ArchiveX.
/// </summary>
public sealed class MediaWorkerPool : IDisposable
{
    private readonly MediaWorkerOptions _options;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _slots;
    private readonly ConcurrentStack<WorkerProcess> _idle = new();
    private readonly ConcurrentQueue<DateTime> _failures = new();
    private readonly Lock _gate = new();
    private readonly Timer _trim;
    private WorkerJob? _job;
    private DateTime _breakerUntil = DateTime.MinValue;
    private long _started, _crashed, _timedOut, _protocol, _requests;
    private int _running;
    private WorkerRestrictions? _restrictions;
    private bool _disposed;

    public MediaWorkerPool(MediaWorkerOptions options, ILogger<MediaWorkerPool>? logger = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _slots = new SemaphoreSlim(_options.MaxWorkers, _options.MaxWorkers);
        _trim = new Timer(_ => TrimIdle(), null, _options.IdleTimeout, _options.IdleTimeout);
    }

    public MediaWorkerStatistics Statistics => new(Interlocked.Read(ref _started), Interlocked.Read(ref _crashed), Interlocked.Read(ref _timedOut),
        Interlocked.Read(ref _protocol), Interlocked.Read(ref _requests), Volatile.Read(ref _running), DateTime.UtcNow < _breakerUntil, _restrictions,
        PeakWorkerMemory());

    /// <summary>
    /// How long a caller that found the decoder unavailable should wait before trying again (RA-05): the rest of the breaker's
    /// cool-down while it is open; otherwise (a worker that could not be started) one cool-down, so a retry does not meet the same state.
    /// </summary>
    public TimeSpan RetryDelay
    {
        get
        {
            var remaining = _breakerUntil - DateTime.UtcNow;
            return remaining > TimeSpan.Zero ? remaining : _options.BreakerCooldown;
        }
    }

    /// <summary>Process ids of the workers alive now (tests check them with operating-system APIs).</summary>
    public IReadOnlyList<int> WorkerProcessIds => _idle.Where(w => w.IsAlive).Select(w => w.ProcessId).ToArray();

    /// <summary>
    /// Decodes <paramref name="source"/> with <paramref name="operation"/>. The answer's pixel buffers are checked against
    /// <paramref name="maxEdge"/> and <paramref name="maxPixels"/>.
    /// </summary>
    internal async Task<WorkerResponse> ExecuteAsync(WorkerOperation operation, PreviewSource source, FileTypeInfo type, PreviewLimits limits,
        int maxEdge, long maxPixels, TimeSpan timeout, bool allowRecall, CancellationToken cancellationToken, TimeSpan? deadline = null,
        string? password = null, int pageIndex = 0, double scale = 0)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(limits);
        SafeFileHandle file;
        try
        {
            file = Application.Security.SafeFileSystem.OpenFileForReading(source.Path, allowRecall);
        }
        catch (Exception ex) when (SafeFile.IsIo(ex))
        {
            throw SafeFile.Unreadable(ex);
        }

        using (file)
        {
            var request = new WorkerRequest
            {
                Path = source.Path,
                Extension = source.Extension,
                StorageKind = (int)source.Kind,
                Length = source.Length,
                LastWriteMs = source.LastWriteUtc.ToUnixTimeMilliseconds(),
                Format = (int)type.Format,
                Category = (int)type.Category,
                MimeType = type.MimeType,
                ExtensionMismatch = type.ExtensionMismatch,
                MaxEdge = operation is WorkerOperation.ImageThumbnail or WorkerOperation.MediaThumbnail or WorkerOperation.PdfThumbnail ? maxEdge : 0,
                MaxImageFileBytes = limits.MaxImageFileBytes,
                MaxImageSourcePixels = limits.MaxImageSourcePixels,
                PreviewMaxEdge = limits.PreviewMaxEdge,
                PreviewMaxPixels = limits.PreviewMaxPixels,
                MaxAnimationBytes = limits.MaxAnimationBytes,
                MaxAnimationFrames = limits.MaxAnimationFrames,
                LargeThumbnailEdge = limits.LargeThumbnailEdge,
                OperationTimeoutMs = (int)Math.Clamp(timeout.TotalMilliseconds, 1, 600_000),
                ThumbnailTimeoutMs = (int)Math.Clamp(limits.ThumbnailTimeout.TotalMilliseconds, 1, 600_000),
                Password = password ?? string.Empty,
                PageIndex = pageIndex,
                Scale = scale,
            };
            return await RunAsync((ushort)operation, worker => WorkerProtocol.EncodeRequest(request with { Handle = worker.ShareFile(file) }),
                payload => WorkerProtocol.DecodeResponse(payload, maxEdge, maxPixels), deadline ?? timeout, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Sends a raw operation (fault-injection tests use operations the production worker does not know).</summary>
    internal Task<WorkerResponse> ExecuteRawAsync(ushort operation, byte[] payload, TimeSpan timeout, CancellationToken cancellationToken) =>
        RunAsync(operation, _ => payload, p => WorkerProtocol.DecodeResponse(p, 16_384, WorkerProtocol.MaxAnimationPixels), timeout, cancellationToken);

    private async Task<WorkerResponse> RunAsync(ushort operation, Func<WorkerProcess, byte[]> encode, Func<byte[], WorkerResponse> decode, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (DateTime.UtcNow < _breakerUntil)
        {
            throw new PreviewException(PreviewFailure.NotSupported, "Decoding is paused for a moment after repeated decoder failures.",
                new MediaDecoderUnavailableException("The decoder breaker is open.") { RetryAfter = RetryDelay });
        }

        await _slots.WaitAsync(cancellationToken).ConfigureAwait(false);
        WorkerProcess? worker = null;
        var keep = false;
        var slotHeld = true;
        try
        {
            try
            {
                worker = await AcquireAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is WorkerCrashedException or WorkerProtocolException or TimeoutException)
            {
                // Check #2 final re-audit (RA-05): a worker that dies, hangs or answers wrongly before its handshake has not seen the
                // file at all. That says nothing about the file: it is "the decoder is unavailable now", never "this file is damaged"
                // (which would be cached for good and never tried again).
                Interlocked.Increment(ref _crashed);
                Failure("could not start");
                throw new PreviewException(PreviewFailure.NotSupported, "The decoder process could not be started.",
                    new MediaDecoderUnavailableException("The decoder worker did not start: " + ex.Message, ex) { RetryAfter = RetryDelay });
            }

            Interlocked.Increment(ref _requests);
            var exchange = worker.SendAsync(operation, encode(worker), timeout + _options.DeadlineGrace, WorkerProtocol.MaxResponseBytes);
            {
                (ushort Operation, byte[] Payload) answer;
                try
                {
                    answer = await exchange.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // The caller moved on; the worker finishes (or is ended after the grace period) and is not reused meanwhile.
                    // (Scheduled here, not from a token registration: the await above may resume inline on the cancelling thread,
                    // and leaving a registration scope there would drop a callback that has not run yet.)
                    var grace = _options.CancelGrace;
                    var busy = worker;
                    _ = Task.Delay(grace, CancellationToken.None).ContinueWith(_ => { if (!exchange.IsCompleted) { busy.Kill(); } }, TaskScheduler.Default);
                    _ = exchange.ContinueWith(t =>
                    {
                        _ = t.Exception;
                        if (t.IsCompletedSuccessfully && busy.IsAlive)
                        {
                            Return(busy);
                        }
                        else
                        {
                            busy.Dispose();
                            Interlocked.Decrement(ref _running);
                        }

                        _slots.Release();
                    }, TaskScheduler.Default);
                    worker = null; // released by the continuation
                    slotHeld = false;
                    throw;
                }

                if (answer.Operation == WorkerProtocol.ErrorResponse)
                {
                    var (failure, message) = WorkerProtocol.DecodeError(answer.Payload);
                    keep = true;
                    throw new PreviewException(failure, Shorten(message));
                }

                var response = decode(answer.Payload);
                keep = true;
                return response;
            }
        }
        catch (TimeoutException ex)
        {
            Interlocked.Increment(ref _timedOut);
            Failure("timed out");
            throw new PreviewException(PreviewFailure.TimedOut, "The decoder did not finish in time; it was stopped.", ex);
        }
        catch (WorkerCrashedException ex)
        {
            Interlocked.Increment(ref _crashed);
            Failure("ended unexpectedly");
            throw new PreviewException(PreviewFailure.Corrupt, "The decoder stopped while reading this file (the file may be damaged or hostile).", ex);
        }
        catch (WorkerProtocolException ex)
        {
            Interlocked.Increment(ref _protocol);
            worker?.Kill();
            Failure("broke the protocol");
            throw new PreviewException(PreviewFailure.Corrupt, "The decoder returned an invalid answer for this file.", ex);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Failure("could not start");
            throw new PreviewException(PreviewFailure.NotSupported, "The decoder process could not be started: " + ex.Message, ex);
        }
        finally
        {
            if (worker is not null)
            {
                if (keep && worker.IsAlive)
                {
                    Return(worker);
                }
                else
                {
                    worker.Kill();
                    worker.Dispose();
                    Interlocked.Decrement(ref _running);
                }
            }

            if (slotHeld)
            {
                _slots.Release();
            }
        }
    }

    private async Task<WorkerProcess> AcquireAsync()
    {
        while (_idle.TryPop(out var idle))
        {
            if (idle.IsAlive)
            {
                return idle;
            }

            idle.Dispose();
            Interlocked.Decrement(ref _running);
        }

        WorkerJob job;
        lock (_gate)
        {
            // Check #2 (CHECK2-028): never create a job (and a worker in it) after Dispose — nothing would close it.
            ObjectDisposedException.ThrowIf(_disposed, this);
            job = _job ??= new WorkerJob(_options.ProcessMemoryLimit, _options.MaxWorkers + 1);
        }

        var path = Path.GetFullPath(_options.ExecutablePath);
        var entry = Application.Security.SafeFileSystem.Inspect(path);
        if (!entry.Exists || entry.IsDirectory || entry.IsReparsePoint)
        {
            throw new System.ComponentModel.Win32Exception(2, "The decoder worker executable is missing or is not a regular file.");
        }

        var worker = await WorkerProcess.StartAsync(path, job, _options.LowIntegrity, _options.StartTimeout).ConfigureAwait(false);
        lock (_gate)
        {
            if (_disposed)
            {
                // Disposed while this worker started: end it now instead of leaving it to the job handle.
                worker.Kill();
                worker.Dispose();
                throw new ObjectDisposedException(nameof(MediaWorkerPool));
            }
        }

        Interlocked.Increment(ref _started);
        Interlocked.Increment(ref _running);
        _restrictions = worker.Restrictions;
        _logger.LogDebug("Decoder worker {Pid} started (low integrity {Low}, child processes blocked {Blocked})", worker.ProcessId,
            worker.Restrictions.LowIntegrity, worker.Restrictions.ChildProcessesBlocked);
        return worker;
    }

    private void Return(WorkerProcess worker)
    {
        if (_disposed)
        {
            worker.Dispose();
            return;
        }

        _idle.Push(worker);
    }

    private void Failure(string what)
    {
        // Redacted: no path or file name, only what happened.
        _logger.LogWarning("A decoder worker {What}; the request failed and the worker was replaced", what);
        var now = DateTime.UtcNow;
        _failures.Enqueue(now);
        while (_failures.TryPeek(out var oldest) && now - oldest > _options.BreakerWindow)
        {
            _failures.TryDequeue(out _);
        }

        if (_failures.Count >= _options.BreakerThreshold)
        {
            _breakerUntil = now + _options.BreakerCooldown;
            _failures.Clear();
            _logger.LogWarning("Decoding paused for {Seconds} s after repeated decoder failures", _options.BreakerCooldown.TotalSeconds);
        }
    }

    private long PeakWorkerMemory()
    {
        lock (_gate)
        {
            return _job is { } job && !_disposed ? job.PeakProcessMemory : 0;
        }
    }

    private void TrimIdle()
    {
        var keep = new List<WorkerProcess>();
        while (_idle.TryPop(out var worker))
        {
            if (worker.IsAlive && DateTime.UtcNow - worker.LastUsedUtc < _options.IdleTimeout)
            {
                keep.Add(worker);
            }
            else
            {
                worker.Dispose(); // closing the pipe lets a healthy worker exit by itself
                Interlocked.Decrement(ref _running);
            }
        }

        for (var i = keep.Count - 1; i >= 0; i--)
        {
            _idle.Push(keep[i]);
        }
    }

    private static string Shorten(string message) => message.Length > 300 ? message[..300] : message;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        lock (_gate)
        {
            _disposed = true;
        }

        _trim.Dispose();
        while (_idle.TryPop(out var worker))
        {
            worker.Dispose();
        }

        lock (_gate)
        {
            _job?.Dispose(); // kill-on-close ends any worker still running
        }

        _slots.Dispose();
    }
}
