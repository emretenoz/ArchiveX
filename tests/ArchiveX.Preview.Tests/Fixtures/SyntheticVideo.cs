using System.Runtime.InteropServices;
using Windows.Media.Editing;
using Windows.Media.MediaProperties;
using Windows.Storage;
using Windows.UI;

namespace ArchiveX.Preview.Tests.Fixtures;

/// <summary>
/// Real, playable videos generated with the Windows media editing components (solid colour clips encoded by the built-in H.264 or
/// WMV encoders). No downloaded or personal file is used. Machines without Media Foundation encoders (some Windows Server images)
/// skip the tests that need them.
/// </summary>
internal static class SyntheticVideo
{
    /// <summary>Clips of solid colours, one after another, written to <paramref name="path"/>.</summary>
    public static async Task<string> WriteAsync(string path, bool wmv, params (Color Color, TimeSpan Length)[] clips)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var composition = new MediaComposition();
        foreach (var (color, length) in clips)
        {
            composition.Clips.Add(MediaClip.CreateFromColor(color, length));
        }

        var profile = wmv ? MediaEncodingProfile.CreateWmv(VideoEncodingQuality.Qvga) : MediaEncodingProfile.CreateMp4(VideoEncodingQuality.Qvga);
        profile.Audio = null;
        try
        {
            File.WriteAllBytes(path, []);
            var file = await StorageFile.GetFileFromPathAsync(path);
            var result = await composition.RenderToFileAsync(file, MediaTrimmingPreference.Precise, profile);
            if (result != Windows.Media.Transcoding.TranscodeFailureReason.None || new FileInfo(path).Length == 0)
            {
                Assert.Skip($"This machine cannot encode a test video ({result}).");
            }
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or NotSupportedException)
        {
            Assert.Skip($"This machine cannot encode a test video: {ex.GetType().Name} 0x{ex.HResult:X8}.");
        }

        return path;
    }

    /// <summary>A still picture (PNG file) shown for <paramref name="length"/>, encoded as MP4.</summary>
    public static async Task<string> WritePictureAsync(string path, string png, TimeSpan length)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var composition = new MediaComposition();
        var picture = await StorageFile.GetFileFromPathAsync(png);
        composition.Clips.Add(await MediaClip.CreateFromImageFileAsync(picture, length));
        var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.Qvga);
        profile.Audio = null;
        try
        {
            File.WriteAllBytes(path, []);
            var file = await StorageFile.GetFileFromPathAsync(path);
            var result = await composition.RenderToFileAsync(file, MediaTrimmingPreference.Precise, profile);
            if (result != Windows.Media.Transcoding.TranscodeFailureReason.None || new FileInfo(path).Length == 0)
            {
                Assert.Skip($"This machine cannot encode a test video ({result}).");
            }
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or NotSupportedException)
        {
            Assert.Skip($"This machine cannot encode a test video: {ex.GetType().Name} 0x{ex.HResult:X8}.");
        }

        return path;
    }

    /// <summary>
    /// Rewrites the video track's <c>tkhd</c> matrix in place as a phone does for a portrait recording: <paramref name="degrees"/>
    /// clockwise to display (0x00010000 fixed-point entries; ArchiveX reads it as atan2(b, a)).
    /// </summary>
    public static void RotateTrack(string path, int degrees)
    {
        var bytes = File.ReadAllBytes(path);
        var at = bytes.AsSpan().IndexOf("tkhd"u8);
        Assert.True(at > 0, "no tkhd box");
        var version = bytes[at + 4];
        var matrix = at + 4 + 4 + (version == 1 ? 8 + 8 + 4 + 4 + 8 : 4 + 4 + 4 + 4 + 4) + 8 + 2 + 2 + 2 + 2;
        var (a, b) = degrees switch { 90 => (0, 1), 180 => (-1, 0), 270 => (0, -1), _ => (1, 0) };
        int[] m = [a << 16, b << 16, 0, -b << 16, a << 16, 0, 0, 0, 0x40000000];
        for (var i = 0; i < 9; i++)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(matrix + (i * 4), 4), m[i]);
        }

        File.WriteAllBytes(path, bytes);
    }

    public static readonly Color Teal = Color.FromArgb(255, 0, 150, 136);

    public static readonly Color Black = Color.FromArgb(255, 0, 0, 0);
}
