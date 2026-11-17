using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Preview;
using ArchiveX.Application.Security;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Preview;

/// <summary>
/// Read-only copies of managed items for "Open with default app", under <c>&lt;data root&gt;\cache\open\&lt;guid&gt;\</c>.
/// The copy carries the item's name so Windows picks the right application, and is marked read-only so an
/// external program cannot silently change ArchiveX content. Cleanup only ever deletes inside that folder.
/// <para>
/// Phase 9: <c>cache</c>, <c>open</c> and each <c>&lt;guid&gt;</c> folder must be real folders (<see cref="OwnedDirectory"/>);
/// a junction planted or swapped in there is refused, never written or deleted through. Files are removed by handle.
/// When the vault recorded that the original came from the Internet (Mark-of-the-Web), the copy is marked the same way so
/// Windows SmartScreen and Office Protected View still apply (<see cref="CreateAsync"/>).
/// </para>
/// </summary>
public sealed class TemporaryCopies
{
    private readonly string _root;
    private readonly string _anchor;
    private readonly string _relative;
    private readonly ILogger<TemporaryCopies> _logger;

    public TemporaryCopies(IAppPaths paths, ILogger<TemporaryCopies> logger)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _root = Path.GetFullPath(Path.Combine(paths.CacheDirectory, "open"));
        var dataRoot = Path.GetFullPath(paths.Root);
        (_anchor, _relative) = PathPolicy.IsWithin(dataRoot, _root, allowEqual: false)
            ? (dataRoot, Path.GetRelativePath(dataRoot, _root))
            : (_root, string.Empty);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string Root => _root;

    /// <summary>Copies <paramref name="source"/> into a new folder and returns the copy's path.</summary>
    /// <param name="originZone">Windows security zone recorded at import (3 = Internet, 4 = Restricted), or null.</param>
    public async Task<string> CreateAsync(PreviewSource source, CancellationToken cancellationToken, int? originZone = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        var name = Guid.NewGuid().ToString("N");
        string target;
        try
        {
            using var copies = OpenCopies();
            using var folder = OwnedDirectory.Open(_anchor, Path.Combine(_relative, name));
            target = folder.PathOf(SafeFileName(source.DisplayName));
            try
            {
                await using (var input = SafeFile.OpenRead(source.Path))
                await using (var output = folder.CreateNew(Path.GetFileName(target), FileAccess.Write, FileOptions.Asynchronous, 1024 * 1024))
                {
                    await input.CopyToAsync(output, 1024 * 1024, cancellationToken).ConfigureAwait(false);
                }

                if (originZone is >= ZoneIdentifier.Internet)
                {
                    ZoneIdentifier.Write(target, originZone.Value);
                }

                File.SetAttributes(target, FileAttributes.ReadOnly);
                return target;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                DeleteContents(folder);
                folder.Dispose();
                copies.DeleteEmptyDirectory(name);
                if (ex is OperationCanceledException)
                {
                    throw;
                }

                throw SafeFile.Unreadable(ex);
            }
        }
        catch (UnsafePathException ex)
        {
            _logger.LogError(ex, "Temporary copy refused: the copies folder is not a real folder");
            throw new PreviewException(PreviewFailure.Unreadable, ex.Message, ex);
        }
    }

    /// <summary>Removes copies older than <paramref name="age"/> (copies still open in another program are skipped).</summary>
    public int Cleanup(TimeSpan age) => ListOlderThan(age).Count(c => DeleteFolder(c.Folder));

    /// <summary>Copy folders older than <paramref name="age"/>: (folder, total size, creation time). Read-only listing.</summary>
    public IReadOnlyList<(string Folder, long SizeBytes, DateTime CreatedUtc)> ListOlderThan(TimeSpan age)
    {
        if (!Directory.Exists(_root))
        {
            return [];
        }

        var cutoff = DateTime.UtcNow - age;
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint };
        try
        {
            using var copies = OpenCopies(create: false);
            return copies.EnumerateDirectories()
                .Where(n => Guid.TryParseExact(n, "N", out _))
                .Select(copies.PathOf)
                .Where(f => Directory.GetCreationTimeUtc(f) < cutoff)
                .Select(f => (f, new DirectoryInfo(f).EnumerateFiles("*", options).Sum(x => x.Length), Directory.GetCreationTimeUtc(f)))
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Temporary copies could not be listed");
            return [];
        }
    }

    /// <summary>Deletes one copy folder (same gate as <see cref="Cleanup"/>: must be a GUID folder directly under the copies root).</summary>
    public bool Delete(string folder) => DeleteFolder(folder);

    internal static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = (name ?? string.Empty).Trim().Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c).ToArray();
        var safe = new string(chars).Trim(' ', '.');
        if (safe.Length == 0)
        {
            safe = "file";
        }

        if (PathPolicy.IsReservedName(safe))
        {
            safe = "_" + safe;
        }

        if (safe.Length > 120)
        {
            var ext = Path.GetExtension(safe);
            ext = ext.Length > 20 ? string.Empty : ext;
            safe = safe[..(120 - ext.Length)].TrimEnd(' ', '.') + ext;
        }

        return safe;
    }

    private OwnedDirectory OpenCopies(bool create = true) => OwnedDirectory.Open(_anchor, _relative, create);

    private bool DeleteFolder(string folder)
    {
        var check = PathPolicy.Check(folder);
        var name = check.IsValid ? Path.GetFileName(check.FullPath!) : null;
        if (name is null
            || !string.Equals(Domain.Library.PathKey.From(Path.GetDirectoryName(check.FullPath!)!), Domain.Library.PathKey.From(_root), StringComparison.Ordinal)
            || !Guid.TryParseExact(name, "N", out _))
        {
            _logger.LogError("Refused to delete {Folder}: not a temporary copy folder", folder);
            return false;
        }

        try
        {
            using var copies = OpenCopies(create: false);
            using (var copy = OwnedDirectory.Open(_anchor, Path.Combine(_relative, name), create: false))
            {
                if (!DeleteContents(copy))
                {
                    return false;
                }
            }

            return copies.DeleteEmptyDirectory(name);
        }
        catch (UnsafePathException ex)
        {
            _logger.LogError(ex, "Refused to delete {Folder}: it is a link, not a temporary copy folder", folder);
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false; // still open in another program
        }
    }

    /// <summary>Deletes the regular files of a copy folder by handle. False when one could not be removed.</summary>
    private static bool DeleteContents(OwnedDirectory folder)
    {
        foreach (var file in folder.EnumerateFiles().ToArray())
        {
            try
            {
                folder.DeleteFile(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        return true;
    }
}
