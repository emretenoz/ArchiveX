using System.Collections.Concurrent;
using ArchiveX.Application.Preview;

namespace ArchiveX.Presentation.Tests.Support;

/// <summary>
/// The real preview service with test-controlled timing: an open of a gated item waits until the test releases it (and can
/// then fail), so overlapping requests can be put in any order.
/// </summary>
public sealed class GatedPreviewService(IPreviewService inner) : IPreviewService
{
    private readonly ConcurrentDictionary<Guid, (TaskCompletionSource Gate, Exception? Failure)> _gates = new();
    private int _opens;

    public int Opens => Volatile.Read(ref _opens);

    /// <summary>The next open of <paramref name="itemId"/> waits for <see cref="Release"/>; then fails with <paramref name="failure"/> if given.</summary>
    public void Hold(Guid itemId, Exception? failure = null)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _held[itemId] = gate;
        _gates[itemId] = (gate, failure);
    }

    public void Release(Guid itemId) => _held[itemId].TrySetResult();

    private readonly ConcurrentDictionary<Guid, TaskCompletionSource> _held = new();

    public Task<ItemPreviewInfo> DescribeAsync(Guid itemId, CancellationToken cancellationToken = default) =>
        inner.DescribeAsync(itemId, cancellationToken);

    public async Task<PreviewOpenResult> OpenAsync(Guid itemId, PreviewOptions options, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _opens);
        if (_gates.TryRemove(itemId, out var held))
        {
            // Deliberately ignores cancellation, like a disk read that is already in progress.
            await held.Gate.Task;
            if (held.Failure is not null)
            {
                throw held.Failure;
            }
        }

        return await inner.OpenAsync(itemId, options, cancellationToken);
    }

    public Task<string> PrepareExternalOpenAsync(Guid itemId, CancellationToken cancellationToken = default) =>
        inner.PrepareExternalOpenAsync(itemId, cancellationToken);
}
