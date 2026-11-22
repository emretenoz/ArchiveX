using ArchiveX.App.Services;
using ArchiveX.Presentation.Tests.Library;
using ArchiveX.Presentation.Tests.Support;

namespace ArchiveX.Presentation.Tests.Accessibility;

/// <summary>
/// Phase 18: what screen readers are given, tested on the real view models (real SQLite and services, resources read from the real
/// .resw files). These are ViewModel tests — the WinUI side (UI Automation names, notification events) is checked by the Axe.Windows
/// scan and the UIA walk in docs/ACCESSIBILITY.md.
/// </summary>
public class AccessibilityPresentationTests
{
    [Theory]
    [InlineData("en-US")]
    [InlineData("tr-TR")]
    public async Task A_library_row_announces_storage_availability_and_favorite_not_only_the_name(string language)
    {
        using var host = await PresentationHost.CreateAsync(language: language);
        await LibraryViewModelTests.AddItemsAsync(host, "report.pdf");
        var vm = await LibraryViewModelTests.OpenAsync(host);
        var row = Assert.Single(vm.Items);

        Assert.Equal(host.Localizer.Format("A11y_ItemRow", "report.pdf", row.StorageText, row.AvailabilityText), row.AccessibleName);

        var changed = new List<string?>();
        row.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        row.IsFavorite = true;

        Assert.Contains(nameof(row.AccessibleName), changed); // the UI Automation name follows the state
        Assert.EndsWith(", " + host.Localizer.Text("A11y_Favorite"), row.AccessibleName, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_renamed_row_updates_its_accessible_name()
    {
        using var host = await PresentationHost.CreateAsync();
        await LibraryViewModelTests.AddItemsAsync(host, "old.txt");
        var row = Assert.Single((await LibraryViewModelTests.OpenAsync(host)).Items);

        row.Name = "new.txt";

        Assert.StartsWith("new.txt, ", row.AccessibleName, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_search_announces_its_result_count_and_no_results()
    {
        using var host = await PresentationHost.CreateAsync();
        await LibraryViewModelTests.AddItemsAsync(host, "alpha one.jpg", "alpha two.jpg", "beta.jpg");
        var vm = await LibraryViewModelTests.OpenAsync(host);
        Assert.Empty(host.Announcer.Said); // opening a page announces nothing (the page title is read by focus)

        vm.SearchText = "alpha";
        await vm.SearchNowAsync();
        vm.SearchText = "zzz-nothing";
        await vm.SearchNowAsync();

        var said = host.Announcer.Said.Where(a => a.Activity == "search").ToList();
        Assert.Equal(2, said.Count);
        Assert.Equal(host.Localizer.Format("Library_MatchCount", 2.ToString("N0", System.Globalization.CultureInfo.CurrentCulture)), said[0].Text);
        Assert.Equal(host.Localizer.Text("Library_NoMatchTitle"), said[1].Text);
        Assert.All(said, a => Assert.Equal(AnnouncementKind.Status, a.Kind));
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("tr-TR")]
    public async Task The_remove_tag_button_says_what_it_does(string language)
    {
        using var host = await PresentationHost.CreateAsync(language: language);
        await LibraryViewModelTests.AddItemsAsync(host, "a.jpg");
        var vm = await LibraryViewModelTests.OpenAsync(host);
        await vm.SetSelectionAsync([vm.Items[0]]);

        await vm.CreateAndAssignTagAsync("Belge", null);

        var chip = Assert.Single(vm.SelectedTags);
        Assert.Equal(host.Localizer.Format("A11y_RemoveTag", "Belge"), chip.RemoveLabel);
        Assert.NotEqual(chip.Name, chip.RemoveLabel);
    }

    [Fact]
    public void Untrusted_names_in_accessible_labels_cannot_reorder_text()
    {
        // Phase 9 rule carried into Phase 18: a bidi override in a name is shown (and spoken) as a visible marker, never applied.
        var chip = new ArchiveX.App.ViewModels.TagChip(Guid.NewGuid(), "x", null, "Remove tag ‮gpj.exe");

        Assert.DoesNotContain('‮', chip.RemoveLabel);
    }
}

/// <summary>Phase 18 (ADR-138): announcement rate limiting. Pure logic, no UI.</summary>
public class AnnouncementThrottleTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 22, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void The_same_text_is_not_repeated_within_the_repeat_window()
    {
        var throttle = new AnnouncementThrottle();

        Assert.Equal(AnnouncementDecision.Deliver, throttle.Decide("Import finished", AnnouncementKind.Status, "a", T0, out _));
        Assert.Equal(AnnouncementDecision.Suppress, throttle.Decide("Import finished", AnnouncementKind.Important, "b", T0.AddSeconds(1), out _));
        Assert.Equal(AnnouncementDecision.Deliver, throttle.Decide("Import finished", AnnouncementKind.Status, "a", T0 + AnnouncementThrottle.RepeatWindow, out _));
    }

    [Fact]
    public void A_burst_of_progress_is_spoken_once_then_only_its_newest_text()
    {
        var throttle = new AnnouncementThrottle();

        Assert.Equal(AnnouncementDecision.Deliver, throttle.Decide("10 %", AnnouncementKind.Status, "scan", T0, out _));
        Assert.Equal(AnnouncementDecision.Defer, throttle.Decide("20 %", AnnouncementKind.Status, "scan", T0.AddMilliseconds(100), out var delay));
        Assert.Equal(AnnouncementDecision.Suppress, throttle.Decide("30 %", AnnouncementKind.Status, "scan", T0.AddMilliseconds(200), out _));
        Assert.Equal(AnnouncementDecision.Suppress, throttle.Decide("40 %", AnnouncementKind.Status, "scan", T0.AddMilliseconds(300), out _));
        Assert.Equal(AnnouncementThrottle.MinimumInterval - TimeSpan.FromMilliseconds(100), delay);

        Assert.Equal("40 %", throttle.TakePending("scan", T0 + AnnouncementThrottle.MinimumInterval));
        Assert.Null(throttle.TakePending("scan", T0 + AnnouncementThrottle.MinimumInterval));
    }

    [Fact]
    public void Important_announcements_are_never_deferred_and_activities_are_independent()
    {
        var throttle = new AnnouncementThrottle();
        throttle.Decide("Scanning", AnnouncementKind.Status, "scan", T0, out _);

        Assert.Equal(AnnouncementDecision.Deliver, throttle.Decide("Storage disconnected", AnnouncementKind.Important, "scan", T0.AddMilliseconds(50), out _));
        Assert.Equal(AnnouncementDecision.Deliver, throttle.Decide("3 results", AnnouncementKind.Status, "search", T0.AddMilliseconds(60), out _));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Empty_text_is_never_spoken(string text) =>
        Assert.Equal(AnnouncementDecision.Suppress, new AnnouncementThrottle().Decide(text, AnnouncementKind.Important, "x", T0, out _));
}

/// <summary>Phase 18: the sidebar width that follows the Windows text size (pure layout arithmetic).</summary>
public class AdaptiveLayoutTests
{
    [Theory]
    [InlineData(1.0, 260)]
    [InlineData(1.5, 362)]
    [InlineData(2.0, 464)]
    [InlineData(2.25, 515)]
    public void The_sidebar_grows_with_the_label_text_only(double scale, double width) =>
        Assert.Equal(width, AdaptiveLayout.SidebarWidth(scale));

    [Theory]
    [InlineData(0.5)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void Odd_scale_values_fall_back_to_the_default_or_the_limit(double scale) =>
        Assert.InRange(AdaptiveLayout.SidebarWidth(scale), AdaptiveLayout.SidebarWidthAtDefaultText, 515);
}

/// <summary>Phase 18: library layout states for page width and text size.</summary>
public class LibraryLayoutTests
{
    [Theory]
    [InlineData(840, 1.0, true)]   // the Phase 11 rule: a 1,100 px window with the 260 px sidebar
    [InlineData(839, 1.0, false)]
    [InlineData(1052, 1.0, true)]  // 1,320 px window at 100 %
    [InlineData(856, 2.0, false)]  // 1,320 px window at 200 % text with the 464 px sidebar: the list needs the room
    [InlineData(1470, 2.0, true)]
    public void The_details_pane_needs_more_room_when_text_is_larger(double width, double scale, bool showDetails) =>
        Assert.Equal(showDetails, AdaptiveLayout.LibraryLayout(width, scale).ShowDetails);

    [Theory]
    [InlineData(1052, 1.0, false)]
    [InlineData(820, 1.0, true)]
    [InlineData(856, 2.0, true)]
    public void The_toolbar_turns_compact_before_the_import_button_is_cut_off(double width, double scale, bool compact) =>
        Assert.Equal(compact, AdaptiveLayout.LibraryLayout(width, scale).CompactToolbar);
}
