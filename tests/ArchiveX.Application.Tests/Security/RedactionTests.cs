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

    /// <summary>
    /// Audit AUD-004: a folder name may contain an apostrophe followed by a space ("Kids' party"). The path used to end there
    /// (the apostrophe was taken for a closing quote), so the rest of the path — folder and file names — was exported.
    /// </summary>
    [Theory]
    [InlineData(@"Access to the path 'E:\Fotoğraflar\Kids' party\img-0412.jpg' is denied.")]
    [InlineData(@"E:\Fotoğraflar\Kids' party\img-0412.jpg")]
    [InlineData(@"Could not find file 'F:\Parents' house\deed-scan.pdf'.")]
    [InlineData(@"C:\Users\Ayşe\Documents\Boss' notes\salary.xlsx could not be read")]
    [InlineData(@"opening F:/Parents' house/deed-scan.pdf failed")]
    [InlineData(@"\\nas\aile\Kids' party\img-0412.jpg")]
    public void An_apostrophe_before_a_space_inside_a_name_does_not_end_the_redacted_path(string text)
    {
        var redacted = Redactor().Redact(text);

        foreach (var leak in new[] { "party", "img-0412", "house", "deed-scan", "notes", "salary" })
        {
            Assert.DoesNotContain(leak, redacted, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData(@"'C:\Users\Ayşe\Gizli Proje\plan.docx' and 'E:\Fotoğraflar\2026\tapu.pdf' differ", @"'%USERPROFILE%\<path>' and '<source-1>\<path>' differ")]
    [InlineData(@"The file 'F:\x\y.txt' is locked; retry later", @"The file '<path>' is locked; retry later")]
    [InlineData(@"cannot read 'E:\Fotoğraflar\2026\tapu.pdf' while D:\Kasa\staging is busy", @"cannot read '<source-1>\<path>' while <vault>\staging is busy")]
    public void A_closing_quote_still_ends_a_quoted_path(string input, string expected) =>
        Assert.Equal(expected, Redactor().Redact(input));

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

    // Check #2 (CHECK2-030): relative paths and quoted file names are personal too; ArchiveX's own names stay.
    [Theory]
    [InlineData(@"Could not find file 'tatil fotoğrafı.jpg'.", "tatil")]
    [InlineData("Could not open \"Maaş bordrosu 2026.pdf\"", "Maaş")]
    [InlineData(@"Skipped Belgeler\Vergi\beyanname.pdf after 3 attempts", "beyanname")]
    [InlineData("Skipped Belgeler/Vergi/beyanname.pdf", "Vergi")]
    public void Relative_paths_and_quoted_file_names_are_removed(string text, string personal)
    {
        var redacted = Redactor().Redact(text);
        Assert.DoesNotContain(personal, redacted, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Opened 'settings.json' and archivex-20261128.log")]
    [InlineData("Version 1.2.3 of the decoder")]
    [InlineData("The worker exited with code 5.")]
    public void Own_names_and_ordinary_sentences_are_kept(string text) => Assert.Equal(text, Redactor().Redact(text));

    [Fact]
    public void Relative_paths_are_kept_when_the_user_opted_in_to_paths()
    {
        const string text = @"Skipped Belgeler\beyanname.pdf";
        Assert.Equal(text, Redactor(absolute: true).Redact(text));
    }
}
