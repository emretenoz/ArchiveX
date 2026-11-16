using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using System.Text.Unicode;
using ArchiveX.Application.Preview;
using ArchiveX.Preview.Text;

namespace ArchiveX.Preview.Detection;

/// <summary>
/// Content-based format detection. Binary signatures decide; a file without one is classified as text only when
/// its first kilobytes decode as text. The extension is used only to report mismatches and to tell audio from
/// video in containers that hold either. ArchiveX never trusts a file name as evidence of its type.
/// </summary>
public sealed class FileTypeDetector : IFileTypeDetector
{
    /// <summary>Bytes read from the start of a file.</summary>
    public const int HeaderLength = 8192;

    private static readonly Dictionary<string, ContentFormat[]> ExpectedByExtension = BuildExpected();

    public async Task<FileTypeInfo> DetectAsync(string path, string extension, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var buffer = ArrayPool<byte>.Shared.Rent(HeaderLength);
        try
        {
            await using var stream = SafeFile.OpenRead(path);
            var length = stream.Length;
            var read = 0;
            while (read < HeaderLength)
            {
                var n = await stream.ReadAsync(buffer.AsMemory(read, HeaderLength - read), cancellationToken).ConfigureAwait(false);
                if (n == 0)
                {
                    break;
                }

                read += n;
            }

            return Detect(buffer.AsSpan(0, read), extension, length);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public FileTypeInfo Detect(ReadOnlySpan<byte> header, string extension, long fileLength)
    {
        extension = (extension ?? string.Empty).ToLowerInvariant();
        var info = Classify(header, extension, fileLength);
        return info with { ExtensionMismatch = IsMismatch(info.Format, extension) };
    }

    private static FileTypeInfo Classify(ReadOnlySpan<byte> h, string ext, long fileLength)
    {
        if (fileLength == 0 || h.IsEmpty)
        {
            return new FileTypeInfo(ContentFormat.Empty, ContentCategory.Empty, DetectionBasis.Signature, "application/octet-stream");
        }

        if (Starts(h, [0xFF, 0xD8, 0xFF]))
        {
            return Sig(ContentFormat.Jpeg, ContentCategory.Image, "image/jpeg");
        }

        if (Starts(h, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]))
        {
            return Sig(ContentFormat.Png, ContentCategory.Image, "image/png");
        }

        if (Starts(h, "GIF87a"u8) || Starts(h, "GIF89a"u8))
        {
            return Sig(ContentFormat.Gif, ContentCategory.Image, "image/gif");
        }

        if (IsBmp(h))
        {
            return Sig(ContentFormat.Bmp, ContentCategory.Image, "image/bmp");
        }

        if (h.Length >= 12 && Starts(h, "RIFF"u8))
        {
            var form = h.Slice(8, 4);
            if (form.SequenceEqual("WEBP"u8))
            {
                return Sig(ContentFormat.Webp, ContentCategory.Image, "image/webp");
            }

            if (form.SequenceEqual("WAVE"u8))
            {
                return Sig(ContentFormat.Wav, ContentCategory.Audio, "audio/wav");
            }

            if (form.SequenceEqual("AVI "u8))
            {
                return Sig(ContentFormat.Avi, ContentCategory.Video, "video/avi");
            }
        }

        if (Starts(h, [0x49, 0x49, 0x2A, 0x00]) || Starts(h, [0x4D, 0x4D, 0x00, 0x2A]))
        {
            return Sig(ContentFormat.Tiff, ContentCategory.Image, "image/tiff");
        }

        if (h.Length >= 12 && h.Slice(4, 4).SequenceEqual("ftyp"u8))
        {
            return IsoMedia(h.Slice(8, 4), ext);
        }

        if (Starts(h, [0x1A, 0x45, 0xDF, 0xA3]))
        {
            return ext is "mka" or "weba"
                ? Sig(ContentFormat.Matroska, ContentCategory.Audio, "audio/x-matroska")
                : Sig(ContentFormat.Matroska, ContentCategory.Video, ext == "webm" ? "video/webm" : "video/x-matroska");
        }

        if (Starts(h, [0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11]))
        {
            return ext == "wma"
                ? Sig(ContentFormat.Asf, ContentCategory.Audio, "audio/x-ms-wma")
                : Sig(ContentFormat.Asf, ContentCategory.Video, "video/x-ms-asf");
        }

        if (Starts(h, "fLaC"u8))
        {
            return Sig(ContentFormat.Flac, ContentCategory.Audio, "audio/flac");
        }

        if (Starts(h, "OggS"u8))
        {
            return ext == "ogv"
                ? Sig(ContentFormat.Ogg, ContentCategory.Video, "video/ogg")
                : Sig(ContentFormat.Ogg, ContentCategory.Audio, "audio/ogg");
        }

        if (Starts(h, "ID3"u8))
        {
            return Sig(ContentFormat.Mp3, ContentCategory.Audio, "audio/mpeg");
        }

        if (h[..Math.Min(h.Length, 1024)].IndexOf("%PDF-"u8) >= 0)
        {
            return Sig(ContentFormat.Pdf, ContentCategory.Pdf, "application/pdf");
        }

        if (Starts(h, [0x50, 0x4B, 0x03, 0x04]) || Starts(h, [0x50, 0x4B, 0x05, 0x06]))
        {
            return Sig(ContentFormat.Zip, ContentCategory.Archive, "application/zip");
        }

        if (Starts(h, "Rar!\u001A\u0007"u8))
        {
            return Sig(ContentFormat.Rar, ContentCategory.Archive, "application/vnd.rar");
        }

        if (Starts(h, [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C]))
        {
            return Sig(ContentFormat.SevenZip, ContentCategory.Archive, "application/x-7z-compressed");
        }

        if (Starts(h, [0x1F, 0x8B]))
        {
            return Sig(ContentFormat.Gzip, ContentCategory.Archive, "application/gzip");
        }

        if (IsPortableExecutable(h))
        {
            return Sig(ContentFormat.Executable, ContentCategory.Executable, "application/vnd.microsoft.portable-executable");
        }

        if (IsIco(h))
        {
            return Sig(ContentFormat.Ico, ContentCategory.Image, "image/x-icon");
        }

        // Byte-order marks come before the (weak) MP3 frame-sync test: FF FE is also a UTF-16 BOM.
        var bom = TextEncodings.FromBom(h);
        if (bom is not null)
        {
            return Text(bom.WebName);
        }

        if (IsMpegAudioFrame(h))
        {
            return Sig(ContentFormat.Mp3, ContentCategory.Audio, "audio/mpeg");
        }

        return TextEncodings.SniffWithoutBom(h, complete: h.Length >= fileLength) switch
        {
            TextSniff.Utf8 => Text("utf-8"),
            TextSniff.Utf16LittleEndian => Text("utf-16"),
            TextSniff.Utf16BigEndian => Text("utf-16BE"),
            TextSniff.Legacy => Text(null),
            _ => FileTypeInfo.Unknown with { Basis = DetectionBasis.Signature },
        };
    }

    private static FileTypeInfo Sig(ContentFormat format, ContentCategory category, string mime) =>
        new(format, category, DetectionBasis.Signature, mime);

    private static FileTypeInfo Text(string? encoding) =>
        new(ContentFormat.Text, ContentCategory.Text, DetectionBasis.TextContent, "text/plain") { TextEncodingHint = encoding };

    private static FileTypeInfo IsoMedia(ReadOnlySpan<byte> brand, string ext)
    {
        var b = Encoding.ASCII.GetString(brand);
        if (b is "heic" or "heix" or "hevc" or "hevx" or "heim" or "heis" or "mif1" or "msf1" or "avif" or "avis")
        {
            return Sig(ContentFormat.Heif, ContentCategory.Image, b.StartsWith("avi", StringComparison.Ordinal) ? "image/avif" : "image/heif");
        }

        if (b is "M4A " or "M4B " or "F4A " || ext is "m4a" or "m4b")
        {
            return Sig(ContentFormat.IsoMedia, ContentCategory.Audio, "audio/mp4");
        }

        if (b == "qt  ")
        {
            return Sig(ContentFormat.IsoMedia, ContentCategory.Video, "video/quicktime");
        }

        return Sig(ContentFormat.IsoMedia, ContentCategory.Video, b.StartsWith("3g", StringComparison.Ordinal) ? "video/3gpp" : "video/mp4");
    }

    private static bool Starts(ReadOnlySpan<byte> h, ReadOnlySpan<byte> prefix) => h.StartsWith(prefix);

    private static bool IsBmp(ReadOnlySpan<byte> h)
    {
        if (h.Length < 18 || h[0] != (byte)'B' || h[1] != (byte)'M')
        {
            return false;
        }

        var dibSize = BinaryPrimitives.ReadUInt32LittleEndian(h.Slice(14, 4));
        return dibSize is 12 or 16 or 40 or 52 or 56 or 64 or 108 or 124;
    }

    private static bool IsIco(ReadOnlySpan<byte> h)
    {
        if (h.Length < 22 || !Starts(h, [0x00, 0x00, 0x01, 0x00]))
        {
            return false;
        }

        var count = BinaryPrimitives.ReadUInt16LittleEndian(h.Slice(4, 2));
        return count is > 0 and <= 256 && h[9] == 0; // first entry: reserved byte must be zero
    }

    private static bool IsPortableExecutable(ReadOnlySpan<byte> h)
    {
        if (h.Length < 64 || h[0] != (byte)'M' || h[1] != (byte)'Z')
        {
            return false;
        }

        var offset = BinaryPrimitives.ReadInt32LittleEndian(h.Slice(0x3C, 4));
        return offset > 0 && offset <= h.Length - 4 && h.Slice(offset, 4).SequenceEqual("PE\0\0"u8);
    }

    /// <summary>MPEG audio frame header without an ID3 tag (weak signature: checked after BOMs).</summary>
    private static bool IsMpegAudioFrame(ReadOnlySpan<byte> h)
    {
        if (h.Length < 4 || h[0] != 0xFF || (h[1] & 0xE0) != 0xE0)
        {
            return false;
        }

        var version = (h[1] >> 3) & 0x3;
        var layer = (h[1] >> 1) & 0x3;
        var bitrate = h[2] >> 4;
        var sampleRate = (h[2] >> 2) & 0x3;
        return version != 1 && layer != 0 && bitrate is not 0 and not 0xF && sampleRate != 3;
    }

    private static bool IsMismatch(ContentFormat detected, string ext)
    {
        if (detected is ContentFormat.Unknown or ContentFormat.Empty || ext.Length == 0)
        {
            return false;
        }

        if (ExpectedByExtension.TryGetValue(ext, out var expected))
        {
            return Array.IndexOf(expected, detected) < 0;
        }

        // A text-dialect extension (json, cs, …) is fine for text; anything else unknown is not judged.
        return TextLanguages.IsTextExtension(ext) && detected != ContentFormat.Text;
    }

    private static Dictionary<string, ContentFormat[]> BuildExpected()
    {
        var map = new Dictionary<string, ContentFormat[]>(StringComparer.Ordinal);
        void Add(ContentFormat[] formats, params string[] exts)
        {
            foreach (var e in exts)
            {
                map[e] = formats;
            }
        }

        Add([ContentFormat.Jpeg], "jpg", "jpeg", "jpe", "jfif");
        Add([ContentFormat.Png], "png");
        Add([ContentFormat.Gif], "gif");
        Add([ContentFormat.Bmp], "bmp", "dib");
        Add([ContentFormat.Webp], "webp");
        Add([ContentFormat.Tiff], "tif", "tiff");
        Add([ContentFormat.Ico], "ico", "cur");
        Add([ContentFormat.Heif], "heic", "heif", "avif");
        Add([ContentFormat.Pdf], "pdf");
        Add([ContentFormat.Mp3], "mp3");
        Add([ContentFormat.Wav], "wav");
        Add([ContentFormat.Flac], "flac");
        Add([ContentFormat.Ogg], "ogg", "oga", "ogv", "opus");
        Add([ContentFormat.IsoMedia], "mp4", "m4v", "m4a", "m4b", "mov", "3gp", "3g2");
        Add([ContentFormat.Matroska], "mkv", "webm", "mka", "weba");
        Add([ContentFormat.Avi], "avi");
        Add([ContentFormat.Asf], "wmv", "wma", "asf");
        Add([ContentFormat.Zip], "zip", "docx", "xlsx", "pptx", "odt", "ods", "odp", "epub", "jar", "apk", "nupkg", "vsix");
        Add([ContentFormat.Rar], "rar");
        Add([ContentFormat.SevenZip], "7z");
        Add([ContentFormat.Gzip], "gz", "tgz");
        Add([ContentFormat.Executable], "exe", "dll", "sys", "scr", "ocx", "cpl", "drv", "efi");
        return map;
    }
}
