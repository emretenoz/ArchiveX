using System.Buffers;
using System.Security.Cryptography;
using ArchiveX.Application.Integrity;
using ArchiveX.Domain.Integrity;

namespace ArchiveX.Storage.Hashing;

/// <summary>
/// Streaming SHA-256 hasher. Memory use is bounded by a single pooled buffer,
/// independent of file size (suitable for files larger than 100 GB).
/// </summary>
public sealed class Sha256ContentHasher : IContentHasher
{
    public const int BufferSize = 1024 * 1024;

    public async Task<ContentHash> ComputeAsync(Stream stream, IProgress<long>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            long total = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(0, BufferSize), cancellationToken).ConfigureAwait(false)) > 0)
            {
                hash.AppendData(buffer, 0, read);
                total += read;
                progress?.Report(total);
            }

            return ContentHash.FromBytes(hash.GetHashAndReset());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public async Task<ContentHash> ComputeFileAsync(string path, IProgress<long>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var options = new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            // Concurrent writers would make the digest meaningless, so only readers may share.
            Share = FileShare.Read,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
            BufferSize = 0,
        };

        await using var stream = new FileStream(path, options);
        return await ComputeAsync(stream, progress, cancellationToken).ConfigureAwait(false);
    }
}
