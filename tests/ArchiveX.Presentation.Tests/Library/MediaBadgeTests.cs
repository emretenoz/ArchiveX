using System.Globalization;
using ArchiveX.App.ViewModels;
using ArchiveX.Application.Media;
using ArchiveX.Domain.Media;
using ArchiveX.Presentation.Tests.Support;

namespace ArchiveX.Presentation.Tests.Library;

/// <summary>Phase 13.2: duration and dimension badges on list and grid rows, from stored media analysis.</summary>
public class MediaBadgeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<MediaBadge?, string> Badges() => new()
    {
        { null, "" },
        { new MediaBadge(MediaAnalysisState.Analyzed, null, null, TimeSpan.FromSeconds(83.9)), "1:23" },
        { new MediaBadge(MediaAnalysisState.Analyzed, null, null, TimeSpan.FromSeconds(0.4)), "0:00" },
        { new MediaBadge(MediaAnalysisState.Analyzed, 1920, 1080, new TimeSpan(1, 2, 3)), "1:02:03" },
        { new MediaBadge(MediaAnalysisState.Analyzed, 4032, 3024, null), "4032×3024" },
        { new MediaBadge(MediaAnalysisState.Analyzed, 4032, null, null), "" },
        { new MediaBadge(MediaAnalysisState.Analyzed, null, null, TimeSpan.Zero), "" },
        { new MediaBadge(MediaAnalysisState.Damaged, 100, 100, TimeSpan.FromSeconds(5)), "" },
        { new MediaBadge(MediaAnalysisState.Unsupported, null, null, TimeSpan.FromSeconds(5)), "" },
    };

    [Theory]
    [MemberData(nameof(Badges))]
    public void Badge_text(MediaBadge? badge, string expected)
    {
        Assert.Equal(expected, ItemRow.Badge(badge, CultureInfo.InvariantCulture));
        Assert.Equal(expected, ItemRow.Badge(badge, CultureInfo.GetCultureInfo("tr-TR")));
    }

    [Fact]
    public async Task Rows_show_the_stored_duration_or_size_and_nothing_for_unanalysed_items()
    {
        using var host = await PresentationHost.CreateAsync();
        var clip = await host.Library.AddReferencedAsync("clip.mp4");
        var photo = await host.Library.AddReferencedAsync("photo.jpg");
        var broken = await host.Library.AddReferencedAsync("broken.mp4");
        await host.Library.AddReferencedAsync("pending.mp3");
        await host.Library.AddReferencedAsync("notes.txt");
        await host.Get<IMediaCatalog>().SaveAsync(
        [
            new MediaResult(clip.Id, "s1", new MediaAnalysis { State = MediaAnalysisState.Analyzed, Category = MediaCategory.Video, Width = 1280, Height = 720, Duration = TimeSpan.FromSeconds(75) }),
            new MediaResult(photo.Id, "s2", new MediaAnalysis { State = MediaAnalysisState.Analyzed, Category = MediaCategory.Image, Width = 640, Height = 480 }),
            new MediaResult(broken.Id, "s3", MediaAnalysis.Failed(MediaAnalysisState.Damaged, "decoder-crashed", MediaCategory.Video)),
        ], Ct);

        var vm = await LibraryViewModelTests.OpenAsync(host);

        var badges = vm.Items.ToDictionary(r => r.Name, r => r.BadgeText, StringComparer.Ordinal);
        Assert.Equal("1:15", badges["clip.mp4"]);
        Assert.Equal("640×480", badges["photo.jpg"]);
        Assert.Equal("", badges["broken.mp4"]);
        Assert.Equal("", badges["pending.mp3"]);
        Assert.Equal("", badges["notes.txt"]);
        Assert.Equal(" · 1:15", vm.Items.Single(r => r.Name == "clip.mp4").BadgeSuffix);
        Assert.False(vm.Items.Single(r => r.Name == "notes.txt").HasBadge);
    }

    [Fact]
    public async Task A_failing_badge_lookup_still_lists_every_item()
    {
        using var host = await PresentationHost.CreateAsync(s => s.Fail<IMediaCatalog>(m =>
            m.Name == nameof(IMediaCatalog.GetBadgesAsync) ? new InvalidOperationException("badge store unavailable") : null));
        await LibraryViewModelTests.AddItemsAsync(host, "a.mp4", "b.jpg");

        var vm = await LibraryViewModelTests.OpenAsync(host);

        Assert.Equal(2, vm.Items.Count);
        Assert.All(vm.Items, r => Assert.False(r.HasBadge));
        Assert.False(vm.HasMessage);
    }
}
