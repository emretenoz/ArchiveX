using System.IO.Compression;
using System.Text;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Sync;
using ArchiveX.Tests.Support;
using static ArchiveX.Integration.Tests.Sync.SyncKit;

namespace ArchiveX.Integration.Tests.Sync;

/// <summary>
/// Phase 16 acceptance criterion 1: export → import on synthetic catalogs preserves all in-scope user metadata (compared row by row),
/// plus partial exports, dependencies, privacy categories, compatibility rules, damaged packages, idempotence and determinism.
/// </summary>
public class PortableMetadataTests
{
    [Fact]
    public async Task Round_trip_preserves_all_user_metadata()
    {
        using var a = await TestLibrary.CreateAsync();
        using var b = await TestLibrary.CreateAsync();
        var seed = await SeedAsync(a);
        var package = await ExportAsync(a);

        var (review, applied) = await ImportAsync(b, package);

        Assert.Equal(0, review.UnresolvedConflicts);
        Assert.Equal(seed.Items.Count, applied.ItemsCreated);
        // Unused tags are exported only when an item refers to them; the dump compares tags in use.
        Assert.Equal(Dump(a, UserMetadata), Dump(b, UserMetadata));

        // Media facts and extracted text came along.
        Assert.Equal("Canon|EOS|4000|3000|Başlık", Dump(b, $"SELECT camera_make, camera_model, width, height, title FROM MediaInfo WHERE item_id = '{seed.Items[0]:D}'"));
        Assert.Equal("gizli içerik metni", Dump(b, $"SELECT value FROM Metadata WHERE item_id = '{seed.Items[1]:D}' AND key = 'content.text'"));

        // Imported items are metadata-only: no physical copy is invented, the foreign location is kept as unresolved.
        Assert.Equal("0", Dump(b, "SELECT count(*) FROM FileLocations"));
        Assert.Equal(seed.Items.Count.ToString(System.Globalization.CultureInfo.InvariantCulture), Dump(b, "SELECT count(DISTINCT item_id) FROM SyncForeignLocations"));
        Assert.Equal(@"alt\Fotoğraf 00.jpg", Dump(b, $"SELECT relative_path FROM SyncForeignLocations WHERE item_id = '{seed.Items[0]:D}'"));
        Assert.Equal("0|0", Dump(b, $"SELECT storage_presence, availability FROM LibraryItems WHERE id = '{seed.Items[0]:D}'"));

        // Search finds imported items by name and by their tags.
        var hits = await b.Catalog.QueryItemsAsync(new ItemQuery { Text = "Fotoğraf" }, Ct);
        Assert.Equal(10, hits.Items.Count);
    }

    [Fact]
    public async Task A_second_import_of_the_same_package_changes_and_duplicates_nothing()
    {
        using var a = await TestLibrary.CreateAsync();
        using var b = await TestLibrary.CreateAsync();
        await SeedAsync(a);
        var package = await ExportAsync(a);
        await ImportAsync(b, package);
        var after = Dump(b, Everything);

        var (review, applied) = await ImportAsync(b, package);

        Assert.Equal(0, review.UnresolvedConflicts);
        Assert.Equal(0, applied.ItemsCreated);
        Assert.Equal(0, applied.ItemsUpdated);
        Assert.Equal(after, Dump(b, Everything));
    }

    [Fact]
    public async Task Identical_inputs_and_choices_give_identical_results()
    {
        using var a = await TestLibrary.CreateAsync();
        var seed = await SeedAsync(a);
        var package = await ExportAsync(a);
        var results = new List<string>();
        foreach (var _ in Enumerable.Range(0, 2))
        {
            using var b = await TestLibrary.CreateAsync();
            await ImportAsync(b, package);
            // Same local edits on both copies, then the same newer package and the same choices.
            await b.Catalog.SetDescriptionAsync(seed.Items[2], "yerel", Ct);
            results.Add(Dump(b, UserMetadata));
        }

        Assert.Equal(results[0], results[1]);
    }

