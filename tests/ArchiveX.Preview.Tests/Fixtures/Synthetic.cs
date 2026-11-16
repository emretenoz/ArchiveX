using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Text;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace ArchiveX.Preview.Tests.Fixtures;

/// <summary>
/// Generates every test fixture in memory: no personal or downloaded files are ever used. Images are encoded with
/// the Windows codecs; PDFs, PNG headers and WAV files are built byte by byte.
/// </summary>
internal static class Synthetic
{
    /// <summary>A 1×1 lossless WebP (the well-known feature-detection image).</summary>
    public static readonly byte[] TinyWebp = Convert.FromBase64String("UklGRhoAAABXRUJQVlA4TA0AAAAvAAAAEAcQERGIiP4HAA==");

    public static string Write(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    // ------------------------------------------------------------------ images

    /// <summary>BGRA gradient; top-left pixel red, so orientation can be checked.</summary>
    public static byte[] Pixels(int width, int height, byte alpha = 255)
    {
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var i = ((y * width) + x) * 4;
                var corner = x < width / 4 && y < height / 4;
                pixels[i] = corner ? (byte)0 : (byte)(x * 255 / Math.Max(1, width - 1));
                pixels[i + 1] = corner ? (byte)0 : (byte)(y * 255 / Math.Max(1, height - 1));
                pixels[i + 2] = corner ? (byte)255 : (byte)96;
                pixels[i + 3] = alpha;
            }
        }

