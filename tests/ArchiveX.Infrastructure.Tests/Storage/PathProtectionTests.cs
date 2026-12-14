using ArchiveX.Application.Security;
using ArchiveX.Infrastructure.Paths;
using ArchiveX.Tests.Support;

namespace ArchiveX.Infrastructure.Tests.Storage;

/// <summary>ADR-165: ArchiveX's own folders and the system folders are recognised under any spelling. No real system folder is used.</summary>
public sealed class PathProtectionTests : IDisposable
{
    private readonly TestDirectory _dir = new();
    private readonly PathProtection _protection;

    public PathProtectionTests()
    {
        foreach (var folder in new[] { "appdata", "Windows", "Program Files", "Program Files (x86)", "ProgramData", "user", "local", "vault" })
        {
            Directory.CreateDirectory(_dir.Combine(folder));
        }

        _protection = new PathProtection(new AppPaths(_dir.Combine("appdata")),
            new SystemFolders(_dir.Combine("Windows"), _dir.Combine("Program Files"), _dir.Combine("Program Files (x86)"),
                _dir.Combine("ProgramData"), _dir.Combine("Users"), _dir.Combine("local")));
    }

    public void Dispose() => _dir.Dispose();

    private ProtectionKind Classify(string path) => _protection.Classify(path, _dir.Combine("vault"));

    [Theory]
    [InlineData(@"appdata", ProtectionKind.Owned)]
    [InlineData(@"appdata\library\archivex.db", ProtectionKind.Owned)]
    [InlineData(@"vault\ab\blob", ProtectionKind.Owned)]
    [InlineData(@"local\Packages\ArchiveX.Plugin.0123\data", ProtectionKind.Owned)]
    [InlineData(@"Windows\notepad.exe", ProtectionKind.Critical)]
    [InlineData(@"Program Files\App\a.dll", ProtectionKind.Critical)]
    [InlineData(@"Program Files (x86)\a.dll", ProtectionKind.Critical)]
    [InlineData(@"ProgramData\new file that does not exist.txt", ProtectionKind.Critical)]
    [InlineData(@"user\photo.jpg", ProtectionKind.None)]
    [InlineData(@"Windows.old-not\a.txt", ProtectionKind.None)]
    public void Folders_are_classified(string relative, ProtectionKind expected) => Assert.Equal(expected, Classify(_dir.Combine(relative)));

    [Theory]
    [InlineData(@"Q:\Recovery\x.wim", ProtectionKind.Critical)]
    [InlineData(@"Q:\System Volume Information\x", ProtectionKind.Critical)]
    [InlineData(@"Q:\pagefile.sys", ProtectionKind.Critical)]
    [InlineData(@"Q:\Photos\Recovery\x.jpg", ProtectionKind.None)]
    [InlineData(@"\\some-server\share\Boot\x", ProtectionKind.None)]
    [InlineData(@"\\localhost\Q$\Boot\x", ProtectionKind.Critical)]
    public void Drive_root_entries_are_critical(string path, ProtectionKind expected) => Assert.Equal(expected, Classify(path));

    [Fact]
    public void A_junction_into_a_protected_folder_is_protected()
    {
        FileLinks.CreateJunction(_dir.Combine("user", "shortcut"), _dir.Combine("Windows"));
        FileLinks.CreateJunction(_dir.Combine("user", "data"), _dir.Combine("appdata"));

        Assert.Equal(ProtectionKind.Critical, Classify(_dir.Combine("user", "shortcut", "a.txt")));
        Assert.Equal(ProtectionKind.Owned, Classify(_dir.Combine("user", "data", "settings.json")));
    }

    [Fact]
    public void A_long_path_prefix_does_not_change_the_answer() =>
        Assert.Equal(ProtectionKind.Critical, Classify(@"\\?\" + _dir.Combine("Windows", "a.txt")));

    [Fact]
    public void A_loopback_share_of_a_protected_folder_is_protected()
    {
        var full = _dir.Combine("Windows");
        var unc = @"\\localhost\" + full[0] + "$" + full[2..];
        Assert.SkipUnless(Directory.Exists(unc), "The administrative share of this drive is not reachable.");

        Assert.Equal(ProtectionKind.Critical, Classify(unc + @"\a.txt"));
    }
}