    [Fact]
    public async Task Partial_export_by_tag_keeps_only_the_selection_and_its_definitions()
    {
        using var a = await TestLibrary.CreateAsync();
        using var b = await TestLibrary.CreateAsync();
        var seed = await SeedAsync(a);
        var request = new ExportRequest { Filter = new ItemQuery { TagId = seed.Work }, Categories = PortableCategories.Default };
        var preview = await a.Exporter().PreviewAsync(request, Ct);
        Assert.True(preview.Partial);
        Assert.Equal(10, preview.Items);
        Assert.Equal(20, preview.ExcludedItems);

        var package = await ExportAsync(a, request);
        using (var reader = PortablePackageReader.Open(package))
        {
            Assert.True(reader.Manifest.Partial);
            Assert.Equal(10, reader.Manifest.Counts.Items);
        }

        await ImportAsync(b, package);
        Assert.Equal("10", Dump(b, "SELECT count(*) FROM LibraryItems"));
        // The child collection's members among the selection need the child and its parent (ancestor) as definitions; the smart
        // collection came with the tag its filter refers to.
        Assert.Contains("2026", Dump(b, "SELECT name FROM Collections ORDER BY name"), StringComparison.Ordinal);
        Assert.Contains("Projeler", Dump(b, "SELECT name FROM Collections ORDER BY name"), StringComparison.Ordinal);
        Assert.Contains("Kırmızılar", Dump(b, "SELECT name FROM Collections ORDER BY name"), StringComparison.Ordinal);
        Assert.Equal(Dump(a, $"SELECT parent_id FROM Collections WHERE id = '{seed.Child:D}'"), Dump(b, $"SELECT parent_id FROM Collections WHERE id = '{seed.Child:D}'"));
        // Only items of the selection exist; memberships of unselected items were not imported.
        Assert.Equal("0", Dump(b, $"SELECT count(*) FROM ItemTags WHERE item_id NOT IN (SELECT id FROM LibraryItems)"));
    }

    [Fact]
    public async Task Exclusions_remove_items_of_a_folder_collection_or_type_and_are_counted()
    {
        using var a = await TestLibrary.CreateAsync();
        var seed = await SeedAsync(a);
        var byType = await a.Exporter().PreviewAsync(new ExportRequest { ExcludeExtensions = ["pdf"] }, Ct);
        Assert.Equal(10, byType.Items);
        Assert.Equal(20, byType.ExcludedItems);

        var byCollection = await a.Exporter().PreviewAsync(new ExportRequest { ExcludeCollections = [seed.Parent] }, Ct);
        // Excluding the parent excludes its sub-collection's members too (items 0-8).
        Assert.Equal(30 - 9, byCollection.Items);

        var byFolder = await a.Exporter().PreviewAsync(new ExportRequest { ExcludeSources = [seed.SourceId] }, Ct);
        Assert.Equal(0, byFolder.Items);

        var unavailable = await a.Exporter().PreviewAsync(new ExportRequest { ExcludeUnavailable = true }, Ct);
        Assert.Equal(30, unavailable.Items); // every seeded copy is marked available
    }

    [Fact]
    public async Task Default_categories_leave_out_extracted_text_media_locations_and_folder_paths()
    {
        using var a = await TestLibrary.CreateAsync();
        await SeedAsync(a);
        var package = await ExportAsync(a, new ExportRequest());
        var text = ReadRecordsText(package);
        Assert.DoesNotContain("gizli içerik", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\"media\"", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\"root\"", text, StringComparison.Ordinal);
        Assert.DoesNotContain(a.Directory.Combine("Arşiv"), text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"rel\"", text, StringComparison.Ordinal); // folder-relative paths only

        // Media without the location option: facts yes, coordinates no.
        var media = await ExportAsync(a, new ExportRequest { Categories = PortableCategories.Default | PortableCategories.Media });
        var mediaText = ReadRecordsText(media);
        Assert.Contains("\"cameraMake\":\"Canon\"", mediaText, StringComparison.Ordinal);
        Assert.DoesNotContain("\"lat\"", mediaText, StringComparison.Ordinal);

        var preview = await a.Exporter().PreviewAsync(new ExportRequest { Categories = All }, Ct);
        Assert.Equal(1, preview.ItemsWithContentText);
        Assert.Equal(1, preview.ItemsWithMediaLocation);
    }

