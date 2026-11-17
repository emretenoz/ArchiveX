using ArchiveX.Application.Catalog;
using ArchiveX.Application.Preview;
using ArchiveX.Application.Security;
using ArchiveX.Application.Sources;
using ArchiveX.Application.Storage;
using ArchiveX.Indexing;
using ArchiveX.Preview;
using ArchiveX.Storage;
using ArchiveX.Tests.Support;

namespace ArchiveX.Integration.Tests.Security;

/// <summary>
/// Phase 9 finding F-01 (high): "Open with the default app" decided from the item's name, but Windows launches by the
/// extension of the path. A referenced file renamed in place (same size and time) keeps its item and name, so a text file
/// renamed from report.txt to report.bat was started as a batch file. The decision is now made on the launched path, the
/// item name and the bytes, at launch time.
/// </summary>
public class ExternalOpenSecurityTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private static Task<TestLibrary> CreateAsync() =>
        TestLibrary.CreateAsync(s => s.AddArchiveXStorage().AddArchiveXIndexing().AddArchiveXPreview());

    [Fact]
    public async Task A_file_renamed_in_place_to_a_script_is_not_launched()
    {
        using var library = await CreateAsync();
        var root = library.Directory.Combine("Shared");
        Directory.CreateDirectory(root);
        var original = Path.Combine(root, "report.txt");
        File.WriteAllText(original, "@echo this would run\r\n");
        var source = await library.Get<ISourceService>().RegisterAsync(root, null, Ct);
        var scanner = library.Get<IFolderScanner>();
        await scanner.ScanAsync(source.Id, null, Ct);
        var item = (await library.Catalog.FindByPathAsync(original, Ct))!;
        var preview = library.Get<IPreviewService>();
        Assert.Equal(original, await preview.PrepareExternalOpenAsync(item.Id, Ct)); // a text file opens normally

        // Someone with write access to the shared folder renames it; a rename keeps size and modification time.
        var renamed = Path.Combine(root, "report.bat");
        File.Move(original, renamed);
        var result = await scanner.ScanAsync(source.Id, null, Ct);

        Assert.Equal(1, result.Moved);
        var after = (await library.Catalog.GetItemAsync(item.Id, Ct))!;
        Assert.Equal("report.txt", after.DisplayName);              // the item still looks like a text file
        Assert.Equal("txt", after.Extension);
        Assert.Equal(renamed, Assert.Single(await library.Catalog.GetLocationsAsync(item.Id, Ct)).Path);

        var ex = await Assert.ThrowsAsync<PreviewException>(() => preview.PrepareExternalOpenAsync(item.Id, Ct));
        Assert.Equal(PreviewFailure.NotSupported, ex.Reason);
        Assert.Contains("does not start programs", ex.Message, StringComparison.Ordinal);
        Assert.Equal("@echo this would run\r\n", File.ReadAllText(renamed));
    }

    [Theory]
    [InlineData("holiday.jpg")]
    [InlineData("notes.txt")]
    [InlineData("noextension")]
    public async Task A_program_is_refused_by_content_whatever_its_name(string name)
    {
        using var library = await CreateAsync();
        var path = library.Directory.Combine("files", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, MinimalPortableExecutable());
        var item = await library.Catalog.AddItemAsync(new NewLibraryItem(name, new FileInfo(path).Length),
            new NewReferencedLocation(path, new FileInfo(path).Length) { LastWriteUtc = Truncated(path) }, Ct);

        var ex = await Assert.ThrowsAsync<PreviewException>(() => library.Get<IPreviewService>().PrepareExternalOpenAsync(item.Id, Ct));
        Assert.Equal(PreviewFailure.NotSupported, ex.Reason);
    }

    [Fact]
    public async Task A_managed_program_is_never_copied_out_for_launch()
    {
        using var library = await CreateAsync();
        var import = library.Directory.Combine("import", "invoice.pdf");
        Directory.CreateDirectory(Path.GetDirectoryName(import)!);
        File.WriteAllBytes(import, MinimalPortableExecutable());
        var item = (await library.Get<IManagedImporter>().ImportAsync(new ImportRequest(import), null, Ct)).Item;
        var copies = library.Get<TemporaryCopies>();

        await Assert.ThrowsAsync<PreviewException>(() => library.Get<IPreviewService>().PrepareExternalOpenAsync(item.Id, Ct));
        Assert.False(Directory.Exists(copies.Root) && Directory.EnumerateFileSystemEntries(copies.Root).Any());
    }

    /// <summary>
    /// Finding F-04 (medium): the vault copies only a file's main stream, so a downloaded document lost its Mark-of-the-Web
    /// and its "Open with" copy opened without SmartScreen or Office Protected View. The zone number is now recorded at
    /// import and written back on the copy; the download URLs are never stored.
    /// </summary>
    [Fact]
    public async Task Mark_of_the_web_survives_the_vault_and_reaches_the_open_with_copy()
    {
        using var library = await CreateAsync();
        var downloaded = library.Directory.Combine("Downloads", "invoice.docx");
        Directory.CreateDirectory(Path.GetDirectoryName(downloaded)!);
        File.WriteAllText(downloaded, "pretend document");
        File.WriteAllText(downloaded + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\nReferrerUrl=https://example.invalid/private\r\nHostUrl=https://example.invalid/invoice.docx\r\n");
        var local = library.Directory.Combine("Documents", "own.docx");
        Directory.CreateDirectory(Path.GetDirectoryName(local)!);
        File.WriteAllText(local, "my own document");
        var importer = library.Get<IManagedImporter>();
        var preview = library.Get<IPreviewService>();

        var fromWeb = (await importer.ImportAsync(new ImportRequest(downloaded), null, Ct)).Item;
        var mine = (await importer.ImportAsync(new ImportRequest(local), null, Ct)).Item;
        var webCopy = await preview.PrepareExternalOpenAsync(fromWeb.Id, Ct);
        var ownCopy = await preview.PrepareExternalOpenAsync(mine.Id, Ct);

        Assert.Equal(3, ZoneIdentifier.Read(webCopy));
        Assert.Null(ZoneIdentifier.Read(ownCopy));
        Assert.Equal(3, await library.Get<IItemMetadataStore>().GetOriginZoneAsync(fromWeb.Id, Ct));
        var marker = File.ReadAllText(webCopy + ":Zone.Identifier");
        Assert.DoesNotContain("example.invalid", marker, StringComparison.Ordinal); // only the zone number is copied
        using var db = library.Connections.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT count(*) FROM Metadata WHERE value LIKE '%example.invalid%'";
        Assert.Equal(0L, (long)command.ExecuteScalar()!);
    }

    [Theory]
    [InlineData("[ZoneTransfer]\r\nZoneId=3\r\n", 3)]
    [InlineData("\uFEFF[ZoneTransfer]\nZoneId=4", 4)]
    [InlineData("[ZoneTransfer]\r\nZoneId=7\r\n", null)]
    [InlineData("[ZoneTransfer]\r\nZoneId=-1\r\n", null)]
    [InlineData("ZoneId=99999999999999999999", null)]
    [InlineData("garbage", null)]
    [InlineData("", null)]
    public void Zone_identifier_parsing_is_bounded_and_strict(string text, int? expected) =>
        Assert.Equal(expected, ZoneIdentifier.Parse(text));

    [Theory]
    [InlineData(@"C:\docs\a.bat", null, true)]
    [InlineData(@"C:\docs\a.BAT", null, true)]
    [InlineData(@"C:\docs\a.txt", "a.lnk", true)]
    [InlineData(@"C:\docs\a.py", null, true)]
    [InlineData(@"C:\docs\disk.iso", null, true)]
    [InlineData(@"C:\docs\server.rdp", null, true)]          // audit AUD-014: connection, query, sandbox and add-in files
    [InlineData(@"C:\docs\box.WSB", null, true)]
    [InlineData(@"C:\docs\query.iqy", null, true)]
    [InlineData(@"C:\docs\a.txt", "addin.xlam", true)]
    [InlineData(@"C:\docs\slides.ppam", null, true)]
    [InlineData(@"C:\docs\budget.xlsx", null, false)]         // ordinary documents still open
    [InlineData(@"C:\docs\a.txt:evil.exe", null, true)]
    [InlineData(@"\\.\C:\docs\a.txt", null, true)]
    [InlineData(@"C:\docs\a.txt", "a.txt", false)]
    [InlineData(@"C:\docs\rapor.pdf", "rapor.pdf", false)]
    [InlineData(@"C:\docs\photo.jpeg", null, false)]
    public void Launch_policy_checks_the_launched_path_and_the_shown_name(string path, string? name, bool refused) =>
        Assert.Equal(refused, LaunchPolicy.WhyRefused(path, name) is not null);

    /// <summary>"MZ" header with a valid e_lfanew pointing at "PE\0\0": enough for content detection; never executed.</summary>
    internal static byte[] MinimalPortableExecutable()
    {
        var bytes = new byte[512];
        bytes[0] = (byte)'M';
        bytes[1] = (byte)'Z';
        BitConverter.GetBytes(0x80).CopyTo(bytes, 0x3C);
        "PE\0\0"u8.CopyTo(bytes.AsSpan(0x80));
        return bytes;
    }

    private static DateTimeOffset Truncated(string path) =>
        DateTimeOffset.FromUnixTimeMilliseconds(new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeMilliseconds());
}
