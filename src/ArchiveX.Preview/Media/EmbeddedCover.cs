using System.Runtime.InteropServices.WindowsRuntime;
using ArchiveX.Application.Preview;
using ArchiveX.Preview.Imaging;
using ArchiveX.Preview.Media.Metadata;
using Windows.Storage.Streams;

namespace ArchiveX.Preview.Media;

/// <summary>
/// Cover pictures embedded in audio files (ID3 APIC, FLAC PICTURE, MP4 <c>covr</c>), located by bounded structure walking and
/// decoded through WIC with the same limits as images (declared size checked before decoding, downsampled). Works the same for
/// vault blobs and referenced files: only the bytes are read, never the shell.
/// </summary>
internal static class EmbeddedCover
{
    /// <summary>Covers larger than this are not decoded.</summary>
    public const int MaxCoverBytes = 16 * 1024 * 1024;

    public static bool CanHave(FileTypeInfo type) =>
        type.Category == ContentCategory.Audio && type.Format is ContentFormat.Mp3 or ContentFormat.Flac or ContentFormat.IsoMedia;

    /// <summary>The decoded cover, or null when the file embeds none.</summary>
    public static async Task<RasterImage?> ReadAsync(PreviewSource source, FileTypeInfo type, int maxEdge, PreviewLimits limits, CancellationToken ct)
    {
        byte[]? bytes;
        await using (var file = SafeFile.OpenRead(source.Path, sequential: false))
        {
            var reader = new BoundedReader(file);
            (long Offset, int Length)? cover = null;
            if (type.Format == ContentFormat.IsoMedia)
            {
                Mp4Metadata.Read(reader, new MetadataBuilder(), c => cover ??= c);
            }
            else
            {
                cover = AudioTags.FindCover(reader, type.Format);
            }

            if (cover is not { } c || c.Length <= 0)
            {
                return null;
            }

            if (c.Length > MaxCoverBytes || c.Offset + c.Length > file.Length)
            {
                throw new PreviewException(PreviewFailure.TooLarge, "The embedded cover picture is larger than the limit.");
            }

            bytes = new byte[c.Length];
            file.Position = c.Offset;
            await file.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        }

        SafeFile.EnsureUnchanged(source);
        using var memory = new InMemoryRandomAccessStream();
        await memory.WriteAsync(bytes.AsBuffer()).AsTask(ct).ConfigureAwait(false);
        memory.Seek(0);
        var decoder = await WicImaging.CreateDecoderAsync(memory, ct).ConfigureAwait(false);
        WicImaging.EnsureWithinLimits(decoder, limits);
        return await WicImaging.DecodeAsync(decoder, maxEdge, (long)maxEdge * maxEdge, ct).ConfigureAwait(false);
    }
}