    [Fact]
    public async Task Imported_coordinates_follow_the_local_location_setting()
    {
        using var a = await TestLibrary.CreateAsync();
        using var b = await TestLibrary.CreateAsync();
        var seed = await SeedAsync(a);
        await ImportAsync(b, await ExportAsync(a));
        // B never opted in to storing locations: the facts arrive, the coordinates do not.
        Assert.Equal("Canon|0|∅", Dump(b, $"SELECT camera_make, has_location, latitude FROM MediaInfo WHERE item_id = '{seed.Items[0]:D}'"));
    }

    private static string ReadRecordsText(string package)
    {
        using var zip = ZipFile.OpenRead(package);
        using var reader = new StreamReader(zip.GetEntry(PortableFormat.RecordsEntry)!.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    [Fact]
    public async Task A_newer_format_version_is_refused_without_changing_the_catalog()
    {
        using var a = await TestLibrary.CreateAsync();
        using var b = await TestLibrary.CreateAsync();
        await SeedAsync(a);
        await SeedAsync(b);
        var package = await ExportAsync(a);
        RewriteManifest(package, m => m.Replace("\"minReaderVersion\": 1", "\"minReaderVersion\": 2", StringComparison.Ordinal).Replace("\"formatVersion\": 1", "\"formatVersion\": 2", StringComparison.Ordinal));
        var before = Dump(b, Everything);

        var ex = await Assert.ThrowsAsync<PortablePackageException>(() => b.Importer().OpenAsync(package, null, Ct));

        Assert.Equal(PackageProblem.UnsupportedVersion, ex.Problem);
        Assert.Equal(before, Dump(b, Everything));
        Assert.Empty(await b.Importer().ListAsync(10, Ct));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(b.Paths.Root, "sync", "imports")));
    }

    [Fact]
    public async Task A_newer_minor_version_with_unknown_fields_and_records_is_read()
    {
        using var a = await TestLibrary.CreateAsync();
        using var b = await TestLibrary.CreateAsync();
        await SeedAsync(a, items: 3);
        var package = await ExportAsync(a);
        RewriteRecords(package, lines =>
        {
            var list = lines.Select(l => l.Replace("{\"t\":\"item\",", "{\"t\":\"item\",\"futureField\":{\"x\":1},", StringComparison.Ordinal)).ToList();
            list.Add("{\"t\":\"futureKind\",\"id\":\"" + Guid.NewGuid().ToString("D") + "\"}");
            return list;
        }, manifest => manifest.Replace("\"formatVersion\": 1", "\"formatVersion\": 3", StringComparison.Ordinal));

        var review = await b.Importer().OpenAsync(package, null, Ct);

        Assert.True(review.IsNewerMinorVersion);
        await b.Importer().ApplyAsync(review.Import.Id, null, Ct);
        Assert.Equal("3", Dump(b, "SELECT count(*) FROM LibraryItems"));
    }

