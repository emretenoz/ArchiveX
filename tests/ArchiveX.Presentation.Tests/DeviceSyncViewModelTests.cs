using ArchiveX.App.Services;
using ArchiveX.App.ViewModels;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Sources;
using ArchiveX.Application.Sync;
using ArchiveX.Presentation.Tests.Support;
using ArchiveX.Tests.Support;

namespace ArchiveX.Presentation.Tests;

/// <summary>
/// Phase 16 Devices &amp; sync view model on real libraries and services, with the real .resw strings in both languages (the localizer
/// throws for a missing key): identity, export preview and export, import review with paged conflicts and resolutions, LAN off by
/// default, pairing with the code shown to both users, and an approved file transfer between two hosts.
/// </summary>
[Collection("DeviceSync LAN")]
public class DeviceSyncViewModelTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(PresentationHost Host, DeviceSyncViewModel Vm)> CreateAsync(string language = "en-US")
    {
        var host = await PresentationHost.CreateAsync(null, language);
        var vm = host.Get<DeviceSyncViewModel>();
        await vm.LoadAsync();
        return (host, vm);
    }

    /// <summary>
    /// SR-04: what the LAN receive path leads to — the package is opened as received from the authenticated paired device
    /// <paramref name="sender"/> (pairing itself is covered by the LAN tests) and the page shows its review.
    /// </summary>
    private static async Task OpenReceivedAsync(DeviceSyncViewModel vm, PresentationHost receiver, PresentationHost sender, string path)
    {
        var review = await receiver.Get<MetadataImportService>().OpenReceivedAsync(path, sender.Get<IDeviceIdentityStore>().GetIdentity().DeviceId, null, Ct);
        await vm.ResumeImportAsync(review.Import.Id);
    }

    private static async Task<List<Guid>> SeedAsync(TestLibrary lib, int count)
    {
        var root = lib.Directory.Combine("Klasör");
        Directory.CreateDirectory(root);
        var source = await lib.Get<ISourceService>().RegisterAsync(root, null, Ct);
        var ids = new List<Guid>();
        for (var i = 0; i < count; i++)
        {
            var path = Path.Combine(root, $"dosya{i}.txt");
            await File.WriteAllTextAsync(path, new string('x', 100 + i), Ct);
            var item = await lib.Catalog.AddItemAsync(new NewLibraryItem($"dosya{i}.txt", 100 + i) { Description = "açıklama " + i },
                new NewReferencedLocation(path, 100 + i) { SourceId = source.Id, LastWriteUtc = File.GetLastWriteTimeUtc(path) }, Ct);
            ids.Add(item.Id);
        }

        var tag = await lib.Tags.CreateAsync("Önemli", "#FF0000", Ct);
        await lib.Tags.AssignAsync(tag.Id, ids, Ct);
        await lib.Catalog.SetFavoriteAsync([ids[0]], true, Ct);
        return ids;
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("tr-TR")]
    public async Task The_page_loads_with_LAN_off_and_this_devices_identity(string language)
    {
        var (host, vm) = await CreateAsync(language);
        using var _ = host;
        using var __ = vm;
        Assert.True(vm.IdentityUsable);
        Assert.False(vm.IdentityBlocked);
        Assert.Equal(8, vm.DeviceIdText.Length);
        Assert.Matches("^([0-9A-F]{4} ){3}[0-9A-F]{4}$", vm.KeyPinText);
        Assert.False(vm.LanEnabled);
        Assert.False(vm.CanStartReceiving);
        Assert.Equal(host.Localizer.GetString("Sync_LanDisabled"), vm.LanStateText);
        Assert.Equal(host.Localizer.GetString("Sync_ScopeAll"), vm.ScopeOptions[0].Label);
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("tr-TR")]
    public async Task Export_preview_then_export_then_review_resolve_and_apply_on_another_library(string language)
    {
        var (a, vmA) = await CreateAsync(language);
        var (b, vmB) = await CreateAsync(language);
        using var _ = a;
        using var __ = b;
        using var ___ = vmA;
        using var ____ = vmB;
        var ids = await SeedAsync(a.Library, 130);
        await vmA.LoadAsync();
        vmA.IncludeMedia = true;
        vmA.IncludeMediaLocation = true;
        vmA.IncludeContentText = true;
        await vmA.PreviewExportAsync();
        Assert.True(vmA.HasExportPreview);
        Assert.Contains(a.Localizer.Format("Sync_PreviewItems", 130.ToString("N0", System.Globalization.CultureInfo.CurrentCulture)), vmA.ExportPreviewLines);
        var path = a.Library.Directory.Combine("paket" + PortableFormat.FileExtension);
        await vmA.ExportAsync(path);
        Assert.True(File.Exists(path));
        Assert.Equal(NoticeSeverity.Success, vmA.MessageSeverity);

        // B has the same items already (an earlier import) and different local edits: conflicts to review, page by page.
        await vmB.OpenPackageAsync(path);
        while (vmB.HasMoreChanges)
        {
            await vmB.LoadMoreChangesAsync(); // RA-03: Apply makes only the changes the page has shown (130 new items: two pages)
        }

        await vmB.ApplyImportAsync();
        foreach (var id in ids)
        {
            await b.Library.Catalog.SetDescriptionAsync(id, "B " + id.ToString("N")[..4], Ct);
            await a.Library.Catalog.SetDescriptionAsync(id, "A " + id.ToString("N")[..4], Ct);
        }

        await vmA.ExportAsync(path);
        await vmB.OpenPackageAsync(path);
        Assert.True(vmB.HasReview);
        Assert.NotEmpty(vmB.ReviewLines);
        Assert.Equal(DeviceSyncViewModel.ConflictPageSize, vmB.Conflicts.Count);
        Assert.True(vmB.HasMoreConflicts);
        Assert.False(vmB.CanApply); // unresolved conflicts block the apply
        await vmB.LoadMoreConflictsAsync();
        Assert.Equal(130, vmB.Conflicts.Count);
        var first = vmB.Conflicts[0];
        Assert.StartsWith("B ", first.LocalText, StringComparison.Ordinal);
        Assert.StartsWith("A ", first.IncomingText, StringComparison.Ordinal);
        // Phase 18: the spoken row says which value is where and that a decision is needed.
        Assert.Equal(b.Localizer.Format("Sync_ConflictAccessible", first.Title, first.FieldText, first.LocalText, first.IncomingText, first.ResolutionText),
            first.AccessibleName);

        vmB.SelectedConflict = first;
        await vmB.ResolveAsync(ConflictResolution.AcceptIncoming, all: false);
        Assert.False(vmB.CanApply);
        while (vmB.HasMoreConflicts)
        {
            await vmB.LoadMoreConflictsAsync(); // RA-03: "for every conflict shown" decides only the conflicts on screen
        }

        await vmB.ResolveAsync(ConflictResolution.KeepLocal, all: true);
        Assert.True(vmB.CanApply);
        await vmB.ApplyImportAsync();
        Assert.False(vmB.HasReview);
        Assert.Contains(vmB.Imports, r => r.StateText == b.Localizer.GetString("Sync_ImportStateCompleted"));
        // Every conflict was decided "keep local" except the first one (the selected conflict was then overwritten by "all"), so
        // B keeps its own descriptions.
        Assert.StartsWith("B ", (await b.Library.Catalog.GetItemAsync(ids[5], Ct))!.Description, StringComparison.Ordinal);
    }

    /// <summary>
    /// Check #2 (CHECK2-007): the review lists each change without a conflict with the value on this device and the value after the
    /// import, in the UI language; a review that the package was analysed again behind is not applied, and the page says so.
    /// </summary>
    [Theory]
    [InlineData("en-US")]
    [InlineData("tr-TR")]
    public async Task The_review_shows_each_change_with_both_values_and_a_stale_review_is_not_applied(string language)
    {
        var (a, vmA) = await CreateAsync(language);
        var (b, vmB) = await CreateAsync(language);
        using var _ = a;
        using var __ = b;
        using var ___ = vmA;
        using var ____ = vmB;
        var ids = await SeedAsync(a.Library, 3);
        await vmA.LoadAsync();
        var path = a.Library.Directory.Combine("paket" + PortableFormat.FileExtension);
        await vmA.ExportAsync(path);
        await OpenReceivedAsync(vmB, b, a, path); // SR-04: paired devices, received over the LAN
        await vmB.ApplyImportAsync();
        await a.Library.Catalog.SetDescriptionAsync(ids[1], "yeni değer", Ct);
        await vmA.ExportAsync(path);

        await OpenReceivedAsync(vmB, b, a, path);

        var row = Assert.Single(vmB.Changes);
        Assert.Equal("dosya1.txt", row.Title);
        Assert.Equal(b.Localizer.GetString("Sync_FieldDescription"), row.FieldText);
        Assert.Equal(b.Localizer.GetString("Sync_ChangeUpdate"), row.KindText);
        Assert.Equal("açıklama 1", row.LocalText);
        Assert.Equal("yeni değer", row.IncomingText);
        Assert.Equal(b.Localizer.Format("Sync_ChangeAccessible", row.Title, row.FieldText, row.KindText, row.LocalText, row.IncomingText), row.AccessibleName);
        Assert.Equal(b.Localizer.Format("Sync_ChangeSummaryTotal", 1.ToString("N0", System.Globalization.CultureInfo.CurrentCulture)), vmB.ChangeSummary);
        Assert.True(vmB.CanApply);

        // The package is analysed again behind this screen (another window, the same import).
        await b.Get<MetadataImportService>().UpdateOptionsAsync(vmB.ReviewId!.Value, new ImportOptions { MatchByContent = false }, null, Ct);
        await vmB.ApplyImportAsync();

        Assert.Equal(NoticeSeverity.Warning, vmB.MessageSeverity);
        Assert.Equal(b.Localizer.GetString("Sync_ReviewStale"), vmB.Message);
        Assert.True(vmB.HasReview);
        Assert.Equal("açıklama 1", (await b.Library.Catalog.GetItemAsync(ids[1], Ct))!.Description);

        await vmB.ApplyImportAsync(); // the page now shows the current analysis
        Assert.False(vmB.HasReview);
        Assert.Equal("yeni değer", (await b.Library.Catalog.GetItemAsync(ids[1], Ct))!.Description);
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("tr-TR")]
    public async Task A_refused_own_package_is_explained_in_the_user_language(string language)
    {
        // Phase 18 walk: the reason was the English exception text inside a Turkish sentence.
        var (host, vm) = await CreateAsync(language);
        using var _ = host;
        using var __ = vm;
        await SeedAsync(host.Library, 2);
        var path = host.Library.Directory.Combine("kendi.axmeta");
        await vm.ExportAsync(path);

        await vm.OpenPackageAsync(path);

        Assert.Equal(NoticeSeverity.Error, vm.MessageSeverity);
        Assert.Equal(host.Localizer.Format("Sync_PackageRefused", host.Localizer.Text("Sync_Problem_OwnPackage")), vm.Message);
        if (language == "tr-TR")
        {
            Assert.DoesNotContain("package", vm.Message, StringComparison.OrdinalIgnoreCase);
        }

        Assert.False(vm.HasReview);
    }

    /// <summary>
    /// RA-03: Apply makes only the changes the page has shown. With more changes than one page, the ones behind "more" were never
    /// on screen and are left alone (and reported); after showing them, a second import applies them.
    /// </summary>
    [Fact]
    public async Task Apply_makes_only_the_changes_the_page_has_shown()
    {
        var (a, vmA) = await CreateAsync();
        var (b, vmB) = await CreateAsync();
        using var _ = a;
        using var __ = b;
        using var ___ = vmA;
        using var ____ = vmB;
        var ids = await SeedAsync(a.Library, DeviceSyncViewModel.ConflictPageSize + 20);
        var path = a.Library.Directory.Combine("paket" + PortableFormat.FileExtension);
        await vmA.ExportAsync(path);
        await OpenReceivedAsync(vmB, b, a, path); // SR-04: paired devices, received over the LAN
        while (vmB.HasMoreChanges)
        {
            await vmB.LoadMoreChangesAsync();
        }

        await vmB.ApplyImportAsync();
        foreach (var id in ids)
        {
            await a.Library.Catalog.SetDescriptionAsync(id, "yeni " + id.ToString("N")[..6], Ct);
        }

        await vmA.ExportAsync(path);
        await OpenReceivedAsync(vmB, b, a, path);
        Assert.Equal(DeviceSyncViewModel.ConflictPageSize, vmB.Changes.Count);
        Assert.True(vmB.HasMoreChanges);
        var shown = vmB.Changes.Select(r => r.Title).ToHashSet(StringComparer.Ordinal);

        await vmB.ApplyImportAsync();

        Assert.False(vmB.HasReview);
        var unchanged = 0;
        foreach (var id in ids)
        {
            var item = (await b.Library.Catalog.GetItemAsync(id, Ct))!;
            if (shown.Contains(item.DisplayName))
            {
                Assert.StartsWith("yeni ", item.Description, StringComparison.Ordinal);
            }
            else
            {
                Assert.StartsWith("açıklama ", item.Description, StringComparison.Ordinal);
                unchanged++;
            }
        }

        Assert.Equal(20, unchanged);
    }

    /// <summary>RA-03: names and values from a package are shown with bidi and control characters neutralised.</summary>
    [Fact]
    public async Task Package_text_is_shown_with_bidi_and_control_characters_neutralised()
    {
        var (a, vmA) = await CreateAsync();
        var (b, vmB) = await CreateAsync();
        using var _ = a;
        using var __ = b;
        using var ___ = vmA;
        using var ____ = vmB;
        await SeedAsync(a.Library, 1);
        var root = a.Library.Directory.Combine("Klasör");
        var file = Path.Combine(root, "fatura.txt");
        await File.WriteAllTextAsync(file, "x", Ct);
        await a.Library.Catalog.AddItemAsync(new NewLibraryItem("fatura‮txt.exe", 1) { Description = "satır‮bir\u0007" },
            new NewReferencedLocation(file, 1) { LastWriteUtc = File.GetLastWriteTimeUtc(file) }, Ct);
        var path = a.Library.Directory.Combine("paket" + PortableFormat.FileExtension);
        await vmA.ExportAsync(path);

        await vmB.OpenPackageAsync(path);

        var row = Assert.Single(vmB.Changes, r => r.Title.StartsWith("fatura", StringComparison.Ordinal));
        foreach (var text in new[] { row.Title, row.LocalText, row.IncomingText, row.AccessibleName })
        {
            Assert.DoesNotContain('‮', text);
            Assert.DoesNotContain('\u0007', text);
        }
    }

    /// <summary>
    /// RA-03 residual: "for every conflict shown" decides the conflicts on screen only. With more conflicts than one page, those behind
    /// "more" were never seen and still need a decision; the import cannot be applied until they have one.
    /// </summary>
    [Fact]
    public async Task Resolving_all_decides_only_the_conflicts_on_screen()
    {
        var (a, vmA) = await CreateAsync();
        var (b, vmB) = await CreateAsync();
        using var _ = a;
        using var __ = b;
        using var ___ = vmA;
        using var ____ = vmB;
        var ids = await SeedAsync(a.Library, DeviceSyncViewModel.ConflictPageSize + 30);
        var path = a.Library.Directory.Combine("paket" + PortableFormat.FileExtension);
        await vmA.ExportAsync(path);
        await vmB.OpenPackageAsync(path);
        while (vmB.HasMoreChanges)
        {
            await vmB.LoadMoreChangesAsync();
        }

        await vmB.ApplyImportAsync();
        foreach (var id in ids)
        {
            await b.Library.Catalog.SetDescriptionAsync(id, "B " + id.ToString("N")[..4], Ct);
            await a.Library.Catalog.SetDescriptionAsync(id, "A " + id.ToString("N")[..4], Ct);
        }

        await vmA.ExportAsync(path);
        await vmB.OpenPackageAsync(path);
        Assert.Equal(DeviceSyncViewModel.ConflictPageSize, vmB.Conflicts.Count);
        var onScreen = vmB.Conflicts.Select(c => c.Title).ToHashSet(StringComparer.Ordinal);

        await vmB.ResolveAsync(ConflictResolution.AcceptIncoming, all: true);

        Assert.False(vmB.CanApply); // the 30 conflicts nobody has seen still need a decision
        var review = await b.Get<MetadataImportService>().GetReviewAsync(vmB.ReviewId!.Value, Ct);
        Assert.Equal(30, review.UnresolvedConflicts);
        while (vmB.HasMoreConflicts)
        {
            await vmB.LoadMoreConflictsAsync();
        }

        await vmB.ResolveAsync(ConflictResolution.KeepLocal, all: true);
        Assert.True(vmB.CanApply);
        await vmB.ApplyImportAsync();
        Assert.False(vmB.HasReview);
        foreach (var id in ids)
        {
            var item = (await b.Library.Catalog.GetItemAsync(id, Ct))!;
            Assert.StartsWith("B ", item.Description, StringComparison.Ordinal); // the last decision for all loaded rows: keep local
        }

        Assert.Equal(DeviceSyncViewModel.ConflictPageSize, onScreen.Count);
    }

    /// <summary>RA-03 residual: invisible characters (zero-width, word joiner, byte order mark) are made visible in the review.</summary>
    [Fact]
    public async Task Package_text_is_shown_with_invisible_characters_made_visible()
    {
        var (a, vmA) = await CreateAsync();
        var (b, vmB) = await CreateAsync();
        using var _ = a;
        using var __ = b;
        using var ___ = vmA;
        using var ____ = vmB;
        await SeedAsync(a.Library, 1);
        var root = a.Library.Directory.Combine("Klasör");
        var file = Path.Combine(root, "rapor.txt");
        await File.WriteAllTextAsync(file, "x", Ct);
        await a.Library.Catalog.AddItemAsync(new NewLibraryItem("ra​por.txt", 1) { Description = "gö‌rü‍nmez⁠ ﻿metin‎" },
            new NewReferencedLocation(file, 1) { LastWriteUtc = File.GetLastWriteTimeUtc(file) }, Ct);
        var path = a.Library.Directory.Combine("paket" + PortableFormat.FileExtension);
        await vmA.ExportAsync(path);

        await vmB.OpenPackageAsync(path);

        var row = Assert.Single(vmB.Changes, r => r.Title.StartsWith("ra", StringComparison.Ordinal));
        foreach (var text in new[] { row.Title, row.LocalText, row.IncomingText, row.FullIncomingText, row.AccessibleName })
        {
            foreach (var invisible in new[] { '​', '‌', '‍', '⁠', '﻿', '‎' })
            {
                Assert.DoesNotContain(invisible, text);
            }
        }

        Assert.Contains("ra�por.txt", row.Title, StringComparison.Ordinal);
    }

    /// <summary>
    /// SR-04: a file says on the review that it uses no earlier agreement; an inbox package whose sender is no longer paired is opened
    /// like a file.
    /// </summary>
    [Theory]
    [InlineData("en-US")]
    [InlineData("tr-TR")]
    public async Task A_file_and_an_inbox_package_from_an_unpaired_device_are_reviewed_as_files(string language)
    {
        var (a, vmA) = await CreateAsync(language);
        var (b, vmB) = await CreateAsync(language);
        using var _ = a;
        using var __ = b;
        using var ___ = vmA;
        using var ____ = vmB;
        await SeedAsync(a.Library, 2);
        var path = a.Library.Directory.Combine("paket" + PortableFormat.FileExtension);
        await vmA.ExportAsync(path);

        await vmB.OpenPackageAsync(path);
        Assert.Contains(b.Localizer.GetString("Sync_ReviewFromFile"), vmB.ReviewLines);
        await vmB.DiscardImportAsync();

        var sender = a.Get<IDeviceIdentityStore>().GetIdentity().DeviceId;
        await vmB.OpenReceivedPackageAsync(new SyncInboxRow(Guid.NewGuid(), path, sender, "paket", string.Empty));
        Assert.True(vmB.HasReview);
        Assert.False((await b.Get<MetadataImportService>().GetReviewAsync(vmB.ReviewId!.Value, Ct)).PeerAuthenticated);
        Assert.Contains(b.Localizer.GetString("Sync_ReviewFromFile"), vmB.ReviewLines);

        await OpenReceivedAsync(vmB, b, a, path);
        Assert.DoesNotContain(b.Localizer.GetString("Sync_ReviewFromFile"), vmB.ReviewLines);
    }

    [Fact]
    public async Task A_refused_package_is_explained_and_changes_nothing()
    {
        var (host, vm) = await CreateAsync();
        using var _ = host;
        using var __ = vm;
        var path = host.Library.Directory.Combine("bozuk.axmeta");
        await File.WriteAllTextAsync(path, "not a package", Ct);
        await vm.OpenPackageAsync(path);
        Assert.Equal(NoticeSeverity.Error, vm.MessageSeverity);
        Assert.False(vm.HasReview);
        Assert.Empty(vm.Imports);
    }

    [Fact]
    public async Task LAN_pairing_shows_the_same_code_and_an_approved_transfer_arrives()
    {
        var (a, vmA) = await CreateAsync();
        var (b, vmB) = await CreateAsync();
        using var _ = a;
        using var __ = b;
        using var ___ = vmA;
        using var ____ = vmB;
        var ids = await SeedAsync(a.Library, 3);
        await vmA.LoadAsync();

        await vmB.SetLanEnabledAsync(true);
        Assert.True(vmB.LanEnabled);
        Assert.True(vmB.CanStartReceiving);
        vmB.AllowPairing = true;
        vmB.LoopbackOnly = true;
        await vmB.StartReceivingAsync();
        Assert.True(vmB.IsReceiving);
        Assert.Contains("127.0.0.1:", vmB.SessionText, StringComparison.Ordinal);
        var port = b.Get<ILanSyncService>().Session!.Port;

        string? codeA = null, codeB = null;
        vmA.PairingPromptRequested += (_, p) => { codeA = p.Code; p.Confirm(true); };
        vmB.PairingPromptRequested += (_, p) => { codeB = p.Code; p.Confirm(true); };
        await vmA.SetLanEnabledAsync(true);
        vmA.RemoteAddress = "127.0.0.1:" + port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await vmA.PairAsync();
        Assert.Equal(NoticeSeverity.Success, vmA.MessageSeverity);
        Assert.NotNull(codeA);
        Assert.Equal(codeA, codeB);
        Assert.Single(vmA.PairedDevices);

        // B stores the pairing on its own session thread once it has read A's confirmation, which can be a moment after A's call
        // returns (the page then refreshes from StateChanged). Wait for B's service, then check B's page (Check #2: seen once in a
        // full-suite run as an empty list).
        for (var i = 0; i < 200 && b.Get<ILanSyncService>().PairedDevices.Count == 0; i++)
        {
            await Task.Delay(25, Ct);
        }

        await vmB.LoadAsync();
        Assert.Single(vmB.PairedDevices);

        // Transfer: plan (preview lines), the receiving page shows the offer and approves into a folder.
        var destination = b.Library.Directory.Combine("Gelen");
        Directory.CreateDirectory(destination);
        IReadOnlyList<string>? offerLines = null;
        vmB.IncomingTransferRequested += (_, r) =>
        {
            offerLines = vmB.DescribeOffer(r, destination);
            r.Approve(destination);
        };
        vmA.SelectedTransferScope = vmA.ScopeOptions.First(o => o.Key == "all");
        await vmA.PlanTransferAsync();
        Assert.True(vmA.HasTransferPlan);
        Assert.True(vmA.CanSendPlan);
        Assert.Contains(vmA.TransferPreviewLines, l => l.Contains('3', StringComparison.Ordinal));
        await vmA.SendPlanAsync();
        Assert.Equal(NoticeSeverity.Success, vmA.MessageSeverity);
        Assert.NotNull(offerLines);
        Assert.Contains(offerLines!, l => l == b.Localizer.GetString("Sync_OfferPolicy"));
        Assert.Equal(3, Directory.EnumerateFiles(destination).Count());
        Assert.NotEmpty(vmA.Transfers);
        Assert.Equal(3, ids.Count);

        // Revoke, stop, disable: nothing listens any more.
        vmB.SelectedPeer = vmB.PairedDevices[0];
        await vmB.RevokeAsync();
        Assert.Empty(vmB.PairedDevices);
        await vmB.StopReceivingAsync();
        Assert.False(vmB.IsReceiving);
        await vmB.SetLanEnabledAsync(false);
        Assert.False(vmB.LanEnabled);
    }
}
