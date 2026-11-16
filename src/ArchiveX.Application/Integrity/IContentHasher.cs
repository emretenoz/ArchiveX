using ArchiveX.Domain.Integrity;

namespace ArchiveX.Application.Integrity;

/// <summary>Computes SHA-256 digests by streaming; never loads whole files into memory.</summary>
public interface IContentHasher
{
    /// <summary>Hashes the remaining bytes of <paramref name="stream"/>.</summary>
    /// <param name="stream">Readable source stream. It is not disposed.</param>
    /// <param name="progress">Receives the cumulative number of bytes hashed.</param>
    /// <param name="cancellationToken">Cancels hashing between buffer reads.</param>
    Task<ContentHash> ComputeAsync(Stream stream, IProgress<long>? progress = null, CancellationToken cancellationToken = default);

    /// <summary>Opens <paramref name="path"/> read-only (sharing reads only) and hashes its contents.</summary>
    Task<ContentHash> ComputeFileAsync(string path, IProgress<long>? progress = null, CancellationToken cancellationToken = default);
}
