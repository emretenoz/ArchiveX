using ArchiveX.Application.FileOperations;
using ArchiveX.Application.Security;
using ArchiveX.Domain.Library;

namespace ArchiveX.Application.Tests;

public sealed class Check2AuditTests
{
    private static void Log(string text) => TestContext.Current.TestOutputHelper?.WriteLine(text);

    [Theory]
    [InlineData(@"\\./GLOBALROOT/Device/HarddiskVolume1/x")]
    [InlineData(@"\/.\GLOBALROOT\Device\HarddiskVolume1\x")]
    [InlineData(@"/\.\pipe\x")]
    [InlineData(@"\\?\UNC\.\GLOBALROOT\Device\HarddiskVolume1\x")]
    [InlineData(@"\\.\GLOBALROOT\Device\HarddiskVolume1\x")]
    public void Device_namespace_paths_are_refused(string path)
    {
        var check = PathPolicy.Check(path);
        Log($"{path} -> valid={check.IsValid} problem={check.Problem} full={check.FullPath}");
        Assert.False(check.IsValid);
    }

    [Fact]
    public void A_name_ending_in_a_no_break_space_is_not_folded_onto_its_neighbour()
    {
        var a = @"C:\A\x.txt";
        var b = "C:\\A\\x.txt\u00A0";
        var check = PathPolicy.Check(b);
        Log($"check valid={check.IsValid} problem={check.Problem} full=[{check.FullPath}] keyA=[{PathKey.From(a)}] keyB=[{PathKey.From(b)}]");
        Assert.NotEqual(PathKey.From(a), PathKey.From(b));
    }

    [Theory]
    [InlineData("README", "{name}.cmd")]
    [InlineData("notes", "{name}.bat")]
    public void A_rename_template_cannot_give_an_extensionless_file_an_executable_extension(string file, string template)
    {
        var spec = new RenameSpec { Template = template };
        var name = RenameTemplate.Parse(template).Apply(spec, new RenameInput(file, "folder", null, null, null, null, 1));
        Log($"{file} with {template} -> {name}; IsSafeName={PathPolicy.IsSafeName(name!)}");
        Assert.False(PathPolicy.IsSafeName(name!) && Path.GetExtension(name) != Path.GetExtension(file));
    }
}
