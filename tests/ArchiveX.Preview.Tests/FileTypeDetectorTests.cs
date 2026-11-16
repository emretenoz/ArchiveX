using System.Text;
using ArchiveX.Application.Preview;
using ArchiveX.Preview.Detection;
using ArchiveX.Preview.Tests.Fixtures;

namespace ArchiveX.Preview.Tests;

public class FileTypeDetectorTests
{
    private static readonly FileTypeDetector Detector = new();

    private static FileTypeInfo Detect(byte[] bytes, string ext = "") => Detector.Detect(bytes, ext, bytes.Length);

    public static TheoryData<string, byte[], ContentFormat, ContentCategory> Signatures() => new()
    {
        { "jpeg", [0xFF, 0xD8, 0xFF, 0xE0, 0, 0x10, (byte)'J', (byte)'F'], ContentFormat.Jpeg, ContentCategory.Image },
        { "png", [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0], ContentFormat.Png, ContentCategory.Image },
        { "gif", "GIF89a\u0001\0\u0001\0"u8.ToArray(), ContentFormat.Gif, ContentCategory.Image },
        { "webp", "RIFF\u001a\0\0\0WEBPVP8L"u8.ToArray(), ContentFormat.Webp, ContentCategory.Image },
        { "wav", "RIFF$\0\0\0WAVEfmt "u8.ToArray(), ContentFormat.Wav, ContentCategory.Audio },
        { "avi", "RIFF$\0\0\0AVI LIST"u8.ToArray(), ContentFormat.Avi, ContentCategory.Video },
        { "tiff", [0x49, 0x49, 0x2A, 0x00, 8, 0, 0, 0], ContentFormat.Tiff, ContentCategory.Image },
        { "mp4", "\0\0\0\u0018ftypisom\0\0\0\0"u8.ToArray(), ContentFormat.IsoMedia, ContentCategory.Video },
        { "mov", "\0\0\0\u0014ftypqt  \0\0\0\0"u8.ToArray(), ContentFormat.IsoMedia, ContentCategory.Video },
        { "m4a", "\0\0\0\u0018ftypM4A \0\0\0\0"u8.ToArray(), ContentFormat.IsoMedia, ContentCategory.Audio },
        { "heic", "\0\0\0\u0018ftypheic\0\0\0\0"u8.ToArray(), ContentFormat.Heif, ContentCategory.Image },
        { "mkv", [0x1A, 0x45, 0xDF, 0xA3, 0x9F, 0x42, 0x86, 0x81], ContentFormat.Matroska, ContentCategory.Video },
        { "flac", [(byte)'f', (byte)'L', (byte)'a', (byte)'C', 0, 0, 0, 34], ContentFormat.Flac, ContentCategory.Audio },
        { "ogg", "OggS\0\u0002\0\0"u8.ToArray(), ContentFormat.Ogg, ContentCategory.Audio },
        { "mp3-id3", "ID3\u0004\0\0\0\0\0\0"u8.ToArray(), ContentFormat.Mp3, ContentCategory.Audio },
        { "mp3-frame", [0xFF, 0xFB, 0x90, 0x64, 0, 0, 0, 0], ContentFormat.Mp3, ContentCategory.Audio },
        { "pdf", "%PDF-1.7\n%"u8.ToArray(), ContentFormat.Pdf, ContentCategory.Pdf },
        { "zip", [0x50, 0x4B, 0x03, 0x04, 0x14, 0, 0, 0], ContentFormat.Zip, ContentCategory.Archive },
        { "7z", [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, 0, 4], ContentFormat.SevenZip, ContentCategory.Archive },
        { "gzip", [0x1F, 0x8B, 0x08, 0, 0, 0, 0, 0], ContentFormat.Gzip, ContentCategory.Archive },
        { "asf", [0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11, 0xA6, 0xD9], ContentFormat.Asf, ContentCategory.Video },
    };

    [Theory]
    [MemberData(nameof(Signatures))]
    public void Recognizes_binary_signatures(string name, byte[] header, ContentFormat format, ContentCategory category)
    {
        var info = Detect(header);
        Assert.True(info.Format == format, $"{name}: {info.Format}");
        Assert.Equal(category, info.Category);
        Assert.Equal(DetectionBasis.Signature, info.Basis);
    }

    [Fact]
    public async Task Real_encoded_images_are_recognized()
    {
        Assert.Equal(ContentFormat.Png, Detect(await Synthetic.PngAsync(4, 4)).Format);
        Assert.Equal(ContentFormat.Jpeg, Detect(await Synthetic.JpegAsync(4, 4)).Format);
        Assert.Equal(ContentFormat.Bmp, Detect(await Synthetic.BmpAsync(4, 4)).Format);
        Assert.Equal(ContentFormat.Gif, Detect(await Synthetic.AnimatedGifAsync(4, 4, 2)).Format);
        Assert.Equal(ContentFormat.Tiff, Detect(await Synthetic.TiffAsync(4, 4)).Format);
        Assert.Equal(ContentFormat.Webp, Detect(Synthetic.TinyWebp).Format);
        Assert.Equal(ContentFormat.Pdf, Detect(Synthetic.Pdf(1)).Format);
        Assert.Equal(ContentFormat.Wav, Detect(Synthetic.Wav(TimeSpan.FromMilliseconds(50))).Format);
    }

