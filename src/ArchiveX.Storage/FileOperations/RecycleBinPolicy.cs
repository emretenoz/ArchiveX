using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;
using Microsoft.Win32;

namespace ArchiveX.Storage.FileOperations;

/// <summary>Where a Recycle Bin setting is read: the user's settings (HKCU) or the machine's (HKLM, for example Group Policy).</summary>
public enum RecycleSettingsScope
{
    User,
    Machine,
}

/// <summary>
/// Check #2 (CHECK2-024): "ArchiveX never deletes permanently" must not depend on a shell prompt. Windows can be set to delete files
/// immediately on a drive (Recycle Bin properties: "Don't move files to the Recycle Bin"), a policy can switch the Recycle Bin off, and a
/// file larger than the drive's Recycle Bin is deleted instead of recycled. In those cases ArchiveX does not ask the shell at all: the
/// row is skipped ("no Recycle Bin") and nothing is deleted. Read-only: ArchiveX never changes these settings.
/// <para>Check #2 final re-audit (RA-06): the machine-wide policy (HKLM) is read as well as the user's; settings that cannot be read are
/// a refusal, not a "go ahead"; a drive whose Recycle Bin size was never set is measured against the smallest default; and after the
/// shell reports success, <see cref="InRecycleBin"/> confirms that the file really is in the Recycle Bin.</para>
/// </summary>
public sealed class RecycleBinPolicy
{
    private const string BitBucket = @"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket";
    private const string Policies = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";

    /// <summary>The smallest share of a drive Windows gives its Recycle Bin by default (5 %), used when no size was ever set.</summary>
    private const int DefaultCapacityPercent = 5;

    private readonly Func<RecycleSettingsScope, string, string, int?> _read;

    private static long _recordReads;

    /// <summary>How many <c>$I</c> records were read from disk so far (tests: the post-check must not re-read the whole bin per file).</summary>
    internal static long RecordReads => Interlocked.Read(ref _recordReads);

    /// <param name="readDword">(key below HKCU, value name) → DWORD or null. Tests pass a fake; the default reads the registry.</param>
    public RecycleBinPolicy(Func<string, string, int?>? readDword = null)
        : this(readDword is null ? ReadRegistry : (hive, key, name) => hive == RecycleSettingsScope.User ? readDword(key, name) : null)
    {
    }

    /// <param name="read">(hive, key, value name) → DWORD or null; throws <see cref="UnauthorizedAccessException"/> when unreadable.</param>
    public RecycleBinPolicy(Func<RecycleSettingsScope, string, string, int?> read) => _read = read ?? throw new ArgumentNullException(nameof(read));

    /// <summary>
    /// Why a file of <paramref name="size"/> bytes on the volume <paramref name="volumeGuid"/> (of <paramref name="volumeTotalBytes"/>,
    /// when known) would not be recycled, or null.
    /// </summary>
    public string? Refusal(string? volumeGuid, long size, long? volumeTotalBytes = null)
    {
        try
        {
            if (Either(Policies, "NoRecycleFiles") == 1)
            {
                return "the Recycle Bin is turned off by policy";
            }

            // Group Policy "Maximum allowed Recycle Bin size" (percent of the drive), machine or user.
            if (volumeTotalBytes is long total && Either(Policies, "RecycleBinSize") is int percent and >= 0 && size > total / 100 * percent)
            {
                return "the file is larger than the Recycle Bin size set by policy";
            }

            if (volumeGuid is { Length: > 0 })
            {
                var key = BitBucket + @"\Volume\" + volumeGuid;
                if (_read(RecycleSettingsScope.User, key, "NukeOnDelete") == 1 || _read(RecycleSettingsScope.Machine, BitBucket, "NukeOnDelete") == 1)
                {
                    return "Windows deletes files on this drive immediately instead of recycling them";
                }

                if (_read(RecycleSettingsScope.User, key, "MaxCapacity") is int megabytes)
                {
                    if (megabytes > 0 && size > (long)megabytes * 1024 * 1024)
                    {
                        return "the file is larger than this drive's Recycle Bin";
                    }
                }
                else if (volumeTotalBytes is long whole && size > whole / 100 * DefaultCapacityPercent)
                {
                    // No size was ever set for this drive's Recycle Bin: Windows uses a default share of the drive, at least 5 %.
                    return "the file may be larger than this drive's Recycle Bin";
                }
            }
            else if (Either(BitBucket, "NukeOnDelete") == 1)
            {
                return "Windows deletes files immediately instead of recycling them";
            }

            return null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return "the Recycle Bin settings could not be read, so ArchiveX does not rely on them";
        }
    }

    private int? Either(string key, string name) => _read(RecycleSettingsScope.Machine, key, name) ?? _read(RecycleSettingsScope.User, key, name);

