using System.Diagnostics;

namespace ArchiveX.Tests.Support;

/// <summary>
/// Creates directory junctions and symbolic links for security tests. Junctions need no privilege; symbolic links need
/// Developer Mode or elevation, so <see cref="TryCreateFileSymlink"/> reports whether it worked and tests skip otherwise.
/// Links are only ever created inside a <see cref="TestDirectory"/>.
/// </summary>
public static class FileLinks
{
    public const string SymlinkSkipReason = "Creating symbolic links needs Developer Mode or elevation on this machine.";

    public static void CreateJunction(string link, string target)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe")
        {
            ArgumentList = { "/c", "mklink", "/J", link, target },
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        process.WaitForExit();
        if (process.ExitCode != 0 || !Directory.Exists(link))
        {
            throw new InvalidOperationException($"mklink /J failed: {process.StandardError.ReadToEnd()}{process.StandardOutput.ReadToEnd()}");
        }
    }

    public static bool TryCreateFileSymlink(string link, string target)
    {
        try
        {
            File.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>SHA-256, size and timestamps of every file below <paramref name="root"/> (links not followed).</summary>
    public static IReadOnlyDictionary<string, string> Fingerprint(string root)
    {
        var result = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(root, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
        {
            var info = new FileInfo(file);
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
            result[Path.GetRelativePath(root, file)] =
                $"{hash}|{info.Length}|{info.LastWriteTimeUtc.Ticks}|{info.CreationTimeUtc.Ticks}|{info.Attributes}";
        }

        return result;
    }
}
