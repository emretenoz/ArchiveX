using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Integrity;
using ArchiveX.Domain.Integrity;
using ArchiveX.Domain.Library;
using ArchiveX.Storage.Vault;

namespace ArchiveX.Storage.Integrity;

/// <summary>The vault folder (or its drive) is not reachable; nothing can be concluded about individual blobs.</summary>
public sealed class VaultUnavailableException : IOException
{
    public VaultUnavailableException()
    {
    }

    public VaultUnavailableException(string message)
        : base(message)
    {
    }

    public VaultUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Verifies one managed blob: canonical path, presence, accessibility, size, then a streamed SHA-256 compared with the
/// address. Read-only (<see cref="FileShare.Read"/>), bounded memory (one pooled 1 MiB buffer), cancellable between
/// reads, optionally throttled. Never modifies, moves or deletes anything — a damaged blob stays exactly where it is.
/// </summary>
public sealed class ManagedBlobVerifier
{
    private const int BufferSize = 1024 * 1024;

    private readonly IClock _clock;
    private readonly BlobGate _gate;

    public ManagedBlobVerifier(IClock clock, BlobGate gate)
    {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _gate = gate ?? throw new ArgumentNullException(nameof(gate));
    }

    /// <param name="vault">Vault layout to check against.</param>
    /// <param name="blob">The blob as recorded in the catalog.</param>
    /// <param name="maxBytesPerSecond">Read throttle (null: as fast as the disk allows).</param>
    /// <param name="bytesRead">Receives the number of bytes read so far for this blob.</param>
    /// <param name="cancellationToken">Cancels between buffer reads.</param>
    /// <exception cref="VaultUnavailableException">The vault root disappeared (drive removed): no conclusion.</exception>
    public async Task<BlobCheckResult> VerifyAsync(VaultLayout vault, BlobRecord blob, long? maxBytesPerSecond, Action<long>? bytesRead, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(vault);
        ArgumentNullException.ThrowIfNull(blob);

        var canonical = ManagedBlob.RelativePathFor(blob.Hash);
        if (!string.Equals(blob.RelativePath.Replace('\\', '/'), canonical, StringComparison.Ordinal))
        {
            return Result(blob, BlobVerificationStatus.PathMismatch, $"Recorded path '{blob.RelativePath}' is not the content address '{canonical}'.");
        }

        var path = vault.BlobPath(blob.Hash);
        using (await _gate.AcquireAsync(blob.Hash, cancellationToken).ConfigureAwait(false))
        {
            FileInfo info;
            try
            {
                info = new FileInfo(path);
                info.Refresh();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Result(blob, BlobVerificationStatus.Inaccessible, ex.Message);
            }

            if (!info.Exists)
            {
                EnsureVaultReachable(vault);
                return Result(blob, BlobVerificationStatus.Missing, "The blob file is not in the vault.");
            }

            if (info.Length != blob.SizeBytes)
            {
                return Result(blob, BlobVerificationStatus.SizeMismatch, $"Expected {blob.SizeBytes} bytes, found {info.Length}.");
            }

            FileStream stream;
            try
            {
                stream = new FileStream(path, new FileStreamOptions
                {
                    Mode = FileMode.Open,
                    Access = FileAccess.Read,
                    Share = FileShare.Read,
                    Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
                    BufferSize = 0,
                });
            }
            catch (UnauthorizedAccessException ex)
            {
                return Result(blob, BlobVerificationStatus.Inaccessible, "Access denied: " + ex.Message);
            }
            catch (FileNotFoundException)
            {
                EnsureVaultReachable(vault);
                return Result(blob, BlobVerificationStatus.Missing, "The blob file disappeared while it was being checked.");
            }
            catch (IOException ex)
            {
                EnsureVaultReachable(vault);
                return Result(blob, BlobVerificationStatus.Inaccessible, ex.Message);
            }

            await using (stream.ConfigureAwait(false))
            {
                ContentHash actual;
                try
                {
                    actual = await HashAsync(stream, maxBytesPerSecond, bytesRead, cancellationToken).ConfigureAwait(false);
                }
                catch (IOException ex)
                {
                    EnsureVaultReachable(vault);
                    return Result(blob, BlobVerificationStatus.Inaccessible, "Read error: " + ex.Message);
                }

                return actual == blob.Hash
                    ? Result(blob, BlobVerificationStatus.Verified, null)
                    : Result(blob, BlobVerificationStatus.HashMismatch, $"Content hash is {actual.Value}.");
            }
        }
    }

    /// <summary>True when the vault folder exists. A missing folder on a missing drive means "offline", never "missing".</summary>
    public static bool IsReachable(VaultLayout vault) => Directory.Exists(vault.Root);

    private static void EnsureVaultReachable(VaultLayout vault)
    {
        if (!IsReachable(vault))
        {
            throw new VaultUnavailableException("The vault folder is not reachable (drive disconnected or folder removed).");
        }
    }

    private static async Task<ContentHash> HashAsync(Stream stream, long? maxBytesPerSecond, Action<long>? bytesRead, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        var watch = Stopwatch.StartNew();
        try
        {
            long total = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(0, BufferSize), cancellationToken).ConfigureAwait(false)) > 0)
            {
                hash.AppendData(buffer, 0, read);
                total += read;
                bytesRead?.Invoke(total);
                if (maxBytesPerSecond is > 0 and var limit)
                {
                    var expected = TimeSpan.FromSeconds((double)total / limit);
                    if (expected > watch.Elapsed)
                    {
                        await Task.Delay(expected - watch.Elapsed, cancellationToken).ConfigureAwait(false);
                    }
                }
            }

            return ContentHash.FromBytes(hash.GetHashAndReset());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private BlobCheckResult Result(BlobRecord blob, BlobVerificationStatus status, string? detail) =>
        new(blob.Hash, status, detail, _clock.UtcNow);
}