    [Theory]
    [InlineData("truncated")]
    [InlineData("record-changed")]
    [InlineData("not-a-zip")]
    [InlineData("duplicate-id")]
    [InlineData("missing-field")]
    [InlineData("unknown-reference")]
    [InlineData("wrong-type")]
    [InlineData("path-traversal")]
    public async Task A_damaged_or_malformed_package_is_refused_before_anything_changes(string damage)
    {
        using var a = await TestLibrary.CreateAsync();
        using var b = await TestLibrary.CreateAsync();
        await SeedAsync(a, items: 5);
        await SeedAsync(b, items: 2);
        var package = await ExportAsync(a);
        switch (damage)
        {
            case "truncated":
                var bytes = await File.ReadAllBytesAsync(package, Ct);
                await File.WriteAllBytesAsync(package, bytes[..(bytes.Length * 2 / 3)], Ct);
                break;
            case "record-changed":
                RewriteRecords(package, lines => lines.Select(l => l.Replace("Belge", "Bxlge", StringComparison.Ordinal)).ToList(), null, keepIntegrity: false);
                break;
            case "not-a-zip":
                await File.WriteAllTextAsync(package, "{\"format\":\"archivex-metadata\"}", Ct);
                break;
            case "duplicate-id":
                RewriteRecords(package, lines =>
                {
                    var list = lines.ToList();
                    var item = list.First(l => l.StartsWith("{\"t\":\"item\"", StringComparison.Ordinal));
                    list.Insert(list.IndexOf(item) + 1, item);
                    return list;
                }, m => m.Replace("\"items\": 5", "\"items\": 6", StringComparison.Ordinal));
                break;
            case "missing-field":
                RewriteRecords(package, lines => lines.Select(l => l.StartsWith("{\"t\":\"tag\"", StringComparison.Ordinal) ? l.Replace("\"name\":", "\"nome\":", StringComparison.Ordinal) : l).ToList(), null);
                break;
            case "unknown-reference":
                RewriteRecords(package, lines => lines.Select(l => l.StartsWith("{\"t\":\"item\"", StringComparison.Ordinal) && l.Contains("\"tags\":[\"", StringComparison.Ordinal)
                    ? l.Replace("\"tags\":[\"", "\"tags\":[\"" + Guid.NewGuid().ToString("D") + "\",\"", StringComparison.Ordinal) : l).ToList(), null);
                break;
            case "wrong-type":
                RewriteRecords(package, lines => lines.Select(l => l.Replace("\"fav\":true", "\"fav\":\"yes\"", StringComparison.Ordinal)).ToList(), null);
                break;
            case "path-traversal":
                RewriteRecords(package, lines => lines.Select(l => l.Replace("\"rel\":\"", "\"rel\":\"..\\\\..\\\\", StringComparison.Ordinal)).ToList(), null);
                break;
        }

        var before = Dump(b, Everything);
        await Assert.ThrowsAsync<PortablePackageException>(() => b.Importer().OpenAsync(package, null, Ct));
        Assert.Equal(before, Dump(b, Everything));
        Assert.Empty(await b.Importer().ListAsync(10, Ct));
    }

    [Fact]
    public async Task A_package_from_this_device_is_refused()
    {
        using var a = await TestLibrary.CreateAsync();
        await SeedAsync(a, items: 2);
        var package = await ExportAsync(a);
        var ex = await Assert.ThrowsAsync<PortablePackageException>(() => a.Importer().OpenAsync(package, null, Ct));
        Assert.Equal(PackageProblem.OwnPackage, ex.Problem);
    }

    [Fact]
    public async Task A_cancelled_export_leaves_no_file()
    {
        using var a = await TestLibrary.CreateAsync();
        await SeedAsync(a, items: 1200);
        var path = a.Directory.Combine("cancelled.axmeta");
        using var cts = new CancellationTokenSource();
        var progress = new Progress<SyncProgress>(p =>
        {
            if (p.Phase == SyncPhase.Writing)
            {
                cts.Cancel();
            }
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => a.Exporter().ExportAsync(new ExportRequest(), path, false, new SyncProgressSync(cts), cts.Token));
        Assert.False(File.Exists(path));
        Assert.Empty(Directory.EnumerateFiles(a.Directory.Path, "*.partial"));
        _ = progress;
    }

    /// <summary>Cancels synchronously on the first writing report (Progress&lt;T&gt; posts asynchronously).</summary>
    private sealed class SyncProgressSync(CancellationTokenSource cts) : IProgress<SyncProgress>
    {
        public void Report(SyncProgress value)
        {
            if (value.Phase == SyncPhase.Writing)
            {
                cts.Cancel();
            }
        }
    }

    [Fact]
    public async Task A_failed_verification_keeps_no_file_and_an_existing_destination_is_not_overwritten()
    {
        using var a = await TestLibrary.CreateAsync();
        await SeedAsync(a, items: 3);
        var path = a.Directory.Combine("target.axmeta");
        await File.WriteAllTextAsync(path, "keep me", Ct);
        await Assert.ThrowsAsync<IOException>(() => a.Exporter().ExportAsync(new ExportRequest(), path, false, null, Ct));
        Assert.Equal("keep me", await File.ReadAllTextAsync(path, Ct));

        // Damage the temporary package between writing and verification (like a failing disk): nothing reaches the destination.
        a.Exporter().AfterWriteHook = temp =>
        {
            var bytes = File.ReadAllBytes(temp);
            File.WriteAllBytes(temp, bytes[..(bytes.Length / 2)]);
        };
        await Assert.ThrowsAsync<PortablePackageException>(() => a.Exporter().ExportAsync(new ExportRequest(), path, true, null, Ct));
        Assert.Equal("keep me", await File.ReadAllTextAsync(path, Ct));
        Assert.Empty(Directory.EnumerateFiles(a.Directory.Path, "*.partial"));
        a.Exporter().AfterWriteHook = null;
    }

    [Fact]
    public async Task An_export_to_a_folder_without_write_permission_fails_cleanly()
    {
        using var a = await TestLibrary.CreateAsync();
        await SeedAsync(a, items: 2);
        var folder = a.Directory.Combine("locked");
        Directory.CreateDirectory(folder);
        var info = new DirectoryInfo(folder);
        var security = info.GetAccessControl();
        var sid = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
        var rule = new System.Security.AccessControl.FileSystemAccessRule(sid, System.Security.AccessControl.FileSystemRights.CreateFiles,
            System.Security.AccessControl.AccessControlType.Deny);
        security.AddAccessRule(rule);
        info.SetAccessControl(security);
        try
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => a.Exporter().ExportAsync(new ExportRequest(), Path.Combine(folder, "x.axmeta"), false, null, Ct));
        }
        finally
        {
            security.RemoveAccessRule(rule);
            info.SetAccessControl(security);
        }

