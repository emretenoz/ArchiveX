using ArchiveX.App.Services;
using ArchiveX.App.ViewModels;
using ArchiveX.Application.Media;
using ArchiveX.Domain.Media;
using ArchiveX.Presentation.Tests.Support;

namespace ArchiveX.Presentation.Tests;

/// <summary>
/// Phase 13 presentation: the media-analysis settings section and the details-pane rows, on a real library with the real resource
/// files (a missing English or Turkish key throws), plus error handling when the catalog fails.
/// </summary>
public class MediaPresentationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static MediaRecord FullRecord(Guid id, bool withheld) => new(id, new MediaAnalysis
    {
        State = MediaAnalysisState.Analyzed,
        Category = MediaCategory.Image,
        Width = 4000,
        Height = 3000,
        TakenLocal = new DateTime(2024, 5, 1, 10, 20, 30, 450),
        TakenOffsetMinutes = 180,
        TakenSource = TakenSource.ExifOriginal,
        CameraMake = "Canon",
        CameraModel = "EOS R6",
        Lens = "RF 50mm",
        ExposureSeconds = 1 / 250.0,
        FNumber = 2.8,
        Iso = 400,
        FocalLengthMm = 50,
        FocalLength35mm = 50,
        BitDepth = 24,
        HasAlpha = false,
        ColorProfile = "sRGB",
        Keywords = ["aile", "deniz"],
        PerceptualHash = 1,
        Location = withheld ? null : new GeoPosition(41.0, 29.0, 12),
        Issues = MediaIssues.MalformedMetadata | MediaIssues.TruncatedMetadata | MediaIssues.MetadataLimitReached | MediaIssues.ExtensionMismatch
            | MediaIssues.NoFingerprint | MediaIssues.NoStreamFacts,
    }, "m1|x", DateTimeOffset.UnixEpoch)
    {
        VisualGroup = 3,
        BurstGroup = 4,
        LocationWithheld = withheld,
    };

    [Theory]
    [InlineData("en-US")]
    [InlineData("tr-TR")]
    public async Task Every_media_text_exists_in_both_languages(string language)
    {
        using var host = await PresentationHost.CreateAsync(language: language);
        var l = host.Get<ILocalizer>();
        var id = Guid.NewGuid();

        var rows = MediaText.Rows(FullRecord(id, withheld: false), currentBytes: true, l).ToList();
        _ = MediaText.Rows(FullRecord(id, withheld: true), currentBytes: false, l).ToList();
        foreach (var state in Enum.GetValues<MediaAnalysisState>())
        {
            _ = l.GetString("MediaState_" + state);
        }

        foreach (var source in Enum.GetValues<TakenSource>())
        {
            _ = l.GetString("TakenSource_" + source);
        }

        foreach (var code in new[] { "not-media", "file-too-large", "no-pixels", "pixels-over-limit", "pixels-not-decoded", "no-decoder", "too-large", "timeout", "protected", "not-decodable" })
        {
            Assert.NotEqual(code, MediaText.Detail(code, l));
        }

        Assert.Contains(rows, r => r.Value == "Canon EOS R6");
        Assert.Contains(rows, r => r.Value.Contains("1/250 s", StringComparison.Ordinal) && r.Value.Contains("ISO 400", StringComparison.Ordinal));
        Assert.Contains(rows, r => r.Value.Contains("UTC+03:00", StringComparison.Ordinal));
        Assert.Contains(rows, r => r.Value.StartsWith("41.00000, 29.00000", StringComparison.Ordinal));
        _ = l.GetString("JobKind_MediaAnalysis");
        _ = l.GetString("Similar_" + ArchiveX.Application.Search.SimilarityKind.VisuallySimilar);
        _ = l.GetString("Similar_" + ArchiveX.Application.Search.SimilarityKind.SameBurst);
    }

    [Fact]
    public async Task Withheld_locations_show_no_coordinates()
    {
        using var host = await PresentationHost.CreateAsync();
        var rows = MediaText.Rows(FullRecord(Guid.NewGuid(), withheld: true), currentBytes: true, host.Get<ILocalizer>()).ToList();

        Assert.DoesNotContain(rows, r => r.Value.Contains("41.0", StringComparison.Ordinal));
        Assert.Contains(rows, r => r.Value.Contains("coordinates are not stored", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Settings_show_status_and_apply_choices()
    {
        using var host = await PresentationHost.CreateAsync();
        var item = await host.Library.AddReferencedAsync("a.jpg");
        await host.Get<IMediaCatalog>().SaveAsync([new MediaResult(item.Id, "s", new MediaAnalysis { State = MediaAnalysisState.Analyzed, Location = new GeoPosition(1, 2, null) })], Ct);
        var vm = host.Get<MediaAnalysisSettingsViewModel>();

        await vm.LoadAsync();
        Assert.True(vm.IsEnabled);
        Assert.False(vm.StoresLocations);
        Assert.StartsWith("1 of 1 media file(s) analysed", vm.StatusText, StringComparison.Ordinal);
        Assert.Contains("Coordinates are not stored", vm.LocationText, StringComparison.Ordinal);
        Assert.True(vm.CanClear);

        vm.StoresLocations = true;
        await WaitUntilAsync(async () => await host.Get<IMediaCatalog>().StoresLocationsAsync(Ct));
        vm.IsEnabled = false;
        await WaitUntilAsync(async () => !await host.Get<IMediaCatalog>().IsEnabledAsync(Ct));
        await vm.LoadAsync();
        Assert.True(vm.HasLeftover); // off, but records remain: said explicitly
        Assert.False(vm.HasError);
    }

    [Fact]
    public async Task A_full_disk_is_reported_without_ending_the_app()
    {
        using var host = await PresentationHost.CreateAsync(services => services.Fail<IMediaCatalog>(m => m.Name == nameof(IMediaCatalog.SetEnabledAsync) ? Faults.DiskFull() : null));
        var vm = host.Get<MediaAnalysisSettingsViewModel>();
        await vm.LoadAsync();

        await vm.ClearAsync();

        Assert.True(vm.HasError);
        Assert.False(string.IsNullOrWhiteSpace(vm.ErrorMessage));
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        for (var i = 0; i < 300; i++)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(10, Ct);
        }

        Assert.Fail("Condition not reached.");
    }
}
