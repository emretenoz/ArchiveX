using System.Globalization;
using System.Text;
using System.Text.Unicode;

namespace ArchiveX.Preview.Text;

internal enum TextSniff
{
    Binary = 0,
    Utf8,
    Utf16LittleEndian,
    Utf16BigEndian,

    /// <summary>Text, but not valid UTF-8: a legacy 8-bit code page (which one cannot be known for sure).</summary>
    Legacy,
}

/// <summary>Encoding detection: byte-order marks, then UTF-16/UTF-8 validation, then an explicit fallback.</summary>
internal static class TextEncodings
{
    static TextEncodings() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static Encoding Utf8NoBom { get; } = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    /// <summary>
    /// The encoding used when a file is text but not valid UTF-8: the Windows ANSI code page of the current culture
    /// (1254 for Turkish, 1252 for English). This is a guess and is always reported as a fallback.
    /// </summary>
    public static Encoding LegacyFallback
    {
        get
        {
            try
            {
                return Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.ANSICodePage);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                return Encoding.GetEncoding(1252);
            }
        }
    }

    /// <summary>Encoding announced by a byte-order mark, or null.</summary>
    public static Encoding? FromBom(ReadOnlySpan<byte> h)
    {
        if (h.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE, 0x00, 0x00]))
        {
            return new UTF32Encoding(bigEndian: false, byteOrderMark: true);
        }

        if (h.StartsWith((ReadOnlySpan<byte>)[0x00, 0x00, 0xFE, 0xFF]))
        {
            return new UTF32Encoding(bigEndian: true, byteOrderMark: true);
        }

        if (h.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        }

        if (h.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]))
        {
            return new UnicodeEncoding(bigEndian: false, byteOrderMark: true);
        }

        if (h.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]))
        {
            return new UnicodeEncoding(bigEndian: true, byteOrderMark: true);
        }

        return null;
    }

    public static int BomLength(Encoding encoding) => encoding.Preamble.Length;

    /// <param name="h">First bytes of the file.</param>
    /// <param name="complete">True when <paramref name="h"/> is the whole file (no sequence can be cut off at the end).</param>
    public static TextSniff SniffWithoutBom(ReadOnlySpan<byte> h, bool complete)
    {
        if (h.IsEmpty)
        {
            return TextSniff.Utf8;
        }

        var pairs = h.Length / 2;
        if (pairs >= 2)
        {
            int evenZeros = 0, oddZeros = 0;
            for (var i = 0; i + 1 < h.Length; i += 2)
            {
                evenZeros += h[i] == 0 ? 1 : 0;
                oddZeros += h[i + 1] == 0 ? 1 : 0;
            }

            if (oddZeros > pairs * 0.4 && evenZeros < pairs * 0.05 && LooksLikeUtf16(h, bigEndian: false))
            {
                return TextSniff.Utf16LittleEndian;
            }

            if (evenZeros > pairs * 0.4 && oddZeros < pairs * 0.05 && LooksLikeUtf16(h, bigEndian: true))
            {
                return TextSniff.Utf16BigEndian;
            }
        }

        var control = 0;
        foreach (var b in h)
        {
            if (b == 0)
            {
                return TextSniff.Binary;
            }

            if ((b < 0x20 && b is not (byte)'\t' and not (byte)'\n' and not (byte)'\r' and not 0x0C and not 0x1B) || b == 0x7F)
            {
                control++;
            }
        }

        if (control > Math.Max(1, h.Length / 50))
        {
            return TextSniff.Binary;
        }

        if (Utf8.IsValid(h))
        {
            return TextSniff.Utf8;
        }

        if (!complete)
        {
            // The header may end in the middle of a multi-byte sequence.
            for (var cut = 1; cut <= 3 && cut < h.Length; cut++)
            {
                if (Utf8.IsValid(h[..^cut]))
                {
                    return TextSniff.Utf8;
                }
            }
        }

        return TextSniff.Legacy;
    }

    private static bool LooksLikeUtf16(ReadOnlySpan<byte> h, bool bigEndian)
    {
        var controls = 0;
        var units = 0;
        for (var i = 0; i + 1 < h.Length; i += 2)
        {
            var unit = bigEndian ? (h[i] << 8) | h[i + 1] : h[i] | (h[i + 1] << 8);
            units++;
            if (unit == 0 || (unit < 0x20 && unit is not '\t' and not '\n' and not '\r'))
            {
                controls++;
            }
        }

        return controls <= Math.Max(1, units / 50);
    }

    /// <summary>Encoding for a file whose header was sniffed (BOM first, then content).</summary>
    public static (Encoding Encoding, bool IsFallback) Choose(ReadOnlySpan<byte> header, bool complete)
    {
        if (FromBom(header) is { } bom)
        {
            return (bom, false);
        }

        return SniffWithoutBom(header, complete) switch
        {
            TextSniff.Utf16LittleEndian => (new UnicodeEncoding(bigEndian: false, byteOrderMark: false), false),
            TextSniff.Utf16BigEndian => (new UnicodeEncoding(bigEndian: true, byteOrderMark: false), false),
            TextSniff.Legacy => (LegacyFallback, true),
            _ => (Utf8NoBom, false),
        };
    }
}