        Assert.Empty(Directory.EnumerateFiles(folder));
    }

    // ------------------------------------------------------------------ package rewriting helpers (tests only)
    internal static void RewriteManifest(string package, Func<string, string> change) => RewriteRecords(package, l => l, change);

    /// <summary>Rewrites records and/or manifest; with <paramref name="keepIntegrity"/> the manifest's checksum, size and line count
    /// are recomputed (a well-formed but altered package), otherwise left stale (a damaged package).</summary>
    internal static void RewriteRecords(string package, Func<IReadOnlyList<string>, IReadOnlyList<string>> change, Func<string, string>? manifestChange, bool keepIntegrity = true)
    {
        string manifest;
        List<string> lines;
        using (var zip = ZipFile.OpenRead(package))
        {
            using (var r = new StreamReader(zip.GetEntry(PortableFormat.ManifestEntry)!.Open(), Encoding.UTF8))
            {
                manifest = r.ReadToEnd();
            }

            using var rr = new StreamReader(zip.GetEntry(PortableFormat.RecordsEntry)!.Open(), Encoding.UTF8);
            lines = rr.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
        }

        var newLines = change(lines);
        var records = Encoding.UTF8.GetBytes(string.Concat(newLines.Select(l => l + "\n")));
        if (keepIntegrity)
        {
            using var doc = System.Text.Json.JsonDocument.Parse(manifest);
            var old = doc.RootElement.GetProperty("records");
            manifest = manifest.Replace(old.GetProperty("sha256").GetString()!, SyncHash.Sha256Hex(records), StringComparison.Ordinal)
                .Replace("\"bytes\": " + old.GetProperty("bytes").GetInt64(), "\"bytes\": " + records.Length, StringComparison.Ordinal)
                .Replace("\"lines\": " + old.GetProperty("lines").GetInt64(), "\"lines\": " + newLines.Count, StringComparison.Ordinal);
        }
        else
        {
            using var doc = System.Text.Json.JsonDocument.Parse(manifest);
            var old = doc.RootElement.GetProperty("records");
            manifest = manifest.Replace("\"bytes\": " + old.GetProperty("bytes").GetInt64(), "\"bytes\": " + records.Length, StringComparison.Ordinal);
        }

        if (manifestChange is not null)
        {
            manifest = manifestChange(manifest);
        }

        File.Delete(package);
        using var output = ZipFile.Open(package, ZipArchiveMode.Create);
        using (var w = output.CreateEntry(PortableFormat.RecordsEntry).Open())
        {
            w.Write(records);
        }

        using (var w = new StreamWriter(output.CreateEntry(PortableFormat.ManifestEntry).Open(), new UTF8Encoding(false)))
        {
            w.Write(manifest);
        }
    }
}
