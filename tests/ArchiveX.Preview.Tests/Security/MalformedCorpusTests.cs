using System.Buffers.Binary;
using System.Text;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Preview;
using ArchiveX.Preview.Tests.Fixtures;
using ArchiveX.Tests.Support;

namespace ArchiveX.Preview.Tests.Security;

/// <summary>
/// Phase 9 acceptance: a synthetic corpus of malformed and hostile files and names causes no crash, no unbounded memory use
/// and no catalog corruption. Every file is generated here; nothing is downloaded, executed or decompressed outside the
/// decoders ArchiveX already uses. The decoders are the Windows ones (in process, ADR-037): this proves ArchiveX's bounds and
/// error handling around them, not that the Windows codecs themselves are free of bugs.
/// </summary>
[Collection(nameof(SerialDecoderTests))]
public class MalformedCorpusTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    public static IEnumerable<(string Name, Func<Task<byte[]>> Content)> Corpus()
    {
        yield return ("exif-loop.jpg", () => Task.FromResult(JpegWithExif(count: 0xFFFF, nextIfd: 8)));          // IFD pointing at itself
        yield return ("exif-out-of-range.jpg", () => Task.FromResult(JpegWithExif(count: 3, nextIfd: 0x7FFFFFF0))); // offsets past the end
        yield return ("huge-dimensions.png", () => Task.FromResult(Synthetic.PngHeaderOnly(100_000, 100_000)));
        yield return ("zero-dimensions.png", () => Task.FromResult(Synthetic.PngHeaderOnly(0, 0)));
        yield return ("truncated.png", async () => Synthetic.Truncate(await Synthetic.PngAsync(64, 64), 60));
        yield return ("truncated.jpg", async () => Synthetic.Truncate(await Synthetic.JpegAsync(64, 64), 200));
        yield return ("huge-text-chunk.png", () => Task.FromResult(PngWithTextChunk(8 * 1024 * 1024)));
        yield return ("garbage.pdf", () => Task.FromResult(Synthetic.Garbage(4096, "%PDF-1.7\n"u8.ToArray())));
        yield return ("truncated.pdf", () => Task.FromResult(Synthetic.Truncate(Synthetic.Pdf(3), 300)));
        yield return ("circular-xref.pdf", () => Task.FromResult(CircularPdf()));
        yield return ("riff-lies.wav", () => Task.FromResult(WavWithLyingSizes()));
        yield return ("id3-huge.mp3", () => Task.FromResult(Id3Declaring(0x0FFFFFFF)));
        yield return ("box-huge.mp4", () => Task.FromResult(Mp4WithHugeBox()));
        yield return ("bomb.zip", () => Task.FromResult(Synthetic.Garbage(2048, [0x50, 0x4B, 0x03, 0x04])));
        yield return ("invalid-utf8.txt", () => Task.FromResult<byte[]>([.. "start "u8, 0xC3, 0x28, 0xA0, 0xA1, 0xF0, 0x28, 0x8C, 0xBC, .. " end\n"u8]));
        yield return ("odd-utf16.txt", () => Task.FromResult<byte[]>([0xFF, 0xFE, (byte)'a', 0, (byte)'b']));
        yield return ("lone-surrogates.txt", () => Task.FromResult<byte[]>([0xFF, 0xFE, 0x00, 0xD8, (byte)'x', 0, 0x00, 0xDC]));
        yield return ("one-long-line.txt", () => Task.FromResult(Encoding.UTF8.GetBytes(new string('x', 6 * 1024 * 1024))));
        yield return ("nul-bytes.txt", () => Task.FromResult(new byte[64 * 1024]));
        // A right-to-left override disguising the extension: shows as "bidi-txt.pdf". An RLO name ending in .exe is not
        // used because Microsoft Defender blocks reading such files on the test machine.
        yield return ("bidi-" + (char)0x202E + "fdp.txt", () => Task.FromResult("text named with a right-to-left override\n"u8.ToArray()));
        yield return (new string('ü', 200) + ".txt", () => Task.FromResult("long unicode name\n"u8.ToArray()));
        yield return ("combining" + string.Concat(Enumerable.Repeat((char)0x0301, 150)) + ".txt", () => Task.FromResult("zalgo\n"u8.ToArray()));
        yield return ("empty.jpg", () => Task.FromResult(Array.Empty<byte>()));
    }

    [Fact]
    public async Task The_malformed_corpus_is_handled_with_bounded_memory_and_an_intact_catalog()
    {
        using var host = await PreviewHost.CreateAsync();
        var items = new List<(string Name, Guid Id)>();
        foreach (var (name, content) in Corpus())
        {
            var item = await host.AddReferencedFileAsync(name, await content());
            items.Add((name, item.Id));
        }

        var files = FileLinks.Fingerprint(host.FilesRoot);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        var before = GC.GetTotalMemory(forceFullCollection: true);
        var unexpected = new List<string>();

        for (var round = 0; round < 2; round++) // the second round exercises cached (including negative) thumbnails
        {
            foreach (var (name, id) in items)
            {
                try
                {
                    await host.Preview.DescribeAsync(id, Ct);
                    await host.Thumbnails.GetAsync(id, ThumbnailSize.Small, Ct);
                    var opened = await host.Preview.OpenAsync(id, PreviewOptions.Default, Ct);
                    await using (opened.Session)
                    {
                        switch (opened.Session)
                        {
                            case ITextPreviewSession text:
                                while (await text.LoadMoreAsync(Ct) > 0 && !text.LimitReached)
                                {
                                }

                                break;
                            case IPdfPreviewSession pdf when pdf.PageCount > 0:
                                await pdf.RenderPageAsync(0, 1.0, Ct);
                                break;
                        }
                    }
                }
                catch (PreviewException)
                {
                    // a refused or failed preview is an acceptable outcome for hostile input
                }
                catch (Exception ex)
                {
                    unexpected.Add($"{UntrustedTextName(name)}: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        var after = GC.GetTotalMemory(forceFullCollection: true);

        Assert.Empty(unexpected);
        Assert.True(after - before < 128L * 1024 * 1024, $"Managed heap grew by {(after - before) / (1024 * 1024)} MiB");
        Assert.Equal(items.Count, await host.Library.Catalog.CountItemsAsync(new ItemQuery(), Ct));
        using (var connection = host.Library.Connections.Open())
        using (var check = connection.CreateCommand())
        {
            check.CommandText = "PRAGMA integrity_check";
            Assert.Equal("ok", (string)check.ExecuteScalar()!);
        }

        Assert.Equal(files, FileLinks.Fingerprint(host.FilesRoot)); // previews never change the files they read
    }

    [Fact]
    public async Task A_text_preview_of_a_huge_file_stops_at_the_memory_limit()
    {
        using var host = await PreviewHost.CreateAsync();
        var path = Path.Combine(host.FilesRoot, "huge.log");
        Directory.CreateDirectory(host.FilesRoot);
        await using (var stream = File.Create(path))
        {
            var line = Encoding.UTF8.GetBytes(new string('y', 1023) + "\n");
            for (var i = 0; i < 40 * 1024; i++) // 40 MiB, more than the 16 MiB in-memory text limit
            {
                await stream.WriteAsync(line, Ct);
            }
        }

        var item = await host.CatalogReferencedAsync("huge.log", path);
        var opened = await host.Preview.OpenAsync(item.Id, PreviewOptions.Default, Ct);
        await using (opened.Session)
        {
            var text = Assert.IsAssignableFrom<ITextPreviewSession>(opened.Session);
            while (await text.LoadMoreAsync(Ct) > 0)
            {
            }

            Assert.True(text.LimitReached);
            Assert.False(text.IsComplete);
            Assert.True(text.BytesLoaded <= 17L * 1024 * 1024);
        }
    }

    private static string UntrustedTextName(string name) => Domain.Search.UntrustedText.ForDisplay(name, 60);

    /// <summary>JPEG SOI + APP1 Exif with a little-endian TIFF header whose first IFD declares <paramref name="count"/> entries.</summary>
    private static byte[] JpegWithExif(ushort count, uint nextIfd)
    {
        var tiff = new byte[64];
        "II"u8.CopyTo(tiff);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(2), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(4), 8);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(8), count);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(10), 0x0112); // orientation
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(12), 3);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(14), 0xFFFFFFFF);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(22), nextIfd);
        var app1 = new List<byte> { 0xFF, 0xD8, 0xFF, 0xE1 };
        var length = (ushort)(2 + 6 + tiff.Length);
        app1.Add((byte)(length >> 8));
        app1.Add((byte)length);
        app1.AddRange("Exif\0\0"u8.ToArray());
        app1.AddRange(tiff);
        app1.AddRange([0xFF, 0xD9]);
        return [.. app1];
    }

    private static byte[] PngWithTextChunk(int textBytes)
    {
        var header = Synthetic.PngHeaderOnly(16, 16);
        var chunk = new byte[12 + textBytes];
        BinaryPrimitives.WriteUInt32BigEndian(chunk, (uint)textBytes);
        "tEXt"u8.CopyTo(chunk.AsSpan(4));
        "Comment\0"u8.CopyTo(chunk.AsSpan(8));
        chunk.AsSpan(16, textBytes - 8).Fill((byte)'A');
        return [.. header, .. chunk];
    }

    private static byte[] CircularPdf() => Encoding.ASCII.GetBytes(
        "%PDF-1.4\n1 0 obj << /Type /Catalog /Pages 2 0 R >> endobj\n2 0 obj << /Type /Pages /Kids [2 0 R] /Count 1 >> endobj\n" +
        "xref\n0 3\n0000000000 65535 f \n0000000009 00000 n \n0000000058 00000 n \ntrailer << /Root 1 0 R /Prev 9 /Size 3 >>\nstartxref\n116\n%%EOF\n");

    private static byte[] WavWithLyingSizes()
    {
        var wav = Synthetic.Wav(TimeSpan.FromMilliseconds(50));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(4), 0xFFFFFFFF);   // RIFF size
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(16), 0x7FFFFFFF);  // fmt chunk size
        return wav;
    }

    private static byte[] Id3Declaring(int size)
    {
        var bytes = new byte[1024];
        "ID3"u8.CopyTo(bytes);
        bytes[3] = 4;
        bytes[6] = (byte)((size >> 21) & 0x7F);
        bytes[7] = (byte)((size >> 14) & 0x7F);
        bytes[8] = (byte)((size >> 7) & 0x7F);
        bytes[9] = (byte)(size & 0x7F);
        return bytes;
    }

    private static byte[] Mp4WithHugeBox()
    {
        var bytes = new byte[512];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, 24);
        "ftypisom"u8.CopyTo(bytes.AsSpan(4));
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(24), 1);              // 64-bit size follows
        "moov"u8.CopyTo(bytes.AsSpan(28));
        BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(32), ulong.MaxValue);
        return bytes;
    }
}
