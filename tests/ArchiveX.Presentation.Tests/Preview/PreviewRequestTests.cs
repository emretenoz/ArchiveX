using ArchiveX.App.ViewModels;
using ArchiveX.Application.Preview;
using ArchiveX.Presentation.Tests.Support;

namespace ArchiveX.Presentation.Tests.Preview;

/// <summary>Audit AUD-011: overlapping preview requests, late results and closing while work is in flight.</summary>
public class PreviewRequestTests
{
    private static async Task<(PresentationHost Host, GatedPreviewService Gate)> CreateAsync()
    {
        GatedPreviewService? gate = null;
        var host = await PresentationHost.CreateAsync(s =>
            s.Decorate<IPreviewService>((inner, _) => gate = new GatedPreviewService(inner)));
        _ = host.Get<IPreviewService>();
        return (host, gate!);
    }

    internal static async Task<Guid> AddTextFileAsync(PresentationHost host, string name, string content)
    {
        var path = host.Library.PathFor(name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, content, TestContext.Current.CancellationToken);
        var item = await host.Library.AddReferencedAsync(name, new FileInfo(path).Length);
        return item.Id;
    }

    [Fact]
    public async Task A_late_failure_of_an_earlier_request_does_not_replace_the_newer_preview()
    {
        var (host, gate) = await CreateAsync();
        using var _ = host;
        var first = await AddTextFileAsync(host, "first.txt", "first file");
        var second = await AddTextFileAsync(host, "second.txt", "second file");
        var preview = host.Get<PreviewViewModel>();

        gate.Hold(first, Faults.FileGone());
        var slow = preview.OpenAsync(first, "first.txt", "txt", 0, 2);
        await preview.OpenAsync(second, "second.txt", "txt", 1, 2);
        Assert.Equal(PreviewMode.Text, preview.Mode);

        gate.Release(first);
        await slow;

        Assert.Equal("second.txt", preview.Title);
        Assert.Equal(PreviewMode.Text, preview.Mode);
        Assert.Contains(preview.TextLines, l => l.Text.Contains("second file", StringComparison.Ordinal));
        Assert.DoesNotContain(preview.TextLines, l => l.Text.Contains("first file", StringComparison.Ordinal));
        Assert.True(preview.CanGoPrevious);
        Assert.False(preview.CanGoNext);
    }

    [Fact]
    public async Task A_late_success_of_an_earlier_request_is_discarded_and_its_file_released()
    {
        var (host, gate) = await CreateAsync();
        using var _ = host;
        var first = await AddTextFileAsync(host, "first.txt", "first file");
        var second = await AddTextFileAsync(host, "second.txt", "second file");
        var preview = host.Get<PreviewViewModel>();

        gate.Hold(first);
        var slow = preview.OpenAsync(first, "first.txt", "txt", 0, 2);
        await preview.OpenAsync(second, "second.txt", "txt", 1, 2);
        gate.Release(first);
        await slow;

        Assert.Equal("second.txt", preview.Title);
        Assert.All(preview.TextLines, l => Assert.DoesNotContain("first file", l.Text, StringComparison.Ordinal));

        // The discarded session of the first file must not keep it open (deleting an open file would fail).
        File.Delete(host.Library.PathFor("first.txt"));
        await preview.CloseAsync();
        File.Delete(host.Library.PathFor("second.txt"));
    }

    [Fact]
    public async Task Closing_while_a_request_is_in_flight_leaves_the_preview_closed()
    {
        var (host, gate) = await CreateAsync();
        using var _ = host;
        var item = await AddTextFileAsync(host, "slow.txt", "slow");
        var preview = host.Get<PreviewViewModel>();

        gate.Hold(item, Faults.AccessDenied());
        var pending = preview.OpenAsync(item, "slow.txt", "txt", 0, 1);
        await preview.CloseAsync();
        gate.Release(item);
        await pending;

        Assert.False(preview.IsOpen);
        Assert.NotEqual(PreviewMode.Message, preview.Mode);
    }

    [Fact]
    public async Task Rapid_next_navigation_ends_on_the_last_requested_item()
    {
        using var host = await PresentationHost.CreateAsync();
        var ids = new List<Guid>();
        for (var i = 0; i < 6; i++)
        {
            ids.Add(await AddTextFileAsync(host, $"file{i}.txt", $"content {i}"));
        }

        var preview = host.Get<PreviewViewModel>();
        var tasks = ids.Select((id, i) => preview.OpenAsync(id, $"file{i}.txt", "txt", i, ids.Count)).ToArray();
        await Task.WhenAll(tasks);

        Assert.Equal("file5.txt", preview.Title);
        Assert.Contains(preview.TextLines, l => l.Text.Contains("content 5", StringComparison.Ordinal));
        Assert.Single(preview.TextLines, l => l.Text.Contains("content", StringComparison.Ordinal));
        Assert.False(preview.CanGoNext);
        Assert.True(preview.CanGoPrevious);
    }

    [Fact]
    public async Task A_file_that_disappeared_shows_the_unavailable_state()
    {
        using var host = await PresentationHost.CreateAsync();
        var item = await AddTextFileAsync(host, "gone.txt", "soon gone");
        File.Delete(host.Library.PathFor("gone.txt"));
        var preview = host.Get<PreviewViewModel>();

        await preview.OpenAsync(item, "gone.txt", "txt", 0, 1);

        Assert.Equal(PreviewMode.Message, preview.Mode);
        Assert.Equal(host.Localizer.Text("Preview_UnavailableTitle"), preview.MessageTitle);
        Assert.False(preview.CanOpenExternally);
    }

    [Fact]
    public async Task An_I_O_failure_while_opening_shows_a_localized_message_not_the_exception_text()
    {
        var (host, gate) = await CreateAsync();
        using var _ = host;
        var item = await AddTextFileAsync(host, "denied.txt", "x");
        var preview = host.Get<PreviewViewModel>();

        gate.Hold(item, Faults.AccessDenied());
        gate.Release(item);
        await preview.OpenAsync(item, "denied.txt", "txt", 0, 1);

        Assert.Equal(PreviewMode.Message, preview.Mode);
        Assert.Equal(host.Localizer.Text("Error_AccessDenied"), preview.MessageText);
        Assert.DoesNotContain("C:/secret", preview.MessageText, StringComparison.Ordinal);
    }
}
