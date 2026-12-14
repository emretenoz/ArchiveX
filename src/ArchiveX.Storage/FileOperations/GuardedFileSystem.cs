using ArchiveX.Application.FileOperations;
using ArchiveX.Application.Security;

namespace ArchiveX.Storage.FileOperations;

/// <summary>A change to a folder ArchiveX never changes (its own data or vault, or a system folder).</summary>
internal sealed class ProtectedLocationException(string path)
    : IOException($"'{path}' is a system or ArchiveX folder; ArchiveX does not change files there.");

/// <summary>
/// ADR-165: the one gate every change of an operation passes — forward, resumed and rolled back. Each path is classified as it is on
/// disk at that moment, so a folder swapped for a junction after the preview is still recognised.
/// </summary>
internal sealed class GuardedFileSystem(IFileOperationFileSystem inner, PathProtection protection, Func<string?> vaultRoot) : IFileOperationFileSystem
{
    public FileFacts Probe(string path) => inner.Probe(path);

    public VolumeFacts? GetVolume(string path) => inner.GetVolume(path);

    public bool CanRecycle(string path) => inner.CanRecycle(path);

    public Stream OpenSource(string path) => inner.OpenSource(path);

    public Stream CreateStaging(string path, long size)
    {
        Require(path);
        return inner.CreateStaging(path, size);
    }

    public void MoveNoReplace(string source, string destination, string? expectedFileId)
    {
        Require(source);
        Require(destination);
        inner.MoveNoReplace(source, destination, expectedFileId);
    }

    public RecycleResult Recycle(string path)
    {
        Require(path);
        return inner.Recycle(path);
    }

    public bool DeleteOwnFile(string path, string? expectedFileId)
    {
        Require(path);
        return inner.DeleteOwnFile(path, expectedFileId);
    }

    private void Require(string path)
    {
        // The vault is a legitimate source of a copy, never a place an operation changes.
        if (protection.Classify(path, vaultRoot()) != ProtectionKind.None)
        {
            throw new ProtectedLocationException(path);
        }
    }
}
