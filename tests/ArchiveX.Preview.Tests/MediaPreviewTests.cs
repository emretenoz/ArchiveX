using ArchiveX.Application.Preview;
using ArchiveX.Domain.Library;
using ArchiveX.Preview.Media;
using ArchiveX.Preview.Tests.Fixtures;
using ArchiveX.Tests.Support;

namespace ArchiveX.Preview.Tests;

public class MediaPreviewTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private static readonly MediaPreviewProvider Provider = new(PreviewLimits.Default);

    private static async Task<(PreviewSource Source, FileTypeInfo Type)> FileAsync(TestDirectory dir, string name, byte[] bytes, StorageKind kind = StorageKind.Referenced)
    {
        var source = TestSources.For(Synthetic.Write(dir.Combine(name), bytes), kind);
        return (source, await TestSources.TypeOfAsync(source));
    }

    [Fact]
    public async Task Wav_facts_come_from_the_content()
    {
        using var dir = new TestDirectory();
        var (source, type) = await FileAsync(dir, "tone.wav", Synthetic.Wav(TimeSpan.FromSeconds(2), sampleRate: 22050, channels: 2));

        var facts = await Provider.ExtractFactsAsync(source, type, Ct);

        Assert.Equal(2, facts.AudioChannels);
        Assert.Equal(22050, facts.SampleRate);
        Assert.NotNull(facts.Duration);
        Assert.InRange(facts.Duration!.Value.TotalMilliseconds, 1900, 2100);
        Assert.NotNull(facts.AudioCodec);
    }

    [Fact]
    public async Task Extension_less_vault_blobs_still_get_facts()
    {
        using var dir = new TestDirectory();
        // A managed blob is named by its hash: no extension for the shell to go by.
        var (source, type) = await FileAsync(dir, "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08", Synthetic.Wav(TimeSpan.FromSeconds(1), channels: 1), StorageKind.Managed);
        source = source with { Extension = "wav" };

        var facts = await Provider.ExtractFactsAsync(source, type, Ct);

        Assert.Equal(1, facts.AudioChannels);
        Assert.False(Provider.CanCreateThumbnail(source, type)); // shell thumbnails need a real file name
    }

    [Fact]
    public async Task Session_is_playable_and_holds_no_handle()
    {
        using var dir = new TestDirectory();
        var (source, type) = await FileAsync(dir, "tone.wav", Synthetic.Wav(TimeSpan.FromSeconds(1)));

        await using var session = (IMediaPreviewSession)await Provider.OpenAsync(source, type, PreviewOptions.Default, Ct);

        Assert.True(session.IsPlayable);
        Assert.True(PreviewHost.IsUnlocked(source.Path));
        await using (var playback = session.OpenPlaybackStream())
        {
            Assert.False(playback.CanWrite);
        }

        Assert.True(PreviewHost.IsUnlocked(source.Path));
    }

    public static TheoryData<string, byte[]> Corrupt() => new()
    {
        { "broken.mp4", Synthetic.Garbage(200_000, "\0\0\0\u0018ftypisom\0\0\u0002\0isomiso2"u8.ToArray()) },
        { "broken.mkv", Synthetic.Garbage(200_000, [0x1A, 0x45, 0xDF, 0xA3]) },
        { "broken.mp3", Synthetic.Garbage(200_000, "ID3\u0004\0\0\0\0\0\0"u8.ToArray()) },
        { "truncated.wav", Synthetic.Truncate(Synthetic.Wav(TimeSpan.FromSeconds(1)), 30) },
    };

    [Theory]
    [MemberData(nameof(Corrupt))]
    public async Task Corrupt_media_never_crashes(string name, byte[] bytes)
    {
        using var dir = new TestDirectory();
        var (source, type) = await FileAsync(dir, name, bytes);
        Assert.True(Provider.CanHandle(type), $"{name} detected as {type.Format}");

        var ex = await Record.ExceptionAsync(() => Provider.OpenAsync(source, type, PreviewOptions.Default, Ct));

        // Windows may still read partial facts from a damaged file; otherwise the failure is a PreviewException.
        if (ex is not null)
        {
            Assert.IsType<PreviewException>(ex);
        }

        Assert.True(PreviewHost.IsUnlocked(source.Path));
    }

    [Theory]
    [InlineData("H264", "H264")]
    [InlineData("{34363248-0000-0010-8000-00AA00389B71}", "H264")]
    [InlineData("{00000001-0000-0010-8000-00AA00389B71}", "0x0001")]
    [InlineData("{6B2C1F8D-0000-0000-0000-000000000000}", "{6B2C1F8D-0000-0000-0000-000000000000}")]
    [InlineData("", null)]
    public void Codec_names_are_readable(string subtype, string? expected) =>
        Assert.Equal(expected, MediaPreviewProvider.Codec(subtype));
}
