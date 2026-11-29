using ArchiveX.Application.Security;

namespace ArchiveX.App.Services;

/// <summary>Why a dropped entry is not used.</summary>
public enum DropRejection
{
    /// <summary>Not an ordinary local path (device path, alternate data stream, relative, reserved name...).</summary>
    NotAPath,

    /// <summary>Gone between the drag and the drop, or on a drive that is not available.</summary>
    Missing,

    /// <summary>A link (symbolic link or junction): ArchiveX never follows them (Phase 9).</summary>
    Link,

    /// <summary>Windows denied reading its attributes.</summary>
    AccessDenied,

    /// <summary>The same path was dropped twice.</summary>
    Duplicate,

    /// <summary>More entries than one drop handles.</summary>
    TooMany,
}

/// <summary>What a drop onto the library will do, before anything is done (the page confirms it with the user).</summary>
public sealed record DropPlan(
    IReadOnlyList<string> Files,
    IReadOnlyList<string> Folders,
    IReadOnlyList<(string Path, DropRejection Reason)> Rejected)
{
    public bool IsEmpty => Files.Count == 0 && Folders.Count == 0;
}

/// <summary>
/// Phase 11 drag and drop from File Explorer. Only sorts the dropped paths: files become a managed import (the existing durable
/// import job copies, verifies and never changes the originals), folders are offered for registration as referenced folders
/// (the existing source service validates them). Nothing here reads file content or bypasses the Phase 9 checks; those run again
/// in the import and registration services. Folders are not expanded: a dropped folder is never imported file by file.
/// </summary>
public static class DropImportPlanner
{
    /// <summary>Entries one drop handles (a larger selection is refused with a message instead of starting a huge job).</summary>
    public const int MaxEntries = 5000;

    /// <summary>Reads only attributes of the dropped paths. Call off the UI thread (a disconnected drive can take seconds).</summary>
    public static DropPlan Plan(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var files = new List<string>();
        var folders = new List<string>();
        var rejected = new List<(string, DropRejection)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var count = 0;
        foreach (var raw in paths)
        {
            // Check #2 final re-audit (CHECK2-022 residual): dropped paths come from Windows exactly as they are on disk; Trim() removed
            // U+00A0 and other Unicode spaces that are legal at the end of a file name, so a different (or no) file was imported.
            var path = string.IsNullOrWhiteSpace(raw) ? string.Empty : raw;
            if (++count > MaxEntries)
            {
                rejected.Add((path, DropRejection.TooMany));
                continue;
            }

            if (path.Length == 0 || !PathPolicy.Check(path).IsValid)
            {
                rejected.Add((path, DropRejection.NotAPath));
                continue;
            }

            var full = Path.GetFullPath(path);
            if (!seen.Add(full))
            {
                rejected.Add((full, DropRejection.Duplicate));
                continue;
            }

            try
            {
                var attributes = File.GetAttributes(full);
                if (attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    rejected.Add((full, DropRejection.Link));
                }
                else if (attributes.HasFlag(FileAttributes.Directory))
                {
                    folders.Add(full);
                }
                else
                {
                    files.Add(full);
                }
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or DriveNotFoundException)
            {
                rejected.Add((full, DropRejection.Missing));
            }
            catch (UnauthorizedAccessException)
            {
                rejected.Add((full, DropRejection.AccessDenied));
            }
            catch (IOException)
            {
                rejected.Add((full, DropRejection.Missing));
            }
        }

        return new DropPlan(files, folders, rejected);
    }
}
