using ArchiveX.Application.Recovery;

namespace ArchiveX.Preview;

/// <summary>"Open with" copies of vault items older than an hour (the program that opened them has had time to load them).</summary>
public sealed class OpenCopiesArtifactSource : ITemporaryArtifactSource
{
    private static readonly TimeSpan MinimumAge = TimeSpan.FromHours(1);

    private readonly TemporaryCopies _copies;

    public OpenCopiesArtifactSource(TemporaryCopies copies) => _copies = copies ?? throw new ArgumentNullException(nameof(copies));

    public string Name => "open-copies";

    public Task<IReadOnlyList<TemporaryArtifact>> FindAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<TemporaryArtifact>>(_copies.ListOlderThan(MinimumAge)
            .Select(c => new TemporaryArtifact(Name, c.Folder, c.SizeBytes, new DateTimeOffset(c.CreatedUtc, TimeSpan.Zero),
                "Read-only copy made for \"Open with\"."))
            .ToArray());

    public Task<bool> TryDeleteAsync(TemporaryArtifact artifact, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        return Task.FromResult(_copies.Delete(artifact.Path));
    }
}