    private static int? ReadRegistry(RecycleSettingsScope scope, string key, string name)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            using var root = RegistryKey.OpenBaseKey(scope == RecycleSettingsScope.Machine ? RegistryHive.LocalMachine : RegistryHive.CurrentUser, RegistryView.Default);
            using var k = root.OpenSubKey(key, writable: false);
            return k?.GetValue(name) is int value ? value : null;
        }
        catch (System.Security.SecurityException ex)
        {
            throw new UnauthorizedAccessException("A Recycle Bin setting could not be read.", ex);
        }
    }

    /// <summary>
    /// RA-06 post-check: true when the Recycle Bin of the drive holds <paramref name="originalPath"/>, deleted at or after
    /// <paramref name="sinceUtc"/>. Windows records each recycled file in a <c>$I…</c> file (version 2: header, size, deletion time,
    /// original path) beside its <c>$R…</c> content; both must be there. <paramref name="binFolder"/> is the user's folder on the
    /// file's volume (<see cref="UserBinFolderOn"/>); without it, the folder on the path's drive root is used.
    /// <para>Safety re-audit (reviewer, RA-06): a record is read from disk once and remembered by its full path, size and write time, so
    /// a large Recycle Bin is not read in full again for every recycled file; a changed entry (a name reused after the bin was emptied)
    /// is read again.</para>
    /// </summary>
    public static bool InRecycleBin(string originalPath, DateTime sinceUtc, string? binFolder = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(originalPath);
        var full = Path.GetFullPath(originalPath);
        binFolder ??= Path.GetPathRoot(full) is { Length: > 0 } root ? UserBinFolderOn(root) : null;
        if (binFolder is null || !Directory.Exists(binFolder))
        {
            return false;
        }

        try
        {
            foreach (var info in new DirectoryInfo(binFolder).EnumerateFiles("$I*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true }))
            {
                if (RecordOf(info) is { } r && r.DeletedUtc >= sinceUtc.AddSeconds(-2)
                    && string.Equals(r.OriginalPath, full, StringComparison.OrdinalIgnoreCase)
                    && Path.Exists(Path.Combine(binFolder, "$R" + info.Name[2..])))
                {
                    return true;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        return false;
    }

    /// <summary>
    /// The user's Recycle Bin folder on the volume mounted at <paramref name="volumeRoot"/>: a drive root, or a mount point folder (a
    /// volume mounted in a folder has its own <c>$Recycle.Bin</c> there, not on the drive that holds the folder).
    /// </summary>
    public static string? UserBinFolderOn(string volumeRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(volumeRoot);
        if (!OperatingSystem.IsWindows() || System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value is not { } sid)
        {
            return null;
        }

        return Path.Combine(volumeRoot, "$Recycle.Bin", sid);
    }

    private const int MaxRemembered = 100_000;

    private static readonly ConcurrentDictionary<string, (long Length, DateTime WriteUtc, DateTime DeletedUtc, string OriginalPath)> Remembered =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A <c>$I</c> record: from memory while its entry (size, write time) is unchanged, otherwise read from disk.</summary>
    private static (DateTime DeletedUtc, string OriginalPath)? RecordOf(FileInfo info)
    {
        var length = info.Length;
        var write = info.LastWriteTimeUtc;
        if (Remembered.TryGetValue(info.FullName, out var known) && known.Length == length && known.WriteUtc == write)
        {
            return (known.DeletedUtc, known.OriginalPath);
        }

        if (ReadInfo(info.FullName) is not { } record)
        {
            return null; // unreadable now: not remembered, read again next time
        }

        if (Remembered.Count >= MaxRemembered)
        {
            Remembered.Clear();
        }

        Remembered[info.FullName] = (length, write, record.DeletedUtc, record.OriginalPath);
        return record;
    }

    /// <summary>Reads a <c>$I</c> record (version 1: fixed 520-byte path; version 2: length-prefixed path).</summary>
    internal static (DateTime DeletedUtc, string OriginalPath)? ReadInfo(string path)
    {
        Interlocked.Increment(ref _recordReads);
        byte[] data;
        try
        {
            var length = new FileInfo(path).Length;
            if (length is < 24 or > 70_000)
            {
                return null;
            }

            data = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        var version = BinaryPrimitives.ReadInt64LittleEndian(data);
        var deleted = DateTime.FromFileTimeUtc(Math.Max(0, BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(16))));
        string original;
        if (version == 2 && data.Length >= 28)
        {
            var chars = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(24));
            if (chars <= 0 || 28 + (long)chars * 2 > data.Length)
            {
                return null;
            }

            original = Encoding.Unicode.GetString(data, 28, chars * 2).TrimEnd('\0');
        }
        else if (version == 1 && data.Length >= 24 + 520)
        {
            original = Encoding.Unicode.GetString(data, 24, 520).TrimEnd('\0');
        }
        else
        {
            return null;
        }

        return (deleted, original);
    }
}
