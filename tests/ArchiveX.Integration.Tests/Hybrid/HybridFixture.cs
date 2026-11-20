using System.Diagnostics;
using System.Security.Cryptography;
using ArchiveX.Indexing;
using ArchiveX.Storage;
using ArchiveX.Tests.Support;

namespace ArchiveX.Integration.Tests.Hybrid;

/// <summary>Helpers for hybrid-storage tests. Every file is generated inside an isolated test directory.</summary>
internal static class HybridFixture
{
    public static Task<TestLibrary> CreateLibraryAsync() =>
        TestLibrary.CreateAsync(s => s.AddArchiveXStorage().AddArchiveXIndexing());

    /// <summary>Phase 15: a library whose storage checks go through <paramref name="inspector"/> (simulated drives and shares).</summary>
    public static Task<TestLibrary> CreateLibraryAsync(ScriptedStorageInspector inspector) =>
        TestLibrary.CreateAsync(s => ScriptedStorageInspector.Register(s.AddArchiveXStorage().AddArchiveXIndexing(), inspector));

    public static string WriteFile(string path, int size, int seed = 1)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        File.WriteAllBytes(path, data);
        return path;
    }

    /// <summary>Content hash, size and timestamps of every file under <paramref name="root"/>.</summary>
    public static SortedDictionary<string, string> Snapshot(string root)
    {
        var result = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(root, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }))
        {
            var info = new FileInfo(file);
            result[file] = $"{Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)))}|{info.Length}|{info.LastWriteTimeUtc.Ticks}|{info.CreationTimeUtc.Ticks}|{info.Attributes}";
        }

        return result;
    }

    public static void RunCmd(string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", "/c " + arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"cmd {arguments} failed: {process.StandardError.ReadToEnd()}{process.StandardOutput.ReadToEnd()}");
        }
    }
}
