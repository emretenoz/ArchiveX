using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace ArchiveX.Application.Plugins;

/// <summary>Why a plugin package was refused (UI text: <c>Plugins_Package_{Code}</c>).</summary>
public enum PackageError
{
    NotFound,
    TooLarge,
    NotAZip,
    TooManyEntries,
    UnsafeEntryName,
    DisallowedFileType,
    DuplicateEntry,
    EntryTooLarge,
    ExpandsTooMuch,
    SuspiciousCompression,
    ManifestMissing,
    ManifestInvalid,
    EntryAssemblyMissing,
    BundlesSdk,
    ReparsePoint,
    ContentChanged,
}

public sealed class PluginPackageException : Exception
{
    public PluginPackageException()
    {
    }

    public PluginPackageException(string message)
        : base(message)
    {
    }

    public PluginPackageException(string message, Exception inner)
        : base(message, inner)
    {
    }

    public PluginPackageException(PackageError error, string? detail = null, Exception? inner = null)
        : base("Plugin package refused: " + error + (detail is null ? string.Empty : " (" + detail + ")"), inner)
    {
        Error = error;
    }

    public PackageError Error { get; }
}

/// <summary>One file of an installed plugin: relative path (forward slashes), size and SHA-256, checked again before each start.</summary>
public sealed record PluginFileRecord(string Path, long Size, string Sha256);

/// <summary>What a package contains, read without running anything.</summary>
public sealed record PluginPackageContents(byte[] ManifestBytes, IReadOnlyList<PluginFileRecord> Files, long TotalBytes, string PackageSha256);

/// <summary>
/// Reads and unpacks <c>.axplugin</c> packages (a ZIP; docs/PLUGIN_SDK.md §9, ADR-129). Static inspection only: no plugin code is loaded
/// or run here. Defends against path traversal ("zip slip"), absolute and drive paths, alternate data streams, device names, case
/// collisions, decompression bombs (sizes are counted while decompressing, not taken from the headers), oversized and suspicious
/// entries and packages that carry their own copy of the SDK assembly. Extraction writes only new files under one staging folder.
/// </summary>
public static partial class PluginPackage
{
    public const string FileExtension = ".axplugin";
    public const long MaxPackageBytes = 64L * 1024 * 1024;
    public const long MaxTotalBytes = 64L * 1024 * 1024;
    public const long MaxEntryBytes = 32L * 1024 * 1024;
    public const int MaxEntries = 256;
    public const int MaxDepth = 4;
    public const int MaxCompressionRatio = 100;
    public const string SdkAssembly = "ArchiveX.Plugin.Abstractions.dll";

    private static readonly string[] AllowedExtensions = [".dll", ".pdb", ".json", ".txt", ".md", ".xml"];

