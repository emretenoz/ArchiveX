using System.Security.Cryptography;
using System.Text.Json;
using ArchiveX.Tests.Support;

namespace ArchiveX.Integration.Tests.Release;

/// <summary>
/// Exercises the PowerShell release scripts: failures must surface as nonzero exit codes, never be swallowed; paths with
/// spaces must work; CI artifact verification must catch tampering. No package is built here (that is the release
/// pipeline itself); everything runs in isolated temp directories.
/// </summary>
public sealed class ReleaseScriptTests : IDisposable
{
    private readonly TestDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    private static string Sha(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    /// <summary>A plausible artifact folder (fake .msix bytes) under a path that contains spaces.</summary>
    private string CreateArtifacts()
    {
        var dir = _dir.Combine("release artifacts", "0.1.0-preview");
        Directory.CreateDirectory(dir);
        var msix = Path.Combine(dir, "ArchiveX_0.1.0.0_x64_unsigned.msix");
        File.WriteAllBytes(msix, [1, 2, 3, 4, 5]);
        File.WriteAllText(Path.Combine(dir, "RELEASE_NOTES.md"), "# ArchiveX 0.1.0-preview\n");
        var hashes = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["ArchiveX_0.1.0.0_x64_unsigned.msix"] = Sha(msix),
            ["RELEASE_NOTES.md"] = Sha(Path.Combine(dir, "RELEASE_NOTES.md")),
        };
        var manifest = new
        {
            formatVersion = 1,
            product = "ArchiveX",
            version = "0.1.0-preview",
            packageVersion = "0.1.0.0",
            publisher = "CN=ArchiveX Development",
            packageFamilyName = PackageIdentity.FamilyName("ArchiveX", "CN=ArchiveX Development"),
            signing = "unsigned",
            artifacts = hashes.Select(h => new { name = h.Key, sha256 = h.Value }).ToArray(),
        };
        File.WriteAllText(Path.Combine(dir, "release-manifest.json"), JsonSerializer.Serialize(manifest));
        hashes["release-manifest.json"] = Sha(Path.Combine(dir, "release-manifest.json"));
        File.WriteAllLines(Path.Combine(dir, "SHA256SUMS.txt"), hashes.Select(h => $"{h.Value} *{h.Key}"));
        return dir;
    }

