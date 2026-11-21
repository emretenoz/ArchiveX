using System.Text;
using ArchiveX.Application.Preview;
using ArchiveX.Application.Search;
using ArchiveX.Preview.Text;

namespace ArchiveX.Preview.Content;

/// <summary>
/// Reads the text of one plain-text file for the search index (ADR-088). Bounded: at most <see cref="ContentLimits.MaxFileBytes"/>
/// bytes, <see cref="ContentLimits.MaxCharacters"/> characters and <see cref="ContentLimits.Timeout"/> per file; one file at a
/// time. The bytes are decoded as text (BOM, UTF-8, UTF-16, else the legacy code page) and never interpreted. The file is
/// opened read-only with full sharing (<see cref="SafeFile"/>) and must be unchanged after reading, otherwise nothing is stored.
/// </summary>
internal static class TextContentExtractor
{
    public static async Task<(ContentOutcome Outcome, string? Text)> ExtractAsync(PreviewSource source, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Length > ContentLimits.MaxFileBytes)
        {
            return (ContentOutcome.TooLarge, null);
        }

        if (source.Length == 0)
        {
            return (ContentOutcome.Empty, null);
        }

        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        byte[] bytes;
        try
        {
            await using var file = SafeFile.OpenRead(source);
            bytes = new byte[(int)source.Length];
            var read = 0;
            while (read < bytes.Length)
            {
                var n = await file.ReadAsync(bytes.AsMemory(read), limit.Token).ConfigureAwait(false);
                if (n == 0)
                {
                    return (ContentOutcome.Changed, null); // shorter than when resolved
                }

                read += n;
            }

            if (file.Length != source.Length)
            {
                return (ContentOutcome.Changed, null);
            }

            SafeFile.EnsureUnchanged(source);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (ContentOutcome.TimedOut, null);
        }
        catch (PreviewException ex) when (ex.Reason == PreviewFailure.ChangedDuringRead)
        {
            return (ContentOutcome.Changed, null);
        }
        catch (PreviewException)
        {
            return (ContentOutcome.Unreadable, null);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return (ContentOutcome.Missing, null);
        }
        catch (Exception ex) when (SafeFile.IsIo(ex))
        {
            return (ContentOutcome.Unreadable, null);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (limit.IsCancellationRequested || elapsed.Elapsed >= timeout)
        {
            // The time limit passed while reading. A fast read may not observe it, and the CancelAfter timer itself can fire late on a
            // busy thread pool (Phase 14 finding: a zero limit was reported as Indexed in a loaded Release test run), so the clock decides.
            return (ContentOutcome.TimedOut, null);
        }

        return Decode(bytes);
    }

    /// <summary>Decodes and normalizes the bytes of a whole file (internal for tests).</summary>
    internal static (ContentOutcome Outcome, string? Text) Decode(ReadOnlySpan<byte> bytes)
    {
        Encoding encoding;
        var start = 0;
        if (TextEncodings.FromBom(bytes) is { } bom)
        {
            encoding = bom;
            start = TextEncodings.BomLength(bom);
        }
        else
        {
            var sniff = TextEncodings.SniffWithoutBom(bytes[..Math.Min(bytes.Length, 64 * 1024)], complete: bytes.Length <= 64 * 1024);
            if (sniff == TextSniff.Binary)
            {
                return (ContentOutcome.Binary, null);
            }

            encoding = TextEncodings.Choose(bytes[..Math.Min(bytes.Length, 64 * 1024)], complete: bytes.Length <= 64 * 1024).Encoding;
        }

        var text = encoding.GetString(bytes[start..]);
        var normalized = Normalize(text);
        return normalized.Length == 0 ? (ContentOutcome.Empty, null) : (ContentOutcome.Indexed, normalized);
    }

    /// <summary>
    /// Whitespace runs become one space and control or format characters (bidi overrides, zero-width marks, NUL) are removed,
    /// so the stored text is compact and cannot reorder or hide text when a snippet is displayed; at most
    /// <see cref="ContentLimits.MaxCharacters"/> characters are kept.
    /// </summary>
    internal static string Normalize(string text)
    {
        var sb = new StringBuilder(Math.Min(text.Length, ContentLimits.MaxCharacters));
        var space = false;
        foreach (var ch in text)
        {
            if (sb.Length >= ContentLimits.MaxCharacters)
            {
                break;
            }

            if (char.IsWhiteSpace(ch) || char.IsControl(ch))
            {
                space = sb.Length > 0;
                continue;
            }

            if (char.GetUnicodeCategory(ch) is System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.PrivateUse || ch == (char)0xFFFD)
            {
                continue;
            }

            if (space)
            {
                sb.Append(' ');
                space = false;
            }

            sb.Append(ch);
        }

        if (sb.Length > ContentLimits.MaxCharacters)
        {
            sb.Length = ContentLimits.MaxCharacters;
        }

        // Never end in the middle of a surrogate pair.
        if (sb.Length > 0 && char.IsHighSurrogate(sb[^1]))
        {
            sb.Length--;
        }

        return sb.ToString();
    }
}
