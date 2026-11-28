using Microsoft.Win32;

namespace ArchiveX.Storage.FileOperations;

/// <summary>
/// Check #2 (CHECK2-024): "ArchiveX never deletes permanently" must not depend on a shell prompt. Windows can be set to delete files
/// immediately on a drive (Recycle Bin properties: "Don't move files to the Recycle Bin"), a policy can switch the Recycle Bin off, and a
/// file larger than the drive's Recycle Bin is deleted instead of recycled. In those cases ArchiveX does not ask the shell at all: the
/// row is skipped ("no Recycle Bin") and nothing is deleted. Read-only: ArchiveX never changes these settings.
/// </summary>
public sealed class RecycleBinPolicy
{
    private const string BitBucket = @"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket";
    private const string Policies = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";

    private readonly Func<string, string, int?> _readDword;

    /// <param name="readDword">(key below HKCU, value name) → DWORD or null. Tests pass a fake; the default reads the registry.</param>
    public RecycleBinPolicy(Func<string, string, int?>? readDword = null) => _readDword = readDword ?? ReadCurrentUser;

    /// <summary>Why a file of <paramref name="size"/> bytes on the volume <paramref name="volumeGuid"/> would not be recycled, or null.</summary>
    public string? Refusal(string? volumeGuid, long size)
    {
        if (_readDword(Policies, "NoRecycleFiles") == 1)
        {
            return "the Recycle Bin is turned off by policy";
        }

        if (volumeGuid is { Length: > 0 })
        {
            var key = BitBucket + @"\Volume\" + volumeGuid;
            if (_readDword(key, "NukeOnDelete") == 1)
            {
                return "Windows deletes files on this drive immediately instead of recycling them";
            }

            if (_readDword(key, "MaxCapacity") is int megabytes and > 0 && size > (long)megabytes * 1024 * 1024)
            {
                return "the file is larger than this drive's Recycle Bin";
            }
        }
        else if (_readDword(BitBucket, "NukeOnDelete") == 1)
        {
            return "Windows deletes files immediately instead of recycling them";
        }

        return null;
    }

    private static int? ReadCurrentUser(string key, string name)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(key, writable: false);
            return k?.GetValue(name) is int value ? value : null;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }
}
