using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Preview;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Preview;

/// <summary>
/// Read-only copies of managed items for "Open with default app", under <c>&lt;data root&gt;\cache\open\&lt;guid&gt;\</c>.
/// The copy carries the item's name so Windows picks the right application, and is marked read-only so an
/// external program cannot silently change ArchiveX content. Cleanup only ever deletes inside that folder.
/// </summary>
public sealed class TemporaryCopies
{
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private readonly string _root;
    private readonly ILogger<TemporaryCopies> _logger;

    public TemporaryCopies(IAppPaths paths, ILogger<TemporaryCopies> logger)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _root = Path.GetFullPath(Path.Combine(paths.CacheDirectory, "open"));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string Root => _root;

    public async Task<string> CreateAsync(PreviewSource source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        var folder = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var target = Path.Combine(folder, SafeFileName(source.DisplayName));
        try
        {
            await using (var input = SafeFile.OpenRead(source.Path))
            await using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.Asynchronous))
            {
                await input.CopyToAsync(output, 1024 * 1024, cancellationToken).ConfigureAwait(false);
            }

            File.SetAttributes(target, FileAttributes.ReadOnly);
            return target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            DeleteFolder(folder);
            if (ex is OperationCanceledException)
            {
                throw;
            }

            throw SafeFile.Unreadable(ex);
        }
    }

    /// <summary>Removes copies older than <paramref name="age"/> (copies still open in another program are skipped).</summary>
    public int Cleanup(TimeSpan age)
    {
        if (!Directory.Exists(_root))
        {
            return 0;
        }

        var removed = 0;
        var cutoff = DateTime.UtcNow - age;
        foreach (var folder in Directory.EnumerateDirectories(_root, "*", new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint }))
        {
            if (Guid.TryParseExact(Path.GetFileName(folder), "N", out _) && Directory.GetCreationTimeUtc(folder) < cutoff && DeleteFolder(folder))
            {
                removed++;
            }
        }

        return removed;
    }

    /// <summary>Copy folders older than <paramref name="age"/>: (folder, total size, creation time). Read-only listing.</summary>
    public IReadOnlyList<(string Folder, long SizeBytes, DateTime CreatedUtc)> ListOlderThan(TimeSpan age)
    {
        if (!Directory.Exists(_root))
        {
            return [];
        }

        var cutoff = DateTime.UtcNow - age;
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint };
        return Directory.EnumerateDirectories(_root, "*", options)
            .Where(f => Guid.TryParseExact(Path.GetFileName(f), "N", out _) && Directory.GetCreationTimeUtc(f) < cutoff)
            .Select(f => (f, new DirectoryInfo(f).EnumerateFiles("*", options).Sum(x => x.Length), Directory.GetCreationTimeUtc(f)))
            .ToArray();
    }

    /// <summary>Deletes one copy folder (same gate as <see cref="Cleanup"/>: must be a GUID folder directly under the copies root).</summary>
    public bool Delete(string folder) => DeleteFolder(folder);

    internal static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = (name ?? string.Empty).Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        var safe = new string(chars).Trim(' ', '.');
        if (safe.Length == 0)
        {
            safe = "file";
        }

        if (ReservedNames.Contains(Path.GetFileNameWithoutExtension(safe)))
        {
            safe = "_" + safe;
        }

        if (safe.Length > 120)
        {
            var ext = Path.GetExtension(safe);
            ext = ext.Length > 20 ? string.Empty : ext;
            safe = safe[..(120 - ext.Length)] + ext;
        }

        return safe;
    }

    private bool DeleteFolder(string folder)
    {
        var full = Path.GetFullPath(folder);
        if (!full.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || !Guid.TryParseExact(Path.GetFileName(full), "N", out _))
        {
            _logger.LogError("Refused to delete {Folder}: not a temporary copy folder", full);
            return false;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(full, "*", new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint }))
            {
                File.SetAttributes(file, FileAttributes.Normal);
                File.Delete(file);
            }

            Directory.Delete(full, recursive: false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
