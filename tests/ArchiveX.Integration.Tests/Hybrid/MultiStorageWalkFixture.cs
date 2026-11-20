using ArchiveX.Application.Sources;
using ArchiveX.Infrastructure.Paths;
using ArchiveX.Tests.Support;

namespace ArchiveX.Integration.Tests.Hybrid;

/// <summary>
/// Opt-in seed for the Phase 15 real-app walkthrough (ARCHIVEX_STORAGE_WALK = an empty folder below %TEMP%). Creates synthetic files
/// in three "storages" and a data folder whose catalog has them registered and scanned: a local folder, a "USB" folder reached
/// through a session-local drive letter (ARCHIVEX_STORAGE_WALK_LETTER, mapped by the walk script with <c>subst</c>, removed by it
/// afterwards) and a "NAS" folder reached through the loopback administrative share. Nothing outside that folder is touched.
/// </summary>
public class MultiStorageWalkFixture
{
    [Fact]
    public async Task Seed()
    {
        var root = Environment.GetEnvironmentVariable("ARCHIVEX_STORAGE_WALK");
        var letter = Environment.GetEnvironmentVariable("ARCHIVEX_STORAGE_WALK_LETTER");
        Assert.SkipWhen(string.IsNullOrEmpty(root) || string.IsNullOrEmpty(letter),
            "Opt-in Phase 15 walkthrough seed: set ARCHIVEX_STORAGE_WALK to an empty folder under %TEMP% and ARCHIVEX_STORAGE_WALK_LETTER to a mapped letter.");
        var full = Path.GetFullPath(root!);
        Assert.StartsWith(Path.GetTempPath(), full, StringComparison.OrdinalIgnoreCase);

        var local = Path.Combine(full, "Yerel Arşiv");
        var usbTarget = Path.Combine(full, "usb-volume");
        var nas = Path.Combine(full, "nas-share", "Filmler");
        for (var i = 0; i < 1500; i++)
        {
            HybridFixture.WriteFile(Path.Combine(local, $"klasör-{i / 50:00}", $"belge-{i:0000}.txt"), 200 + i % 50, i);
        }

        HybridFixture.WriteFile(Path.Combine(usbTarget, "Fotoğraflar", "tatil-2024.jpg"), 4000, 1);
        HybridFixture.WriteFile(Path.Combine(usbTarget, "Fotoğraflar", "kış.png"), 3000, 2);
        HybridFixture.WriteFile(Path.Combine(usbTarget, "Belgeler", "rapor.pdf"), 2000, 3);
        HybridFixture.WriteFile(Path.Combine(nas, "film-1.mp4"), 6000, 4);
        HybridFixture.WriteFile(Path.Combine(nas, "film-2.mkv"), 5000, 5);

        var usb = $@"{letter}:\";
        Assert.True(Directory.Exists(usb), "Map the letter first: subst " + letter + ": \"" + usbTarget + "\"");
        var unc = LoopbackShare.ToUnc(nas);
        Assert.SkipWhen(unc is null, LoopbackShare.SkipReason);

        using var dir = new TestDirectory();
        using var lib = await TestLibrary.CreateAsync(dir, s => s.AddArchiveXIndexingForWalk());
        var sources = lib.Get<ISourceService>();
        var scanner = lib.Get<IFolderScanner>();
        foreach (var (path, name) in new[] { (local, "Yerel Arşiv"), (usb, "USB Bellek"), (unc!, "NAS Filmler") })
        {
            var source = await sources.RegisterAsync(path, name, TestContext.Current.CancellationToken);
            await scanner.ScanAsync(source.Id, null, TestContext.Current.CancellationToken);
        }

        var paths = lib.Paths;
        lib.CloseKeepingFiles();
        var data = Path.Combine(full, "data");
        CopyDirectory(paths.Root, data);
        Assert.True(File.Exists(new AppPaths(data).DatabaseFile));
    }

    private static void CopyDirectory(string from, string to)
    {
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }
}

internal static class WalkServices
{
    public static Microsoft.Extensions.DependencyInjection.IServiceCollection AddArchiveXIndexingForWalk(this Microsoft.Extensions.DependencyInjection.IServiceCollection services) =>
        ArchiveX.Indexing.DependencyInjection.AddArchiveXIndexing(ArchiveX.Storage.DependencyInjection.AddArchiveXStorage(services));
}