        return pixels;
    }

    public static Task<byte[]> PngAsync(int width, int height, byte alpha = 255) => EncodeAsync(BitmapEncoder.PngEncoderId, width, height, alpha);

    public static Task<byte[]> BmpAsync(int width, int height) => EncodeAsync(BitmapEncoder.BmpEncoderId, width, height);

    public static Task<byte[]> TiffAsync(int width, int height) => EncodeAsync(BitmapEncoder.TiffEncoderId, width, height);

    /// <summary>JPEG with an EXIF orientation tag (6 = rotate 90° clockwise to display).</summary>
    public static Task<byte[]> JpegAsync(int width, int height, ushort? orientation = null) =>
        EncodeAsync(BitmapEncoder.JpegEncoderId, width, height, 255, orientation);

    public static async Task<byte[]> AnimatedGifAsync(int width, int height, int frames)
    {
        using var memory = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.GifEncoderId, memory);
        for (var f = 0; f < frames; f++)
        {
            if (f > 0)
            {
                await encoder.GoToNextFrameAsync();
            }

            var pixels = Pixels(width, height);
            pixels[0] = (byte)(f * 40);
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)width, (uint)height, 96, 96, pixels);
        }

        await encoder.FlushAsync();
        return await ReadAsync(memory);
    }

    private static async Task<byte[]> EncodeAsync(Guid encoderId, int width, int height, byte alpha = 255, ushort? orientation = null)
    {
        using var memory = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(encoderId, memory);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, alpha == 255 ? BitmapAlphaMode.Ignore : BitmapAlphaMode.Straight,
            (uint)width, (uint)height, 96, 96, Pixels(width, height, alpha));
        if (orientation is { } o)
        {
            await encoder.BitmapProperties.SetPropertiesAsync(
                [new KeyValuePair<string, BitmapTypedValue>("System.Photo.Orientation", new BitmapTypedValue(o, PropertyType.UInt16))]);
        }

        await encoder.FlushAsync();
        return await ReadAsync(memory);
    }

    private static async Task<byte[]> ReadAsync(InMemoryRandomAccessStream stream)
    {
        var bytes = new byte[stream.Size];
        using var reader = new DataReader(stream.GetInputStreamAt(0));
        await reader.LoadAsync((uint)bytes.Length);
        reader.ReadBytes(bytes);
        return bytes;
    }

    /// <summary>A PNG whose header declares <paramref name="width"/>×<paramref name="height"/> but holds almost no data (decompression bomb shape).</summary>
    public static byte[] PngHeaderOnly(int width, int height)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 6; // RGBA
        Chunk(ms, "IHDR", ihdr);
        Chunk(ms, "IDAT", [0x78, 0x9C, 0x03, 0x00, 0x00, 0x00, 0x00, 0x01]);
        Chunk(ms, "IEND", []);
        return ms.ToArray();

        static void Chunk(Stream s, string type, byte[] data)
        {
            var length = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
            s.Write(length);
            var typeBytes = Encoding.ASCII.GetBytes(type);
            s.Write(typeBytes);
            s.Write(data);
            var crc = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(crc, Crc32([.. typeBytes, .. data]));
            s.Write(crc);
        }
    }

    private static uint Crc32(byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++)
            {
                crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
            }
        }

        return ~crc;
    }

    // ------------------------------------------------------------------ PDF

    /// <summary>
    /// A valid PDF with <paramref name="pages"/> pages (612×792 pt, a teal square on each). With
    /// <paramref name="userPassword"/> the document uses the Standard security handler, revision 2 (RC4, 40-bit).
    /// </summary>
    public static byte[] Pdf(int pages, string? userPassword = null)
    {
        var objects = new List<byte[]>(); // index i = object number i + 1
        var pageNumbers = Enumerable.Range(0, pages).Select(p => 3 + (p * 2)).ToArray();
        objects.Add(Ascii("<< /Type /Catalog /Pages 2 0 R >>"));
        objects.Add(Ascii($"<< /Type /Pages /Kids [{string.Join(' ', pageNumbers.Select(n => $"{n} 0 R"))}] /Count {pages} >>"));

        byte[]? fileKey = null;
        byte[] id = MD5Hash(Ascii("ArchiveX synthetic " + pages.ToString(CultureInfo.InvariantCulture)));
        string? encryptDictionary = null;
        if (userPassword is not null)
        {
            (fileKey, encryptDictionary) = StandardSecurity(userPassword, "owner-" + userPassword, id);
        }

        for (var p = 0; p < pages; p++)
        {
            var pageObject = pageNumbers[p];
            var contentObject = pageObject + 1;
            objects.Add(Ascii($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents {contentObject} 0 R >>"));
            var content = Ascii($"0.05 0.55 0.59 rg 72 {72 + (p % 10 * 20)} 300 300 re f");
            if (fileKey is not null)
            {
                content = Rc4(ObjectKey(fileKey, contentObject), content);
            }

            objects.Add([.. Ascii($"<< /Length {content.Length} >>\nstream\n"), .. content, .. Ascii("\nendstream")]);
        }

        int? encryptObject = null;
        if (encryptDictionary is not null)
        {
            objects.Add(Ascii(encryptDictionary));
            encryptObject = objects.Count;
        }

        using var ms = new MemoryStream();
        ms.Write(Ascii("%PDF-1.4\n%âãÏÓ\n"));
        var offsets = new long[objects.Count];
        for (var i = 0; i < objects.Count; i++)
        {
            offsets[i] = ms.Position;
            ms.Write(Ascii($"{i + 1} 0 obj\n"));
            ms.Write(objects[i]);
            ms.Write(Ascii("\nendobj\n"));
        }

        var xref = ms.Position;
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"xref\n0 {objects.Count + 1}\n0000000000 65535 f\r\n");
        foreach (var offset in offsets)
        {
            sb.Append(offset.ToString("D10", CultureInfo.InvariantCulture)).Append(" 00000 n\r\n");
        }

        var idHex = Convert.ToHexString(id);
        sb.Append(CultureInfo.InvariantCulture, $"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R /ID [<{idHex}> <{idHex}>]");
        if (encryptObject is { } e)
        {
            sb.Append(CultureInfo.InvariantCulture, $" /Encrypt {e} 0 R");
        }

        sb.Append(CultureInfo.InvariantCulture, $" >>\nstartxref\n{xref}\n%%EOF\n");
        ms.Write(Ascii(sb.ToString()));
        return ms.ToArray();
    }

    private static readonly byte[] PasswordPadding =
    [
        0x28, 0xBF, 0x4E, 0x5E, 0x4E, 0x75, 0x8A, 0x41, 0x64, 0x00, 0x4E, 0x56, 0xFF, 0xFA, 0x01, 0x08,
        0x2E, 0x2E, 0x00, 0xB6, 0xD0, 0x68, 0x3E, 0x80, 0x2F, 0x0C, 0xA9, 0xFE, 0x64, 0x53, 0x69, 0x7A,
    ];

    /// <summary>PDF 1.4 Standard security handler, revision 2 (algorithms 3.2–3.4).</summary>
    private static (byte[] Key, string Dictionary) StandardSecurity(string userPassword, string ownerPassword, byte[] id)
    {
        const int permissions = -44;
        var ownerKey = MD5Hash(Pad(ownerPassword))[..5];
        var o = Rc4(ownerKey, Pad(userPassword));

        var p = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(p, permissions);
        var key = MD5Hash([.. Pad(userPassword), .. o, .. p, .. id])[..5];
        var u = Rc4(key, PasswordPadding);

        return (key, $"<< /Filter /Standard /V 1 /R 2 /O <{Convert.ToHexString(o)}> /U <{Convert.ToHexString(u)}> /P {permissions} >>");
    }

    private static byte[] ObjectKey(byte[] fileKey, int objectNumber)
    {
        byte[] input = [.. fileKey, (byte)objectNumber, (byte)(objectNumber >> 8), (byte)(objectNumber >> 16), 0, 0];
        return MD5Hash(input)[..Math.Min(fileKey.Length + 5, 16)];
    }

    private static byte[] Pad(string password)
    {
        var bytes = Encoding.Latin1.GetBytes(password);
        return [.. bytes.Take(32), .. PasswordPadding.Take(32 - Math.Min(32, bytes.Length))];
    }

#pragma warning disable CA5351 // MD5 and RC4 are what the (legacy) PDF format prescribes; used only to build test fixtures.
    private static byte[] MD5Hash(byte[] data) => MD5.HashData(data);
#pragma warning restore CA5351

    private static byte[] Rc4(byte[] key, byte[] data)
    {
        var s = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
        for (int i = 0, j = 0; i < 256; i++)
        {
            j = (j + s[i] + key[i % key.Length]) & 0xFF;
            (s[i], s[j]) = (s[j], s[i]);
        }

        var output = new byte[data.Length];
        for (int n = 0, i = 0, j = 0; n < data.Length; n++)
        {
            i = (i + 1) & 0xFF;
            j = (j + s[i]) & 0xFF;
            (s[i], s[j]) = (s[j], s[i]);
            output[n] = (byte)(data[n] ^ s[(s[i] + s[j]) & 0xFF]);
        }

        return output;
    }

    private static byte[] Ascii(string text) => Encoding.Latin1.GetBytes(text);

    // ------------------------------------------------------------------ audio

    /// <summary>16-bit PCM WAV with a sine tone.</summary>
    public static byte[] Wav(TimeSpan duration, int sampleRate = 44100, int channels = 2)
    {
        var frames = (int)(duration.TotalSeconds * sampleRate);
        var dataLength = frames * channels * 2;
        var bytes = new byte[44 + dataLength];
        var s = bytes.AsSpan();
        "RIFF"u8.CopyTo(s);
        BinaryPrimitives.WriteInt32LittleEndian(s[4..], 36 + dataLength);
        "WAVEfmt "u8.CopyTo(s[8..]);
        BinaryPrimitives.WriteInt32LittleEndian(s[16..], 16);
        BinaryPrimitives.WriteInt16LittleEndian(s[20..], 1);
        BinaryPrimitives.WriteInt16LittleEndian(s[22..], (short)channels);
        BinaryPrimitives.WriteInt32LittleEndian(s[24..], sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(s[28..], sampleRate * channels * 2);
        BinaryPrimitives.WriteInt16LittleEndian(s[32..], (short)(channels * 2));
        BinaryPrimitives.WriteInt16LittleEndian(s[34..], 16);
        "data"u8.CopyTo(s[36..]);
        BinaryPrimitives.WriteInt32LittleEndian(s[40..], dataLength);
        for (var f = 0; f < frames; f++)
        {
            var value = (short)(Math.Sin(2 * Math.PI * 440 * f / sampleRate) * 8000);
            for (var c = 0; c < channels; c++)
            {
                BinaryPrimitives.WriteInt16LittleEndian(s[(44 + (((f * channels) + c) * 2))..], value);
            }
        }

        return bytes;
    }

    /// <summary>Random bytes behind a believable header: a "corrupt" file of the given kind.</summary>
    public static byte[] Garbage(int length, byte[]? header = null, int seed = 7)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        header?.CopyTo(bytes, 0);
        return bytes;
    }

    public static byte[] Truncate(byte[] bytes, int keep) => bytes[..Math.Min(keep, bytes.Length)];
}