    [Fact]
    public async Task Content_wins_over_a_misleading_extension()
    {
        var png = Detect(await Synthetic.PngAsync(4, 4), "jpg");
        Assert.Equal(ContentFormat.Png, png.Format);
        Assert.True(png.ExtensionMismatch);

        Assert.False(Detect(await Synthetic.PngAsync(4, 4), "png").ExtensionMismatch);
    }

    [Fact]
    public void An_executable_named_like_text_is_flagged_and_never_text()
    {
        var pe = new byte[256];
        pe[0] = (byte)'M';
        pe[1] = (byte)'Z';
        pe[0x3C] = 0x80;
        "PE\0\0"u8.CopyTo(pe.AsSpan(0x80));

        var info = Detect(pe, "txt");
        Assert.Equal(ContentFormat.Executable, info.Format);
        Assert.True(info.ExtensionMismatch);
    }

    [Fact]
    public void Office_documents_are_zip_without_a_mismatch()
    {
        var info = Detect([0x50, 0x4B, 0x03, 0x04, 0x14, 0, 0, 0], "docx");
        Assert.Equal(ContentFormat.Zip, info.Format);
        Assert.False(info.ExtensionMismatch);
    }

    [Fact]
    public void Text_is_recognized_from_content_with_its_encoding()
    {
        var utf8 = Detect(Encoding.UTF8.GetBytes("Merhaba dünya, İstanbul ışık\nikinci satır\n"), "md");
        Assert.Equal(ContentFormat.Text, utf8.Format);
        Assert.Equal(DetectionBasis.TextContent, utf8.Basis);
        Assert.Equal("utf-8", utf8.TextEncodingHint);
        Assert.False(utf8.ExtensionMismatch);

        Assert.Equal("utf-16", Detect(Encoding.Unicode.GetBytes("plain ascii text in utf-16 without a BOM\r\n")).TextEncodingHint);
        Assert.Equal("utf-16BE", Detect(Encoding.BigEndianUnicode.GetBytes("big endian text without a BOM\r\n")).TextEncodingHint);
        Assert.Equal("utf-8", Detect([0xEF, 0xBB, 0xBF, (byte)'a']).TextEncodingHint);
    }

    [Fact]
    public void Legacy_code_page_text_is_text_without_an_encoding_hint()
    {
        // "Şubat ığdır" in Windows-1254 is not valid UTF-8.
        var info = Detect([0xDE, 0x75, 0x62, 0x61, 0x74, 0x20, 0xFD, 0xF0, 0x64, 0xFD, 0x72, 0x0A], "txt");
        Assert.Equal(ContentFormat.Text, info.Format);
        Assert.Null(info.TextEncodingHint);
    }

    [Fact]
    public void Random_bytes_are_unknown_even_with_a_text_extension()
    {
        var info = Detect(Synthetic.Garbage(4096), "txt");
        Assert.Equal(ContentFormat.Unknown, info.Format);
        Assert.Equal(ContentCategory.Unknown, info.Category);
    }

    [Fact]
    public void A_text_file_starting_with_BM_is_not_a_bitmap()
    {
        Assert.Equal(ContentFormat.Text, Detect("BM notes about bitmaps\n"u8.ToArray(), "txt").Format);
    }

    [Fact]
    public void Empty_files_are_empty()
    {
        Assert.Equal(ContentFormat.Empty, Detector.Detect([], "txt", 0).Format);
    }

    [Fact]
    public void Matroska_audio_and_ogg_video_follow_the_extension()
    {
        byte[] mkv = [0x1A, 0x45, 0xDF, 0xA3, 0x9F, 0x42, 0x86, 0x81];
        Assert.Equal(ContentCategory.Audio, Detect(mkv, "mka").Category);
        Assert.Equal(ContentCategory.Video, Detect(mkv, "mkv").Category);
        Assert.Equal(ContentCategory.Video, Detect("OggS\0\u0002\0\0"u8.ToArray(), "ogv").Category);
    }

    [Fact]
    public void Pdf_with_leading_junk_is_still_pdf()
    {
        byte[] bytes = [.. Encoding.ASCII.GetBytes(new string(' ', 200)), .. Synthetic.Pdf(1)];
        Assert.Equal(ContentFormat.Pdf, Detect(bytes, "pdf").Format);
    }

    [Fact]
    public async Task Detection_reads_only_the_header_and_does_not_lock_or_change_the_file()
    {
        using var dir = new ArchiveX.Tests.Support.TestDirectory();
        var path = Synthetic.Write(dir.Combine("big.bin"), Synthetic.Garbage(5 * 1024 * 1024));
        var before = PreviewHost.Snapshot(dir.Path);

        var info = await Detector.DetectAsync(path, "bin", TestContext.Current.CancellationToken);

        Assert.Equal(ContentFormat.Unknown, info.Format);
        Assert.True(PreviewHost.IsUnlocked(path));
        Assert.Equal(before, PreviewHost.Snapshot(dir.Path));
    }
}
