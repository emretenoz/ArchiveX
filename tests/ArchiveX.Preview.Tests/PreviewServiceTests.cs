using System.Security.AccessControl;
using System.Security.Principal;
using ArchiveX.Application.Preview;
using ArchiveX.Domain.Library;
using ArchiveX.Preview.Tests.Fixtures;
using ArchiveX.Tests.Support;

namespace ArchiveX.Preview.Tests;

/// <summary>The engine end to end: source resolution, provider selection, fallback, recorded facts, external open.</summary>
public class PreviewServiceTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task Providers_are_selected_by_content_not_by_name()
    {
        using var host = await PreviewHost.CreateAsync();
        var disguised = await host.AddReferencedFileAsync("holiday.txt", await Synthetic.PngAsync(40, 30)); // a PNG named .txt
        var text = await host.AddReferencedFileAsync("notes.jpg", "just some text\n"u8.ToArray());      // text named .jpg
        var pdf = await host.AddReferencedFileAsync("report", Synthetic.Pdf(1));                          // no extension at all

        var image = await host.Preview.OpenAsync(disguised.Id, PreviewOptions.Default, Ct);
        await using (image.Session)
        {
            Assert.Equal(PreviewOpenStatus.Opened, image.Status);
            Assert.Equal(PreviewKind.Image, image.Session!.Kind);
            Assert.True(image.Type.ExtensionMismatch);
        }

        var notes = await host.Preview.OpenAsync(text.Id, PreviewOptions.Default, Ct);
        await using (notes.Session)
        {
            Assert.Equal(PreviewKind.Text, notes.Session!.Kind);
        }

        var report = await host.Preview.OpenAsync(pdf.Id, PreviewOptions.Default, Ct);
        await using (report.Session)
        {
            Assert.Equal(PreviewKind.Pdf, report.Session!.Kind);
        }
    }

    [Fact]
    public async Task Unsupported_and_corrupt_content_has_a_meaningful_fallback()
    {
        using var host = await PreviewHost.CreateAsync();
        var zip = await host.AddReferencedFileAsync("archive.zip", Synthetic.Garbage(1000, [0x50, 0x4B, 0x03, 0x04]));
        var random = await host.AddReferencedFileAsync("blob.dat", Synthetic.Garbage(1000));
        var corrupt = await host.AddReferencedFileAsync("broken.png", Synthetic.Garbage(1000, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]));

        var zipResult = await host.Preview.OpenAsync(zip.Id, PreviewOptions.Default, Ct);
        Assert.Equal(PreviewOpenStatus.NotSupported, zipResult.Status);
        Assert.Equal(ContentFormat.Zip, zipResult.Type.Format);
        Assert.Null(zipResult.Session);

        Assert.Equal(PreviewOpenStatus.NotSupported, (await host.Preview.OpenAsync(random.Id, PreviewOptions.Default, Ct)).Status);

        var corruptResult = await host.Preview.OpenAsync(corrupt.Id, PreviewOptions.Default, Ct);
        Assert.Equal(PreviewOpenStatus.Failed, corruptResult.Status);
        Assert.Equal(PreviewFailure.Corrupt, corruptResult.Failure);

        var info = await host.Preview.DescribeAsync(zip.Id, Ct);
        Assert.Equal(PreviewKind.None, info.Capability);
        Assert.Equal(ContentFormat.Zip, info.Type.Format);
    }

    [Fact]
    public async Task Missing_offline_and_online_only_sources_are_reported()
    {
        using var host = await PreviewHost.CreateAsync();
        var missing = await host.AddReferencedFileAsync("gone.txt", "x"u8.ToArray());
        File.Delete(Path.Combine(host.FilesRoot, "gone.txt"));

        var offlineRoot = UnusedDriveLetter();
        var offline = await host.Library.Catalog.AddItemAsync(
            new Application.Catalog.NewLibraryItem("usb.txt", 1),
            new Application.Catalog.NewReferencedLocation($"{offlineRoot}\\Photos\\usb.txt", 1),
            Ct);

        var cloud = await host.AddReferencedFileAsync("cloud.txt", "remote"u8.ToArray());
        var cloudPath = Path.Combine(host.FilesRoot, "cloud.txt");
        File.SetAttributes(cloudPath, FileAttributes.Offline);
        try
        {
            Assert.Equal(SourceStatus.Missing, (await host.Preview.OpenAsync(missing.Id, PreviewOptions.Default, Ct)).SourceStatus);
            Assert.Equal(SourceStatus.Offline, (await host.Preview.OpenAsync(offline.Id, PreviewOptions.Default, Ct)).SourceStatus);

            var needsConsent = await host.Preview.OpenAsync(cloud.Id, PreviewOptions.Default, Ct);
            Assert.Equal(PreviewOpenStatus.NeedsDownloadConsent, needsConsent.Status);

            var consented = await host.Preview.OpenAsync(cloud.Id, PreviewOptions.Default with { AllowOnlineOnlyDownload = true }, Ct);
            await using (consented.Session)
            {
                Assert.Equal(PreviewOpenStatus.Opened, consented.Status);
            }

            var info = await host.Preview.DescribeAsync(cloud.Id, Ct);
            Assert.Equal(SourceStatus.OnlineOnly, info.Resolution.Status);
            Assert.Null(info.CurrentFacts); // describing never downloads
        }
        finally
        {
            File.SetAttributes(cloudPath, FileAttributes.Normal);
        }
    }

    [Fact]
    public async Task Permission_errors_are_failures_not_crashes()
    {
        using var host = await PreviewHost.CreateAsync();
        var item = await host.AddReferencedFileAsync("private.png", await Synthetic.PngAsync(10, 10));
        var path = Path.Combine(host.FilesRoot, "private.png");
        var info = new FileInfo(path);
        var security = info.GetAccessControl();
        var deny = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ReadData, AccessControlType.Deny);
        security.AddAccessRule(deny);
        info.SetAccessControl(security);
        try
        {
            var result = await host.Preview.OpenAsync(item.Id, PreviewOptions.Default, Ct);
            Assert.Equal(PreviewOpenStatus.Failed, result.Status);
            Assert.Equal(PreviewFailure.Unreadable, result.Failure);

            var thumb = await host.Thumbnails.GetAsync(item.Id, ThumbnailSize.Small, Ct);
            Assert.Equal(ThumbnailStatus.Failed, thumb.Status);

            var described = await host.Preview.DescribeAsync(item.Id, Ct);
            Assert.Equal(PreviewFailure.Unreadable, described.FactsFailure);
        }
        finally
        {
            security.RemoveAccessRule(deny);
            info.SetAccessControl(security);
        }

        // Once readable again, nothing stale was remembered.
        Assert.Equal(ThumbnailStatus.Ready, (await host.Thumbnails.GetAsync(item.Id, ThumbnailSize.Small, Ct)).Status);
    }

    [Fact]
    public async Task Managed_copies_are_preferred_and_referenced_changes_are_detected()
    {
        using var host = await PreviewHost.CreateAsync();
        var item = await host.AddReferencedFileAsync("photo.png", await Synthetic.PngAsync(20, 20));
        var resolved = await host.Resolver.ResolveAsync(item.Id, Ct);
        Assert.Equal(StorageKind.Referenced, resolved.Source!.Kind);
        Assert.False(resolved.Source.ChangedSinceScan);

        File.AppendAllText(Path.Combine(host.FilesRoot, "photo.png"), "edited");
        Assert.True((await host.Resolver.ResolveAsync(item.Id, Ct)).Source!.ChangedSinceScan);

        var managed = await host.ImportManagedAsync("other.png", await Synthetic.PngAsync(30, 30));
        var managedSource = (await host.Resolver.ResolveAsync(managed.Id, Ct)).Source!;
        Assert.Equal(StorageKind.Managed, managedSource.Kind);
        Assert.StartsWith(host.Library.Paths.DefaultVaultDirectory, managedSource.Path, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith("blob:", managedSource.ContentIdentity, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Symbolic_links_are_not_followed()
    {
        using var host = await PreviewHost.CreateAsync();
        var target = Synthetic.Write(Path.Combine(host.FilesRoot, "real.png"), await Synthetic.PngAsync(10, 10));
        var link = Path.Combine(host.FilesRoot, "link.png");
        try
        {
            File.CreateSymbolicLink(link, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("Creating symbolic links needs Developer Mode or elevation on this machine.");
        }

        var item = await host.CatalogReferencedAsync("link.png", link);
        var result = await host.Preview.OpenAsync(item.Id, PreviewOptions.Default, Ct);

        Assert.Equal(SourceStatus.Link, result.SourceStatus);
        Assert.Equal(PreviewOpenStatus.SourceUnavailable, result.Status);
    }

    [Fact]
    public async Task Facts_are_recorded_and_shown_while_offline_and_after_a_restart()
    {
        var directory = new TestDirectory();
        var host = await PreviewHost.CreateAsync(directory: directory);
        var item = await host.AddReferencedFileAsync("photo.jpg", await Synthetic.JpegAsync(640, 480, orientation: 6));

        var info = await host.Preview.DescribeAsync(item.Id, Ct);
        Assert.Equal(PreviewKind.Image, info.Capability);
        Assert.Equal((480, 640), (info.CurrentFacts!.Width, info.CurrentFacts.Height));
        Assert.Equal(info.Resolution.Source!.ContentIdentity, info.RecordedFacts!.ContentIdentity);
        host.Library.CloseKeepingFiles();

        File.Delete(Path.Combine(directory.Path, "files", "photo.jpg"));
        using var restarted = await PreviewHost.CreateAsync(directory: directory);
        var offline = await restarted.Preview.DescribeAsync(item.Id, Ct);

        Assert.Equal(SourceStatus.Missing, offline.Resolution.Status);
        Assert.Null(offline.CurrentFacts);
        Assert.Equal(480, offline.RecordedFacts!.Facts.Width);
        Assert.Equal(6, offline.RecordedFacts.Facts.Orientation);
    }

    [Fact]
    public async Task Recording_facts_does_not_touch_search_content_or_other_metadata()
    {
        using var host = await PreviewHost.CreateAsync();
        var item = await host.AddReferencedFileAsync("tone.wav", Synthetic.Wav(TimeSpan.FromSeconds(1)));
        using (var c = host.Library.Connections.Open())
        {
            using var insert = c.CreateCommand();
            insert.CommandText = "INSERT INTO Metadata (item_id, key, value) VALUES ($id, 'content.text', 'kept'), ($id, 'user.note', 'mine')";
            insert.Parameters.AddWithValue("$id", item.Id.ToString("D"));
            insert.ExecuteNonQuery();
        }

        await host.Preview.DescribeAsync(item.Id, Ct);
        await host.Metadata.RecordMediaFactsAsync(item.Id, new MediaFacts { Title = "again" }, "x", TestLibrary.Start, Ct);

        using var connection = host.Library.Connections.Open();
        using var read = connection.CreateCommand();
        read.CommandText = "SELECT key, value FROM Metadata WHERE item_id = $id ORDER BY key";
        read.Parameters.AddWithValue("$id", item.Id.ToString("D"));
        var rows = new List<(string, string)>();
        using (var reader = read.ExecuteReader())
        {
            while (reader.Read())
            {
                rows.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        Assert.Contains(("content.text", "kept"), rows);
        Assert.Contains(("user.note", "mine"), rows);
        Assert.Contains(("media.title", "again"), rows);
        Assert.DoesNotContain(rows, r => r.Item1 == "media.audio_channels"); // replaced as a whole
        Assert.True((await host.Library.Database.CheckIntegrityAsync(Ct)).IsHealthy);
    }

    [Fact]
    public async Task External_open_of_a_managed_item_uses_a_read_only_named_copy()
    {
        using var host = await PreviewHost.CreateAsync();
        var managed = await host.ImportManagedAsync("fatura.pdf", Synthetic.Pdf(1));
        await host.Library.Catalog.RenameAsync(managed.Id, "Fatura Şubat: 2026?.pdf", Ct); // a name Windows cannot use as-is
        var referenced = await host.AddReferencedFileAsync("mine.txt", "hello"u8.ToArray());
        var vault = PreviewHost.Snapshot(host.Library.Paths.DefaultVaultDirectory);

        var copy = await host.Preview.PrepareExternalOpenAsync(managed.Id, Ct);
        var original = await host.Preview.PrepareExternalOpenAsync(referenced.Id, Ct);

        Assert.Equal(Path.Combine(host.FilesRoot, "mine.txt"), original);
        Assert.StartsWith(host.Library.Paths.CacheDirectory, copy, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Fatura Şubat_ 2026_.pdf", Path.GetFileName(copy));
        Assert.True(File.GetAttributes(copy).HasFlag(FileAttributes.ReadOnly));
        Assert.Equal(Synthetic.Pdf(1), File.ReadAllBytes(copy));
        Assert.Equal(vault, PreviewHost.Snapshot(host.Library.Paths.DefaultVaultDirectory));

        var copies = host.Library.Get<TemporaryCopies>();
        var outsider = host.Library.Directory.Combine("files", "keep.txt");
        File.WriteAllText(outsider, "keep");
        Assert.Equal(1, copies.Cleanup(TimeSpan.Zero));
        Assert.False(File.Exists(copy));
        Assert.True(File.Exists(outsider));
    }

    [Theory]
    [InlineData("normal.pdf", "normal.pdf")]
    [InlineData("a<b>c|d.txt", "a_b_c_d.txt")]
    [InlineData("CON.txt", "_CON.txt")]
    [InlineData("  ...  ", "file")]
    [InlineData("..\\..\\evil.exe", "_.._evil.exe")]
    public void Temporary_copy_names_are_safe(string name, string expected) =>
        Assert.Equal(expected, TemporaryCopies.SafeFileName(name));

    [Fact]
    public async Task Rapid_selection_changes_cancel_cleanly()
    {
        using var host = await PreviewHost.CreateAsync();
        var ids = new List<Guid>();
        for (var i = 0; i < 12; i++)
        {
            ids.Add((await host.AddReferencedFileAsync($"p{i}.png", await Synthetic.PngAsync(1200, 900))).Id);
        }

        // Selection moves on every few milliseconds; each move cancels the previous describe/open.
        CancellationTokenSource? previous = null;
        var tasks = new List<Task>();
        foreach (var id in ids)
        {
            if (previous is not null)
            {
                await previous.CancelAsync();
            }

            var cts = new CancellationTokenSource();
            previous = cts;
            tasks.Add(Swallow(host.Preview.DescribeAsync(id, cts.Token)));
            tasks.Add(Swallow(OpenAndDisposeAsync(host, id, cts.Token)));
            await Task.Delay(3, Ct);
        }

        await Task.WhenAll(tasks);
        previous?.Dispose();

        // Nothing is left open: every file can be opened exclusively. A decoder worker whose request was cancelled may hold its
        // shared read handle until it finishes or is ended after the cancel grace (1 s; Phase 13.1), so allow a short settle time.
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(4);
        while (DateTime.UtcNow < until && !Directory.GetFiles(host.FilesRoot).All(PreviewHost.IsUnlocked))
        {
            await Task.Delay(100, Ct);
        }

        Assert.All(Directory.GetFiles(host.FilesRoot), f => Assert.True(PreviewHost.IsUnlocked(f), f));
        var last = await host.Preview.OpenAsync(ids[^1], PreviewOptions.Default, Ct);
        await using (last.Session)
        {
            Assert.Equal(PreviewOpenStatus.Opened, last.Status);
        }

        static async Task Swallow(Task task)
        {
            try
            {
                await task;
            }
            catch (OperationCanceledException)
            {
            }
        }

        static async Task OpenAndDisposeAsync(PreviewHost host, Guid id, CancellationToken token)
        {
            var result = await host.Preview.OpenAsync(id, PreviewOptions.Default, token);
            if (result.Session is not null)
            {
                await result.Session.DisposeAsync();
            }
        }
    }

    private static string UnusedDriveLetter()
    {
        var used = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
        return Enumerable.Range('D', 23).Select(c => (char)c).Reverse().First(c => !used.Contains(c)) + ":";
    }
}
