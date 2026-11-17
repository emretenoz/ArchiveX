using ArchiveX.Application.Diagnostics;

namespace ArchiveX.Application.Tests.Security;

/// <summary>
/// Phase 9 finding F-03 (medium): the redacted diagnostic export replaced only the known root of a path, so the folder and
/// file names below it (and blob hashes) were exported although ADR-052 promises file names are omitted unless the user opts in.
/// </summary>
public class RedactionTests
{
    private const string Data = @"C:\Users\Ayşe\AppData\Local\ArchiveX";

    private static DiagnosticRedactor Redactor(bool absolute = false) => new(
        [(Data + @"\logs", @"<data>\logs"), (Data, "<data>"), (@"D:\Kasa", "<vault>"), (@"E:\Fotoğraflar", "<source-1>"), (@"C:\Users\Ayşe", "%USERPROFILE%")],
        absolute, "Ayşe");

    [Theory]
    [InlineData(@"The file 'C:\Users\Ayşe\Gizli Proje\plan.docx' cannot be read", @"The file '%USERPROFILE%\<path>' cannot be read")]
    [InlineData(@"C:\Users\Ayşe\Documents\Boşanma\dilekçe.pdf", @"%USERPROFILE%\Documents\<path>")]
    [InlineData(@"C:\Users\Ayşe\Desktop", @"%USERPROFILE%\Desktop")]
    [InlineData(@"E:\Fotoğraflar\2026\tapu.pdf", @"<source-1>\<path>")]
    [InlineData(@"E:\Fotoğraflar", "<source-1>")]
    [InlineData(Data + @"\cache\open\0123456789abcdef0123456789abcdef\maaş bordrosu.xlsx", @"<data>\cache\open\0123456789abcdef0123456789abcdef\<path>")]
    [InlineData(Data + @"\library\archivex.db", @"<data>\library\archivex.db")]
    [InlineData(Data + @"\library\backups\archivex-v5-manual-20261117T090000Z.db", @"<data>\library\backups\archivex-v5-manual-20261117T090000Z.db")]
    [InlineData(Data + @"\logs could not be opened", @"<data>\logs could not be opened")]
    [InlineData(Data + @"\logs\archivex-20261117.log", @"<data>\logs\archivex-20261117.log")]
    [InlineData(@"D:\Kasa\staging\0123456789abcdef0123456789abcdef.partial", @"<vault>\staging\0123456789abcdef0123456789abcdef.partial")]
    [InlineData(@"D:\Kasa\Ayşe'nin notları\x.txt", @"<vault>\<path>")]
    public void Nothing_the_user_named_survives_below_a_placeholder(string input, string expected) =>
        Assert.Equal(expected, Redactor().Redact(input));

    [Fact]
    public void Blob_hashes_are_removed()
    {
        var hash = new string('a', 32) + new string('0', 32);
        var text = $@"Blob {hash} at D:\Kasa\blobs\aa\aa\{hash} failed verification";

        var redacted = Redactor().Redact(text);

        Assert.DoesNotContain(hash, redacted, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(@"Blob <hash> at <vault>\blobs\aa\aa\<hash> failed verification", redacted);
    }

    [Theory]
    [InlineData(@"C:/Users/Ayşe/Gizli/plan.docx")]
    [InlineData(@"F:/private/tax-2026.pdf")]
    [InlineData(@"file:///F:/private/tax-2026.pdf")]
    [InlineData(@"file://nas/aile/vergi.pdf")]
    [InlineData(@"\\?\F:\private\tax-2026.pdf")]
    [InlineData(@"\\nas\aile\vergi.pdf")]
    public void Other_path_spellings_are_removed(string path)
    {
        var redacted = Redactor().Redact("opening " + path + " failed");

        Assert.DoesNotContain("plan.docx", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("tax-2026", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("vergi", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("Ayşe", redacted, StringComparison.Ordinal);
        Assert.StartsWith("opening ", redacted, StringComparison.Ordinal);
    }

    [Fact]
    public void The_detailed_export_keeps_paths_but_still_masks_secrets()
    {
        var text = @"E:\Fotoğraflar\2026\tapu.pdf password=hunter2";

        var redacted = Redactor(absolute: true).Redact(text);

        Assert.Equal(@"E:\Fotoğraflar\2026\tapu.pdf password=<redacted>", redacted);
    }

    [Fact]
    public void Pathological_input_is_bounded()
    {
        var huge = string.Concat(Enumerable.Repeat(@"C:\a\", 200_000)) + new string('x', 100_000);

        var redacted = Redactor().Redact(huge);

        Assert.True(redacted.Length < 1000 || redacted == DiagnosticRedactor.Withheld);
        Assert.DoesNotContain(@"C:\a", redacted, StringComparison.Ordinal);
    }
}
