using System.Globalization;
using System.Text;

namespace ArchiveX.Application.Security;

/// <summary>
/// Mark-of-the-Web: the <c>Zone.Identifier</c> alternate data stream Windows browsers and mail clients attach to downloaded
/// files. SmartScreen, Office Protected View and script hosts use it. Copying a file's main stream (as the vault import does)
/// drops it, so ArchiveX records the zone number at import and puts it back on "Open with" copies.
/// <para>
/// Only the zone number is ever read or written. <c>HostUrl</c> and <c>ReferrerUrl</c> (where the file came from) are
/// personal browsing data and are never stored, logged or copied.
/// </para>
/// </summary>
public static class ZoneIdentifier
{
    public const int Internet = 3;
    public const int Restricted = 4;
    public const string MetadataKey = "origin.zone_id";
    private const string StreamName = ":Zone.Identifier";
    private const int MaxStreamBytes = 4096;

    /// <summary>The recorded zone (0–4) of <paramref name="path"/>, or null when it has none or it cannot be read.</summary>
    public static int? Read(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        try
        {
            using var stream = new FileStream(path + StreamName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[MaxStreamBytes];
            var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            return Parse(Encoding.UTF8.GetString(buffer, 0, read));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null; // no stream (most files), FAT/exFAT/network without streams, or access denied
        }
    }

    /// <summary>Parses the <c>ZoneId=</c> line of a Zone.Identifier stream (bounded input; anything else is ignored).</summary>
    public static int? Parse(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        foreach (var raw in text.Split('\n', 64))
        {
            var line = raw.Trim().TrimStart((char)0xFEFF);
            if (line.StartsWith("ZoneId=", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(line.AsSpan(7).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var zone)
                && zone is >= 0 and <= Restricted)
            {
                return zone;
            }
        }

        return null;
    }

    /// <summary>Marks <paramref name="path"/> with <paramref name="zone"/> (best effort: false on file systems without streams).</summary>
    public static bool Write(string path, int zone)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentOutOfRangeException.ThrowIfLessThan(zone, 0);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(zone, Restricted);
        try
        {
            File.WriteAllText(path + StreamName, string.Create(CultureInfo.InvariantCulture, $"[ZoneTransfer]\r\nZoneId={zone}\r\n"), Encoding.ASCII);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }
}