    private static readonly HashSet<string> DeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "CONIN$", "CONOUT$",
    };

    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9_.-]{0,99}$", RegexOptions.CultureInvariant, 100)]
    private static partial Regex SegmentPattern();

    /// <summary>Validates an entry name and returns its normalized relative path (forward slashes), or null for a directory entry.</summary>
    public static string? NormalizeEntryName(string fullName)
    {
        ArgumentNullException.ThrowIfNull(fullName);
        if (fullName.Length is 0 or > 260 || fullName.Contains('\\', StringComparison.Ordinal) || fullName.Contains(':', StringComparison.Ordinal)
            || fullName.StartsWith('/') || fullName.Contains('\0', StringComparison.Ordinal))
        {
            throw new PluginPackageException(PackageError.UnsafeEntryName);
        }

        var directory = fullName.EndsWith('/');
        var segments = (directory ? fullName[..^1] : fullName).Split('/');
        if (segments.Length > MaxDepth)
        {
            throw new PluginPackageException(PackageError.UnsafeEntryName);
        }

        foreach (var segment in segments)
        {
            if (segment is "." or ".." || !SegmentPattern().IsMatch(segment) || segment.EndsWith('.')
                || DeviceNames.Contains(segment.Split('.')[0]))
            {
                throw new PluginPackageException(PackageError.UnsafeEntryName);
            }
        }

        return directory ? null : string.Join('/', segments);
    }

    /// <summary>
    /// Inspects a package: entry names, types, sizes (by decompressing and counting), the manifest bytes and the SHA-256 of every file
    /// and of the package itself. Throws <see cref="PluginPackageException"/>; never writes anything.
    /// </summary>
    public static PluginPackageContents Inspect(string packagePath, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(packagePath);
        FileStream stream;
        try
        {
            stream = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new PluginPackageException(PackageError.NotFound, null, ex);
        }

        using (stream)
        {
            if (stream.Length > MaxPackageBytes)
            {
                throw new PluginPackageException(PackageError.TooLarge);
            }

            var packageHash = Convert.ToHexStringLower(SHA256.HashData(stream));
            stream.Position = 0;
            return Walk(stream, packageHash, null, cancellationToken);
        }
    }

    /// <summary>
    /// Unpacks into <paramref name="stagingDirectory"/> (which must not exist yet) and returns what was written. Every byte written is
    /// hashed while it is written; the result must equal <paramref name="expected"/> (the inspected contents) or nothing is kept.
    /// </summary>
    public static void Extract(string packagePath, string stagingDirectory, PluginPackageContents expected, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        var root = Path.GetFullPath(stagingDirectory);
        if (Directory.Exists(root) || File.Exists(root))
        {
            throw new IOException("The staging folder already exists.");
        }

        Directory.CreateDirectory(root);
        try
        {
            using var stream = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan);
            var packageHash = Convert.ToHexStringLower(SHA256.HashData(stream));
            if (packageHash != expected.PackageSha256)
            {
                throw new PluginPackageException(PackageError.ContentChanged);
            }

            stream.Position = 0;
            var written = Walk(stream, packageHash, root, cancellationToken);
            if (!written.Files.SequenceEqual(expected.Files))
            {
                throw new PluginPackageException(PackageError.ContentChanged);
            }

            VerifyTree(root, expected.Files);
        }
        catch
        {
            TryDeleteDirectory(root);
            throw;
        }
    }

    /// <summary>Checks an installed or staged folder against its file records (exact set, sizes, hashes, no links).</summary>
    public static void VerifyTree(string directory, IReadOnlyList<PluginFileRecord> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        var root = Path.GetFullPath(directory);
        var onDisk = new List<string>();
        foreach (var entry in new DirectoryInfo(root).EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, MaxRecursionDepth = MaxDepth }))
        {
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new PluginPackageException(PackageError.ReparsePoint);
            }

            if (entry is FileInfo)
            {
                onDisk.Add(Path.GetRelativePath(root, entry.FullName).Replace('\\', '/'));
            }
        }

        if (!onDisk.Order(StringComparer.OrdinalIgnoreCase).SequenceEqual(files.Select(f => f.Path).Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase))
        {
            throw new PluginPackageException(PackageError.ContentChanged);
        }

        foreach (var file in files)
        {
            var path = Path.Combine(root, file.Path.Replace('/', '\\'));
            using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (s.Length != file.Size || Convert.ToHexStringLower(SHA256.HashData(s)) != file.Sha256)
            {
                throw new PluginPackageException(PackageError.ContentChanged);
            }
        }
    }

    private static PluginPackageContents Walk(Stream stream, string packageHash, string? extractTo, CancellationToken ct)
    {
        ZipArchive zip;
        try
        {
            zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        }
        catch (InvalidDataException ex)
        {
            throw new PluginPackageException(PackageError.NotAZip, null, ex);
        }

        using (zip)
        {
            if (zip.Entries.Count > MaxEntries)
            {
                throw new PluginPackageException(PackageError.TooManyEntries);
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var files = new List<PluginFileRecord>();
            byte[]? manifest = null;
            long total = 0;
            var buffer = new byte[81920];
            foreach (var entry in zip.Entries)
            {
                ct.ThrowIfCancellationRequested();
                var path = NormalizeEntryName(entry.FullName);
                if (path is null)
                {
                    continue; // directory entry: folders are created for files only
                }

                if (!seen.Add(path))
                {
                    throw new PluginPackageException(PackageError.DuplicateEntry);
                }

                var extension = Path.GetExtension(path).ToLowerInvariant();
                if (!AllowedExtensions.Contains(extension, StringComparer.Ordinal))
                {
                    throw new PluginPackageException(PackageError.DisallowedFileType, extension.Length == 0 ? "(none)" : extension);
                }

                if (string.Equals(Path.GetFileName(path), SdkAssembly, StringComparison.OrdinalIgnoreCase))
                {
                    throw new PluginPackageException(PackageError.BundlesSdk);
                }

                if (entry.Length > MaxEntryBytes)
                {
                    throw new PluginPackageException(PackageError.EntryTooLarge);
                }

                if (entry.Length > 1024 * 1024 && entry.CompressedLength > 0 && entry.Length / entry.CompressedLength > MaxCompressionRatio)
                {
                    throw new PluginPackageException(PackageError.SuspiciousCompression);
                }

                FileStream? output = null;
                if (extractTo is not null)
                {
                    var target = Path.GetFullPath(Path.Combine(extractTo, path.Replace('/', '\\')));
                    if (!target.StartsWith(extractTo.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new PluginPackageException(PackageError.UnsafeEntryName);
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                }

                using (output)
                {
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    var isManifest = path == PluginManifestParser.FileName;
                    using var keep = isManifest ? new MemoryStream() : null;
                    long size = 0;
                    try
                    {
                        using var input = entry.Open();
                        int n;
                        while ((n = input.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            size += n;
                            total += n;
                            if (size > MaxEntryBytes || size > Math.Max(entry.Length, 0) || (isManifest && size > PluginManifestParser.MaxBytes))
                            {
                                throw new PluginPackageException(isManifest ? PackageError.ManifestInvalid : PackageError.EntryTooLarge);
                            }

                            if (total > MaxTotalBytes)
                            {
                                throw new PluginPackageException(PackageError.ExpandsTooMuch);
                            }

                            hash.AppendData(buffer, 0, n);
                            keep?.Write(buffer, 0, n);
                            output?.Write(buffer, 0, n);
                        }
                    }
                    catch (InvalidDataException ex)
                    {
                        throw new PluginPackageException(PackageError.NotAZip, null, ex);
                    }

                    if (size != entry.Length)
                    {
                        throw new PluginPackageException(PackageError.NotAZip, "length mismatch");
                    }

                    if (keep is not null)
                    {
                        manifest = keep.ToArray();
                    }

                    files.Add(new PluginFileRecord(path, size, Convert.ToHexStringLower(hash.GetHashAndReset())));
                }
            }

            if (manifest is null)
            {
                throw new PluginPackageException(PackageError.ManifestMissing);
            }

            files.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
            return new PluginPackageContents(manifest, files, total, packageHash);
        }
    }

    /// <summary>Checks that the manifest's entry assembly is one of the package's root files.</summary>
    public static void RequireEntryAssembly(PluginPackageContents contents, PluginManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(contents);
        ArgumentNullException.ThrowIfNull(manifest);
        if (!contents.Files.Any(f => f.Path == manifest.EntryAssembly))
        {
            throw new PluginPackageException(PackageError.EntryAssemblyMissing);
        }
    }

    internal static void TryDeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
