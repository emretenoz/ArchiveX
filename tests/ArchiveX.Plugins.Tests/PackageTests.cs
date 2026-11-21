using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using ArchiveX.Application.Plugins;
using ArchiveX.Tests.Support;

namespace ArchiveX.Plugins.Tests;

/// <summary>Static package inspection: traversal, bombs, layouts, integrity. No plugin code runs in any of these tests.</summary>
public sealed class PackageTests
{
    private static readonly byte[] Manifest = File.ReadAllBytes(Path.Combine(ManifestTests.RepositoryRoot(), "samples", "ArchiveX.Sample.MetadataClassifier", "archivex-plugin.json"));

    private static string Build(TestDirectory dir, params (string Name, byte[] Data)[] entries)
    {
        var path = dir.Combine(Guid.NewGuid().ToString("N") + ".axplugin");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, data) in entries)
        {
            using var stream = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
            stream.Write(data);
        }

        return path;
    }

    private static PluginPackageContents Inspect(string path) => PluginPackage.Inspect(path, TestContext.Current.CancellationToken);

    private static void Extract(string path, string staging, PluginPackageContents contents) => PluginPackage.Extract(path, staging, contents, TestContext.Current.CancellationToken);

    private static (string, byte[]) M => (PluginManifestParser.FileName, Manifest);

    private static (string, byte[]) Dll => ("ArchiveX.Sample.MetadataClassifier.dll", [0x4D, 0x5A, 1, 2, 3]);

    private static PackageError Refusal(string path)
    {
        var ex = Assert.Throws<PluginPackageException>(() => Inspect(path));
        return ex.Error;
    }

    [Fact]
    public void A_well_formed_package_is_inspected_with_hashes()
    {
        using var dir = new TestDirectory();
        var contents = Inspect(Build(dir, M, Dll, ("docs/README.md", "hi"u8.ToArray())));
        Assert.Equal(3, contents.Files.Count);
        Assert.Equal(64, contents.PackageSha256.Length);
        Assert.All(contents.Files, f => Assert.Equal(64, f.Sha256.Length));
        Assert.Equal(Manifest, contents.ManifestBytes);
    }

    [Theory]
    [InlineData("../evil.dll")]
    [InlineData("a/../../evil.dll")]
    [InlineData("/abs.dll")]
    [InlineData("C:/x.dll")]
    [InlineData("sub\\x.dll")]
    [InlineData("x.dll:ads")]
    [InlineData("CON.dll")]
    [InlineData("nul.txt")]
    [InlineData("com1/x.dll")]
    [InlineData("trailing./x.dll")]
    [InlineData("a/b/c/d/e.dll")]
    [InlineData("we ird.dll")]
    [InlineData("./x.dll")]
    public void Unsafe_entry_names_are_refused(string name)
    {
        using var dir = new TestDirectory();
        Assert.Equal(PackageError.UnsafeEntryName, Refusal(Build(dir, M, Dll, (name, [1]))));
    }

    [Theory]
    [InlineData("tool.exe")]
    [InlineData("script.ps1")]
    [InlineData("native.sys")]
    [InlineData("noext")]
    [InlineData("payload.bat")]
    public void Disallowed_file_types_are_refused(string name)
    {
        using var dir = new TestDirectory();
        Assert.Equal(PackageError.DisallowedFileType, Refusal(Build(dir, M, Dll, (name, [1]))));
    }

    [Fact]
    public void Case_insensitive_duplicates_are_refused()
    {
        using var dir = new TestDirectory();
        Assert.Equal(PackageError.DuplicateEntry, Refusal(Build(dir, M, Dll, ("archivex.sample.metadataclassifier.DLL", [1]))));
    }

    [Fact]
    public void A_package_carrying_the_sdk_is_refused()
    {
        using var dir = new TestDirectory();
        Assert.Equal(PackageError.BundlesSdk, Refusal(Build(dir, M, Dll, ("ArchiveX.Plugin.Abstractions.dll", [1]))));
    }

    [Fact]
    public void A_package_without_manifest_is_refused()
    {
        using var dir = new TestDirectory();
        Assert.Equal(PackageError.ManifestMissing, Refusal(Build(dir, Dll)));
    }

    [Fact]
    public void Too_many_entries_are_refused()
    {
        using var dir = new TestDirectory();
        var entries = Enumerable.Range(0, PluginPackage.MaxEntries + 1).Select(i => ($"f{i}.txt", new byte[] { 1 })).ToArray();
        Assert.Equal(PackageError.TooManyEntries, Refusal(Build(dir, [M, .. entries])));
    }

    [Fact]
    public void Decompression_bombs_are_refused_by_ratio_and_by_counted_size()
    {
        using var dir = new TestDirectory();
        Assert.Equal(PackageError.SuspiciousCompression, Refusal(Build(dir, M, Dll, ("zeros.txt", new byte[8 * 1024 * 1024]))));
        var big = new byte[PluginPackage.MaxEntryBytes + 1];
        Random.Shared.NextBytes(big);
        Assert.Equal(PackageError.EntryTooLarge, Refusal(Build(dir, M, Dll, ("big.txt", big))));
    }

    [Fact]
    public void Packages_that_expand_beyond_the_total_limit_are_refused()
    {
        using var dir = new TestDirectory();
        // Low-entropy data (4 random bits per byte): compresses about 2:1, so the package itself stays under its limit and no single
        // entry looks like a bomb, but the three entries together expand past the total limit.
        var part = new byte[24 * 1024 * 1024];
        Random.Shared.NextBytes(part);
        for (var i = 0; i < part.Length; i++)
        {
            part[i] &= 0x0F;
        }

        Assert.Equal(PackageError.ExpandsTooMuch, Refusal(Build(dir, M, Dll, ("a.txt", part), ("b.txt", part), ("c.txt", part))));
    }

    [Fact]
    public void Non_zip_files_and_oversized_manifests_are_refused()
    {
        using var dir = new TestDirectory();
        var notZip = dir.Combine("x.axplugin");
        File.WriteAllText(notZip, "plain text");
        Assert.Equal(PackageError.NotAZip, Refusal(notZip));
        Assert.Equal(PackageError.ManifestInvalid, Refusal(Build(dir, (PluginManifestParser.FileName, new byte[PluginManifestParser.MaxBytes + 10]), Dll)));
    }

    [Fact]
    public void Extraction_writes_only_inside_staging_and_verifies_every_byte()
    {
        using var dir = new TestDirectory();
        var package = Build(dir, M, Dll, ("lib/Dep.dll", [9, 9]));
        var contents = Inspect(package);
        var staging = dir.Combine("staging", "x");
        Extract(package, staging, contents);
        Assert.True(File.Exists(Path.Combine(staging, "lib", "Dep.dll")));
        Assert.Equal(3, Directory.GetFiles(staging, "*", SearchOption.AllDirectories).Length);
        PluginPackage.VerifyTree(staging, contents.Files);

        // A changed, added or missing file is detected.
        File.WriteAllBytes(Path.Combine(staging, "lib", "Dep.dll"), [9, 8]);
        Assert.Equal(PackageError.ContentChanged, Assert.Throws<PluginPackageException>(() => PluginPackage.VerifyTree(staging, contents.Files)).Error);
        File.WriteAllBytes(Path.Combine(staging, "lib", "Dep.dll"), [9, 9]);
        File.WriteAllText(Path.Combine(staging, "extra.dll"), "x");
        Assert.Equal(PackageError.ContentChanged, Assert.Throws<PluginPackageException>(() => PluginPackage.VerifyTree(staging, contents.Files)).Error);
    }

    [Fact]
    public void A_package_swapped_after_inspection_is_not_extracted()
    {
        using var dir = new TestDirectory();
        var package = Build(dir, M, Dll);
        var contents = Inspect(package);
        File.Copy(Build(dir, M, ("ArchiveX.Sample.MetadataClassifier.dll", [0x4D, 0x5A, 6, 6, 6])), package, overwrite: true);
        var staging = dir.Combine("staging2");
        Assert.Equal(PackageError.ContentChanged, Assert.Throws<PluginPackageException>(() => Extract(package, staging, contents)).Error);
        Assert.False(Directory.Exists(staging));
    }

    [Fact]
    public void A_junction_inside_an_installed_folder_is_refused()
    {
        using var dir = new TestDirectory();
        var package = Build(dir, M, Dll);
        var contents = Inspect(package);
        var staging = dir.Combine("staging3");
        Extract(package, staging, contents);
        var outside = dir.Combine("outside");
        Directory.CreateDirectory(outside);
        using (var mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{Path.Combine(staging, "link")}\" \"{outside}\"") { CreateNoWindow = true, UseShellExecute = false }))
        {
            mklink!.WaitForExit();
        }

        Assert.True(Directory.Exists(Path.Combine(staging, "link")));
        Assert.Equal(PackageError.ReparsePoint, Assert.Throws<PluginPackageException>(() => PluginPackage.VerifyTree(staging, contents.Files)).Error);
        Directory.Delete(Path.Combine(staging, "link"));
    }

    [Fact]
    public void Entry_names_normalize_to_forward_slash_paths() =>
        Assert.Equal("lib/Dep.dll", PluginPackage.NormalizeEntryName("lib/Dep.dll"));

    [Fact]
    public void The_example_packages_contain_only_their_manifest_and_assembly()
    {
        foreach (var package in new[] { PluginLab.ClassifierPackage, PluginLab.ExporterPackage })
        {
            var contents = Inspect(package);
            Assert.Equal(2, contents.Files.Count);
            Assert.Contains(contents.Files, f => f.Path == PluginManifestParser.FileName);
            Assert.DoesNotContain(contents.Files, f => f.Path.Contains("Abstractions", StringComparison.Ordinal));
            Assert.True(PluginManifestParser.Parse(contents.ManifestBytes).IsValid);
            Assert.Equal(new ContractRequirement(1, 0), PluginManifestParser.Parse(contents.ManifestBytes).Manifest!.Contract);
        }
    }
}
