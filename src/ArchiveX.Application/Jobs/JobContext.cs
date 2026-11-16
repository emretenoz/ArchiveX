using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ArchiveX.Application.Jobs;

/// <summary>JSON settings for payloads, checkpoints and results (small, versionable documents).</summary>
public static class JobJson
{
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    /// <exception cref="JobFailedException">The document cannot be read (permanent: retrying cannot fix it).</exception>
    public static T Deserialize<T>(string? json, string what)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new JobFailedException("job.payload.missing", $"The job has no {what}.", transient: false);
        }

        try
        {
            return JsonSerializer.Deserialize<T>(json, Options)
                ?? throw new JobFailedException("job.payload.invalid", $"The job {what} is empty.", transient: false);
        }
        catch (JsonException ex)
        {
            throw new JobFailedException("job.payload.invalid", $"The job {what} cannot be read: {ex.Message}", transient: false, ex);
        }
    }
}

/// <summary>
/// What a handler sees while it runs: its job, a cancellation token (cancel, pause, shutdown or yield all surface as
/// cancellation), live progress and durable checkpoints. Nothing here holds a database transaction open.
/// </summary>
public sealed class JobContext
{
    private readonly IJobStore _store;
    private readonly Action<JobProgress> _onProgress;
    private readonly TimeSpan _checkpointInterval;
    private readonly Stopwatch _sinceCheckpoint = Stopwatch.StartNew();

    public JobContext(JobRecord job, IJobStore store, Action<JobProgress> onProgress, TimeSpan checkpointInterval, CancellationToken cancellationToken)
    {
        Job = job ?? throw new ArgumentNullException(nameof(job));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _onProgress = onProgress ?? throw new ArgumentNullException(nameof(onProgress));
        CancellationToken = cancellationToken;
        _checkpointInterval = checkpointInterval;
    }

    public JobRecord Job { get; }

    public CancellationToken CancellationToken { get; }

    public JobProgress? LastProgress { get; private set; }

    /// <summary>True when enough time passed since the last checkpoint that saving one is worthwhile.</summary>
    public bool CheckpointDue => _sinceCheckpoint.Elapsed >= _checkpointInterval;

    public T ReadPayload<T>() => JobJson.Deserialize<T>(Job.PayloadJson, "payload");

    /// <summary>The last checkpoint saved by an earlier run of this job, or default when it starts fresh.</summary>
    public T? ReadCheckpoint<T>() where T : class =>
        string.IsNullOrWhiteSpace(Job.CheckpointJson) ? null : JobJson.Deserialize<T>(Job.CheckpointJson, "checkpoint");

    /// <summary>Publishes progress to observers (not persisted).</summary>
    public void ReportProgress(JobProgress progress)
    {
        ArgumentNullException.ThrowIfNull(progress);
        LastProgress = progress;
        _onProgress(progress);
    }

    /// <summary>Persists progress and the checkpoint, then stops if cancellation/pause/shutdown was requested.</summary>
    public async Task CheckpointAsync<T>(T checkpoint, JobProgress progress)
    {
        ReportProgress(progress);
        await _store.SaveProgressAsync(Job.Id, progress, JobJson.Serialize(checkpoint), CancellationToken.None).ConfigureAwait(false);
        _sinceCheckpoint.Restart();
        CancellationToken.ThrowIfCancellationRequested();
    }

    /// <summary>Records a failure of one unit of work (the job continues).</summary>
    public Task RecordItemErrorAsync(string code, string message, string? target) =>
        _store.RecordErrorAsync(Job.Id, Job.Attempt, JobErrorSeverity.Item, code, message, target, CancellationToken.None);
}