    [Fact]
    public void Artifact_verification_accepts_a_consistent_folder_with_spaces_in_its_path()
    {
        var result = PowerShellRunner.RunScript("Test-ArchiveXReleaseArtifacts.ps1", "-Directory", CreateArtifacts());

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Contains("Artifacts verified", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Artifact_verification_detects_a_modified_package()
    {
        var dir = CreateArtifacts();
        File.WriteAllBytes(Path.Combine(dir, "ArchiveX_0.1.0.0_x64_unsigned.msix"), [9, 9, 9]);

        var result = PowerShellRunner.RunScript("Test-ArchiveXReleaseArtifacts.ps1", "-Directory", dir);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Checksum mismatch", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Artifact_verification_detects_missing_and_unlisted_files()
    {
        var dir = CreateArtifacts();
        File.Delete(Path.Combine(dir, "RELEASE_NOTES.md"));
        File.WriteAllText(Path.Combine(dir, "extra.dll"), "planted");

        var result = PowerShellRunner.RunScript("Test-ArchiveXReleaseArtifacts.ps1", "-Directory", dir);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Listed but missing: RELEASE_NOTES.md", result.Output, StringComparison.Ordinal);
        Assert.Contains("Unlisted file: extra.dll", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Artifact_verification_detects_an_inconsistent_release_manifest()
    {
        var dir = CreateArtifacts();
        var manifestPath = Path.Combine(dir, "release-manifest.json");
        File.WriteAllText(manifestPath, File.ReadAllText(manifestPath).Replace("\"0.1.0.0\"", "\"0.2.0.0\"", StringComparison.Ordinal));
        var sums = File.ReadAllLines(Path.Combine(dir, "SHA256SUMS.txt"))
            .Select(l => l.EndsWith("*release-manifest.json", StringComparison.Ordinal) ? $"{Sha(manifestPath)} *release-manifest.json" : l);
        File.WriteAllLines(Path.Combine(dir, "SHA256SUMS.txt"), sums);

        var result = PowerShellRunner.RunScript("Test-ArchiveXReleaseArtifacts.ps1", "-Directory", dir);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("does not match version", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Artifact_verification_fails_for_a_missing_folder()
    {
        var result = PowerShellRunner.RunScript("Test-ArchiveXReleaseArtifacts.ps1", "-Directory", _dir.Combine("does not exist"));

        Assert.Equal(1, result.ExitCode);
    }

    [Fact]
    public void Package_verification_fails_for_a_missing_or_wrong_file()
    {
        var missing = PowerShellRunner.RunScript("Test-ArchiveXPackage.ps1", "-Path", _dir.Combine("no such.msix"));
        var text = _dir.Combine("not a package.txt");
        File.WriteAllText(text, "x");
        var wrong = PowerShellRunner.RunScript("Test-ArchiveXPackage.ps1", "-Path", text);

        Assert.Equal(1, missing.ExitCode);
        Assert.Contains("Package not found", missing.Output, StringComparison.Ordinal);
        Assert.Equal(1, wrong.ExitCode);
        Assert.Contains("Not an .msix file", wrong.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Signing_refuses_invalid_input_without_touching_the_file()
    {
        var package = _dir.Combine("pkg with space.msix");
        File.WriteAllBytes(package, [1, 2, 3]);

        var badThumbprint = PowerShellRunner.RunScript("Sign-ArchiveXPackage.ps1", "-Path", package, "-Thumbprint", "not-a-thumbprint");
        var unknownCert = PowerShellRunner.RunScript("Sign-ArchiveXPackage.ps1", "-Path", package, "-Thumbprint", new string('0', 40));

        Assert.Equal(1, badThumbprint.ExitCode);
        Assert.Contains("40 hexadecimal", badThumbprint.Output, StringComparison.Ordinal);
        Assert.Equal(1, unknownCert.ExitCode);
        Assert.Contains("No certificate", unknownCert.Output, StringComparison.Ordinal);
        Assert.Equal([1, 2, 3], File.ReadAllBytes(package));
    }

    [Theory]
    [InlineData("1.2", "", "0")]
    [InlineData("1.2.3", "", "65536")]
    [InlineData("70000.0.0", "", "0")]
    [InlineData("01.2.3", "", "0")]
    [InlineData("1.2.3", "pre view", "0")]
    public void Release_pipeline_rejects_invalid_version_overrides_before_building(string prefix, string suffix, string revision)
    {
        string[] args = ["-VersionPrefix", prefix, "-PackageRevision", revision, "-OutputDirectory", _dir.Combine("out"), "-SkipTests"];
        if (suffix.Length > 0)
        {
            args = [.. args, "-VersionSuffix", suffix];
        }

        var result = PowerShellRunner.RunScript("Build-ArchiveXRelease.ps1", args);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("RELEASE FAILED at 'resolve version'", result.Output, StringComparison.Ordinal);
        Assert.False(Directory.Exists(_dir.Combine("out")));
    }

    [Fact]
    public void Release_pipeline_refuses_a_non_empty_output_directory()
    {
        var output = _dir.Combine("existing out");
        Directory.CreateDirectory(output);
        File.WriteAllText(Path.Combine(output, "keep.txt"), "user file");

        var result = PowerShellRunner.RunScript("Build-ArchiveXRelease.ps1", "-OutputDirectory", output, "-SkipTests");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Output directory is not empty", result.Output, StringComparison.Ordinal);
        Assert.Equal("user file", File.ReadAllText(Path.Combine(output, "keep.txt")));
    }

    /// <summary>Check #2 (CHECK2-029, AUD-024): -Force removes only earlier release artifacts; any other file stops the build untouched.</summary>
    [Fact]
    public void Force_removes_old_artifacts_but_refuses_and_keeps_unrelated_files()
    {
        var output = _dir.Combine("forced out");
        Directory.CreateDirectory(output);
        File.WriteAllText(Path.Combine(output, "release-manifest.json"), "{}");
        File.WriteAllText(Path.Combine(output, "ArchiveX_0.0.1.0_x64_unsigned.msix"), "old");
        File.WriteAllText(Path.Combine(output, "keep.txt"), "user file");

        var result = PowerShellRunner.RunScript("Build-ArchiveXRelease.ps1", "-OutputDirectory", output, "-SkipTests", "-Force", "-AllowDirty");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("not release artifacts: keep.txt", result.Output, StringComparison.Ordinal);
        Assert.Equal("user file", File.ReadAllText(Path.Combine(output, "keep.txt")));
        // Refused before anything was removed (independent review, round 2): the earlier artifacts are still there too.
        Assert.True(File.Exists(Path.Combine(output, "release-manifest.json")));
        Assert.True(File.Exists(Path.Combine(output, "ArchiveX_0.0.1.0_x64_unsigned.msix")));
    }

    [Fact]
    public void Version_policy_is_read_from_directory_build_props()
    {
        var result = PowerShellRunner.RunWithModule("$v = Get-ArchiveXVersionInfo; Write-Output \"$($v.Semantic)|$($v.PackageVersion)|$($v.IsPreRelease)\"");

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Contains("0.2.0-preview|0.2.0.0|True", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Script_package_family_name_matches_the_reference_algorithm()
    {
        var result = PowerShellRunner.RunWithModule(
            "Write-Output (Get-PackageFamilyName -Name ArchiveX -Publisher 'CN=ArchiveX Development'); " +
            "Write-Output (Get-PackagePublisherId -Publisher 'CN=Microsoft Corporation, O=Microsoft Corporation, L=Redmond, S=Washington, C=US')");

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Contains(PackageIdentity.FamilyName("ArchiveX", "CN=ArchiveX Development"), result.Output, StringComparison.Ordinal);
        Assert.Contains("8wekyb3d8bbwe", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Manifest_policy_accepts_the_repository_manifest()
    {
        var manifest = Path.Combine(RepositoryLayout.Root, "src", "ArchiveX.App", "Package.appxmanifest").Replace("'", "''", StringComparison.Ordinal);
        var result = PowerShellRunner.RunWithModule(
            $"$p = Test-ArchiveXManifestXml -ManifestPath '{manifest}' -ExpectedVersion '0.2.0.0' -ExpectedPublisher 'CN=ArchiveX Development'; " +
            "if ($p.Count) { $p | ForEach-Object { Write-Output $_ }; throw 'problems' }");

        Assert.True(result.ExitCode == 0, result.Output);
    }

    [Theory]
    [InlineData("<rescap:Capability Name=\"runFullTrust\" />", "<rescap:Capability Name=\"runFullTrust\" /><rescap:Capability Name=\"broadFileSystemAccess\" />", "broadFileSystemAccess")]
    [InlineData("<desktop6:FileSystemWriteVirtualization>disabled</desktop6:FileSystemWriteVirtualization>", "", "FileSystemWriteVirtualization")]
    [InlineData("ProcessorArchitecture=\"x64\"", "ProcessorArchitecture=\"x86\"", "ProcessorArchitecture")]
    [InlineData("Version=\"0.2.0.0\"", "Version=\"0.2.0\"", "four-part")]
    [InlineData("MinVersion=\"10.0.19041.0\"", "MinVersion=\"10.0.17763.0\"", "MinVersion")]
    [InlineData("</uap:VisualElements>", "</uap:VisualElements><Extensions><uap:Extension Category=\"windows.protocol\" /></Extensions>", "Unexpected application extension")]
    public void Manifest_policy_rejects_unsafe_changes(string find, string replace, string expectedProblem)
    {
        var source = File.ReadAllText(Path.Combine(RepositoryLayout.Root, "src", "ArchiveX.App", "Package.appxmanifest"));
        Assert.Contains(find, source, StringComparison.Ordinal);
        var mutated = _dir.Combine("mutated manifest.xml");
        File.WriteAllText(mutated, source.Replace(find, replace, StringComparison.Ordinal));

        var result = PowerShellRunner.RunWithModule(
            $"$p = Test-ArchiveXManifestXml -ManifestPath '{mutated.Replace("'", "''", StringComparison.Ordinal)}'; " +
            "$p | ForEach-Object { Write-Output $_ }; if ($p.Count) { throw 'problems' }");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains(expectedProblem, result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Forbidden_content_scan_finds_signing_material_and_user_data()
    {
        var root = _dir.Combine("package root");
        Directory.CreateDirectory(Path.Combine(root, "sub dir"));
        File.WriteAllText(Path.Combine(root, "ArchiveX.exe"), "x");
        File.WriteAllText(Path.Combine(root, "sub dir", "signing.pfx"), "x");
        File.WriteAllText(Path.Combine(root, "archivex.db"), "x");
        File.WriteAllText(Path.Combine(root, "settings.json"), "x");

        var result = PowerShellRunner.RunWithModule(
            $"Test-ForbiddenPackageContent -PackageRoot '{root.Replace("'", "''", StringComparison.Ordinal)}' | ForEach-Object {{ Write-Output \"FOUND:$_\" }}");

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Contains("FOUND:sub dir\\signing.pfx", result.Output, StringComparison.Ordinal);
        Assert.Contains("FOUND:archivex.db", result.Output, StringComparison.Ordinal);
        Assert.Contains("FOUND:settings.json", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("FOUND:ArchiveX.exe", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Development_certificate_is_never_written_into_the_repository()
    {
        var result = PowerShellRunner.RunScript("New-ArchiveXDevCertificate.ps1", "-PublicCertificatePath", Path.Combine(RepositoryLayout.Root, "certs"));

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("inside the repository", result.Output, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(RepositoryLayout.Root, "certs")));
    }
}
