using ArchiveX.Application.Catalog;
using ArchiveX.Application.Organization;
using ArchiveX.Application.Sources;
using ArchiveX.Domain.Library;
using ArchiveX.Indexing.Scanning;
using ArchiveX.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArchiveX.Integration.Tests.Hybrid;

public class FolderScannerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Setup : IDisposable
    {
        private Setup(TestLibrary library, string root)
        {
            Library = library;
            Root = root;
        }

        public TestLibrary Library { get; }

        public string Root { get; }

        public Source Source { get; private set; } = null!;

        public ISourceService Sources => Library.Get<ISourceService>();

        public IFolderScanner Scanner => Library.Get<IFolderScanner>();

        public ScriptedStorageInspector Storage { get; private init; } = null!;

        public static async Task<Setup> CreateAsync(Action<string> populate)
        {
            var storage = new ScriptedStorageInspector();
            var library = await HybridFixture.CreateLibraryAsync(storage);
            var root = library.Directory.Combine("Belgelerim");
            Directory.CreateDirectory(root);
            populate(root);
            var setup = new Setup(library, root) { Storage = storage };
            setup.Source = await setup.Sources.RegisterAsync(root, null, Ct);
            return setup;
        }

        public Task<ScanResult> ScanAsync() => Scanner.ScanAsync(Source.Id, null, Ct);

        /// <summary>Scan whose progress callback can cancel through <paramref name="cts"/>.</summary>
        public Task<ScanResult> ScanCancellableAsync(IProgress<ScanProgress> progress, CancellationTokenSource cts) =>
            Scanner.ScanAsync(Source.Id, progress, cts.Token);

        public async Task<LibraryItem> ItemAt(string relative) =>
            (await Library.Catalog.FindByPathAsync(Path.Combine(Root, relative), Ct))
            ?? throw new InvalidOperationException("not catalogued: " + relative);

        public void Dispose() => Library.Dispose();
    }

    private static void Standard(string root)
    {
        HybridFixture.WriteFile(Path.Combine(root, "rapor.pdf"), 1000, 1);
        HybridFixture.WriteFile(Path.Combine(root, "Fotoğraflar", "tatil.jpg"), 2000, 2);
        HybridFixture.WriteFile(Path.Combine(root, "Fotoğraflar", "2026", "ıslak zemin.png"), 3000, 3);
        HybridFixture.WriteFile(Path.Combine(root, "Thumbs.db"), 10, 4);
        HybridFixture.WriteFile(Path.Combine(root, "~$rapor.docx"), 10, 5);
        HybridFixture.WriteFile(Path.Combine(root, "$RECYCLE.BIN", "deleted.txt"), 10, 6);
    }

    [Fact]
    public async Task Initial_scan_indexes_regular_files_recursively_and_skips_default_exclusions()
    {
        using var s = await Setup.CreateAsync(Standard);

        var result = await s.ScanAsync();

        Assert.Equal(ScanOutcome.Completed, result.Outcome);
        Assert.Equal(3, result.FilesSeen);
        Assert.Equal(3, result.Added);
        Assert.Equal(3, result.Excluded);
        Assert.Equal(3, await s.Library.Catalog.CountItemsAsync(new ItemQuery { Storage = StoragePresence.Referenced }, Ct));

        var item = await s.ItemAt(Path.Combine("Fotoğraflar", "2026", "ıslak zemin.png"));
        Assert.Equal("ıslak zemin.png", item.DisplayName);
        Assert.Equal(3000, item.SizeBytes);
        Assert.Equal(StoragePresence.Referenced, item.Storage);
        Assert.Equal(AvailabilityStatus.Available, item.Availability);
        var location = Assert.Single(await s.Library.Catalog.GetLocationsAsync(item.Id, Ct));
        Assert.Equal(s.Source.Id, location.SourceId);

        Assert.Single(await s.Library.Search.SearchAsync(new SearchRequest("islak"), Ct));
        Assert.Equal(2, (await s.Library.Search.SearchAsync(new SearchRequest("fotograflar"), Ct)).Count); // folder name in path

        var summary = Assert.Single(await s.Sources.ListAsync(Ct));
        Assert.Equal(3, summary.ItemCount);
        Assert.Equal(6000, summary.TotalBytes);
        Assert.NotNull(summary.Source.LastScanUtc);
    }

    [Fact]
    public async Task Scanning_never_modifies_or_creates_files_in_the_source()
    {
        using var s = await Setup.CreateAsync(Standard);
        var before = HybridFixture.Snapshot(s.Root);

        await s.ScanAsync();
        await s.ScanAsync();

        Assert.Equal(before, HybridFixture.Snapshot(s.Root));
    }

    [Fact]
    public async Task Rescan_of_unchanged_folder_changes_nothing()
    {
        using var s = await Setup.CreateAsync(Standard);
        await s.ScanAsync();

        var second = await s.ScanAsync();

        Assert.Equal(ScanOutcome.Completed, second.Outcome);
        Assert.Equal(3, second.FilesSeen);
        Assert.Equal((0, 0, 0, 0), (second.Added, second.Updated, second.Moved, second.MarkedMissing));
        Assert.Equal(3, await s.Library.Catalog.CountItemsAsync(new ItemQuery(), Ct));
    }

    [Fact]
    public async Task Modified_file_is_updated_in_place()
    {
        using var s = await Setup.CreateAsync(Standard);
        await s.ScanAsync();
        var original = await s.ItemAt("rapor.pdf");

        HybridFixture.WriteFile(Path.Combine(s.Root, "rapor.pdf"), 1500, 99);
        File.SetLastWriteTimeUtc(Path.Combine(s.Root, "rapor.pdf"), DateTime.UtcNow.AddMinutes(1));
        var result = await s.ScanAsync();

        Assert.Equal(1, result.Updated);
        var updated = await s.ItemAt("rapor.pdf");
        Assert.Equal(original.Id, updated.Id);
        Assert.Equal(1500, updated.SizeBytes);
    }

    [Fact]
    public async Task Deleted_file_becomes_missing_not_deleted_and_comes_back_when_restored()
    {
        using var s = await Setup.CreateAsync(Standard);
        await s.ScanAsync();
        var path = Path.Combine(s.Root, "rapor.pdf");
        var bytes = await File.ReadAllBytesAsync(path, Ct);
        var lastWrite = File.GetLastWriteTimeUtc(path);
        var id = (await s.ItemAt("rapor.pdf")).Id;

        File.Delete(path);
        var result = await s.ScanAsync();

        Assert.Equal(1, result.MarkedMissing);
        var missing = await s.Library.Catalog.GetItemAsync(id, Ct);
        Assert.Equal(AvailabilityStatus.Missing, missing!.Availability);
        Assert.False(missing.IsTrashed); // still in the catalog with its metadata

        await File.WriteAllBytesAsync(path, bytes, Ct);
        File.SetLastWriteTimeUtc(path, lastWrite);
        await s.ScanAsync();

        Assert.Equal(AvailabilityStatus.Available, (await s.Library.Catalog.GetItemAsync(id, Ct))!.Availability);
    }

    [Fact]
    public async Task Renamed_and_moved_files_keep_their_item_and_metadata()
    {
        using var s = await Setup.CreateAsync(Standard);
        await s.ScanAsync();
        var report = await s.ItemAt("rapor.pdf");
        var photo = await s.ItemAt(Path.Combine("Fotoğraflar", "tatil.jpg"));
        var tags = s.Library.Get<ITagService>();
        var tag = await tags.CreateAsync("önemli", null, Ct);
        await tags.AssignAsync(tag.Id, [report.Id], Ct);

        File.Move(Path.Combine(s.Root, "rapor.pdf"), Path.Combine(s.Root, "rapor-2026.pdf"));                       // rename, same folder
        Directory.CreateDirectory(Path.Combine(s.Root, "Arşiv"));
        File.Move(Path.Combine(s.Root, "Fotoğraflar", "tatil.jpg"), Path.Combine(s.Root, "Arşiv", "tatil.jpg"));   // move, same name
        var result = await s.ScanAsync();

        Assert.Equal(2, result.Moved);
        Assert.Equal(0, result.Added);
        Assert.Equal(0, result.MarkedMissing);
        Assert.Equal(report.Id, (await s.ItemAt("rapor-2026.pdf")).Id);
        Assert.Equal(photo.Id, (await s.ItemAt(Path.Combine("Arşiv", "tatil.jpg"))).Id);
        Assert.Equal("önemli", Assert.Single(await tags.GetTagsForItemAsync(report.Id, Ct)).Name);
        Assert.Equal(3, await s.Library.Catalog.CountItemsAsync(new ItemQuery(), Ct));
        Assert.Single(await s.Library.Search.SearchAsync(new SearchRequest("arsiv tatil"), Ct));
    }

    [Fact]
    public void Ambiguous_moves_are_not_guessed()
    {
        var time = DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000);
        var a = new KnownLocation(Guid.NewGuid(), Guid.NewGuid(), @"C:\src\a\copy.bin", 10, time, AvailabilityStatus.Available);
        var b = new KnownLocation(Guid.NewGuid(), Guid.NewGuid(), @"C:\src\b\copy.bin", 10, time, AvailabilityStatus.Available);
        var moved = new ScannedFile(@"C:\src\c\copy.bin", 10, time);

        Assert.Empty(FolderScanner.MatchMoves([moved], [a, b]));                        // two candidates
        Assert.Single(FolderScanner.MatchMoves([moved], [a]));                          // one candidate
        Assert.Empty(FolderScanner.MatchMoves([moved, moved with { Path = @"C:\src\d\copy.bin" }], [a])); // two claimants
        Assert.Empty(FolderScanner.MatchMoves([moved with { SizeBytes = 11 }], [a]));   // different content signature
        Assert.Empty(FolderScanner.MatchMoves([new ScannedFile(@"C:\src\x\other.bin", 10, time)], [a])); // new name and new folder
    }

    [Fact]
    public async Task Unreachable_volume_marks_files_offline_never_missing_or_deleted()
    {
        using var s = await Setup.CreateAsync(Standard);
        await s.ScanAsync();
        Directory.Move(s.Root, s.Root + "-unplugged");
        s.Storage.Override = _ => ScriptedStorageInspector.Absent();

        var result = await s.ScanAsync();

        Assert.Equal(ScanOutcome.SourceOffline, result.Outcome);
        Assert.Equal(0, result.MarkedMissing);
        Assert.Equal(3, await s.Library.Catalog.CountItemsAsync(new ItemQuery(), Ct));
        var page = await s.Library.Catalog.QueryItemsAsync(new ItemQuery(), Ct);
        Assert.All(page.Items, i => Assert.Equal(AvailabilityStatus.Offline, i.Availability));
        Assert.Equal(AvailabilityStatus.Offline, (await s.Sources.GetAsync(s.Source.Id, Ct))!.Availability);

        Directory.Move(s.Root + "-unplugged", s.Root); // drive reconnected
        s.Storage.Override = null;
        var back = await s.ScanAsync();

        Assert.Equal(ScanOutcome.Completed, back.Outcome);
        Assert.Equal(0, back.Added);
        page = await s.Library.Catalog.QueryItemsAsync(new ItemQuery(), Ct);
        Assert.All(page.Items, i => Assert.Equal(AvailabilityStatus.Available, i.Availability));
    }

    [Fact]
    public async Task Missing_root_on_present_volume_marks_files_missing()
    {
        using var s = await Setup.CreateAsync(Standard);
        await s.ScanAsync();
        Directory.Move(s.Root, s.Root + "-renamed");

        var result = await s.ScanAsync();

        Assert.Equal(ScanOutcome.SourceMissing, result.Outcome);
        Assert.Equal(3, result.MarkedMissing);
        Assert.Equal(3, await s.Library.Catalog.CountItemsAsync(new ItemQuery(), Ct));
        Assert.Equal(AvailabilityStatus.Missing, (await s.Sources.GetAsync(s.Source.Id, Ct))!.Availability);
    }

    [Fact]
    public async Task Junction_loops_are_not_followed()
    {
        using var s = await Setup.CreateAsync(Standard);
        HybridFixture.RunCmd($"mklink /J \"{Path.Combine(s.Root, "loop")}\" \"{s.Root}\"");

        var result = await s.ScanAsync();

        Assert.Equal(ScanOutcome.Completed, result.Outcome);
        Assert.Equal(3, result.Added);
        Assert.True(result.SkippedLinks >= 1);
        Directory.Delete(Path.Combine(s.Root, "loop")); // removes the junction only
    }

    [Fact]
    public async Task Unreadable_folder_makes_its_files_inaccessible_not_missing()
    {
        using var s = await Setup.CreateAsync(Standard);
        await s.ScanAsync();
        var locked = Path.Combine(s.Root, "Fotoğraflar");
        HybridFixture.RunCmd($"icacls \"{locked}\" /deny *S-1-1-0:(RD)");
        try
        {
            var result = await s.ScanAsync();

            Assert.Equal(ScanOutcome.CompletedWithErrors, result.Outcome);
            Assert.True(result.ErrorCount >= 1);
            Assert.Equal(0, result.MarkedMissing);
            Assert.Equal(2, result.MarkedInaccessible);
            Assert.Equal(AvailabilityStatus.Inaccessible, (await s.ItemAt(Path.Combine("Fotoğraflar", "tatil.jpg"))).Availability);
            Assert.Equal(AvailabilityStatus.Available, (await s.ItemAt("rapor.pdf")).Availability);
        }
        finally
        {
            HybridFixture.RunCmd($"icacls \"{locked}\" /remove:d *S-1-1-0");
        }
    }

    [Fact]
    public async Task Cancelled_scan_keeps_committed_work_and_marks_nothing_missing()
    {
        using var s = await Setup.CreateAsync(Standard);
        await s.ScanAsync();
        File.Delete(Path.Combine(s.Root, "rapor.pdf"));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var result = await s.ScanCancellableAsync(new SyncProgress(_ => cts.Cancel()), cts);

        Assert.Equal(ScanOutcome.Cancelled, result.Outcome);
        Assert.Equal(0, result.MarkedMissing);
        Assert.Equal(AvailabilityStatus.Available, (await s.ItemAt("rapor.pdf")).Availability);
    }

    [Fact]
    public async Task Custom_exclusions_are_applied()
    {
        using var s = await Setup.CreateAsync(root =>
        {
            Standard(root);
            HybridFixture.WriteFile(Path.Combine(root, "debug.log"), 5);
            HybridFixture.WriteFile(Path.Combine(root, "node_modules", "pkg", "index.js"), 5);
        });
        await s.Sources.SetExclusionsAsync(s.Source.Id, ["*.LOG", "node_modules"], Ct);

        var result = await s.ScanAsync();

        Assert.Equal(3, result.Added);
        Assert.Equal(["*.LOG", "node_modules"], await s.Sources.GetExclusionsAsync(s.Source.Id, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => s.Sources.SetExclusionsAsync(s.Source.Id, [@"C:\full\path"], Ct));
    }

    [Fact]
    public async Task Unicode_and_long_paths_are_indexed()
    {
        using var s = await Setup.CreateAsync(root =>
        {
            var deep = Path.Combine(root, string.Join('\\', Enumerable.Repeat("çok-uzun-klasör-adı-文档", 12)));
            HybridFixture.WriteFile(Path.Combine(deep, "dosya 📁.txt"), 42);
        });

        var result = await s.ScanAsync();

        Assert.Equal(1, result.Added);
        var item = Assert.Single((await s.Library.Catalog.QueryItemsAsync(new ItemQuery(), Ct)).Items);
        Assert.Equal("dosya 📁.txt", item.DisplayName);
        Assert.True(Assert.Single(await s.Library.Catalog.GetLocationsAsync(item.Id, Ct)).Path!.Length > 260);
    }

    [Fact]
    public async Task Larger_tree_is_indexed_in_batches_and_timing_is_reported()
    {
        const int files = 3000;
        using var s = await Setup.CreateAsync(root =>
        {
            for (var i = 0; i < files; i++)
            {
                HybridFixture.WriteFile(Path.Combine(root, $"dir{i % 60:D2}", $"file{i:D5}.dat"), 16, i);
            }
        });

        var first = await s.ScanAsync();
        var second = await s.ScanAsync();

        Assert.Equal(files, first.Added);
        Assert.Equal(files, second.FilesSeen);
        Assert.Equal(0, second.Added + second.Updated + second.MarkedMissing);
        Assert.Equal(files, await s.Library.Catalog.CountItemsAsync(new ItemQuery(), Ct));
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Initial scan of {files} files: {first.Duration.TotalMilliseconds:N0} ms; rescan: {second.Duration.TotalMilliseconds:N0} ms");
    }

    private sealed class SyncProgress(Action<ScanProgress> handler) : IProgress<ScanProgress>
    {
        public void Report(ScanProgress value) => handler(value);
    }
}
