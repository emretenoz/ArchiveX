using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace ArchiveX.Application.Sync;

/// <summary>
/// Canonical value hashes for the sync base (ADR-121). A hash only says "same value or not"; it is never used as proof of origin.
/// SHA-256 of a type-prefixed UTF-8 encoding, first 128 bits as lower-case hex (collisions are not a practical concern for equality
/// of a user's own metadata, and the full digest would double the base table).
/// </summary>
public static class SyncHash
{
    public const string Null = "-";

    public static string Text(string? value) => value is null ? Null : Of("s", value);

    public static string Tag(string name, string? color) => Of("tag", name + "\n" + (color ?? string.Empty));

    public static string Collection(Guid? parentId, string name, string? description, bool isSmart, string? filter) =>
        Of("col", string.Join('\n',
            parentId?.ToString("D") ?? string.Empty, name, description ?? string.Empty,
            isSmart ? "1" : "0", filter ?? string.Empty));

    /// <summary>A sorted, comma-separated id list (the stored form of a set base).</summary>
    public static string SetText(IEnumerable<Guid> ids) =>
        string.Join(',', ids.Distinct().Select(i => i.ToString("D")).Order(StringComparer.Ordinal));

    public static SortedSet<Guid> ParseSet(string? text)
    {
        var set = new SortedSet<Guid>();
        if (string.IsNullOrEmpty(text))
        {
            return set;
        }

        foreach (var part in text.Split(','))
        {
            if (Guid.TryParseExact(part, "D", out var id))
            {
                set.Add(id);
            }
        }

        return set;
    }

    /// <summary>Full SHA-256 of a stream as lower-case hex (packages and transferred files).</summary>
    public static async Task<string> Sha256Async(Stream stream, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
        {
            sha.AppendData(buffer, 0, read);
        }

        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    public static string Sha256Hex(ReadOnlySpan<byte> data) => Convert.ToHexStringLower(SHA256.HashData(data));

    public static bool IsSha256Hex(string? value) =>
        value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static string Of(string type, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(type + ":" + value);
        return Convert.ToHexStringLower(SHA256.HashData(bytes).AsSpan(0, 16));
    }

    internal static string Invariant(long value) => value.ToString(CultureInfo.InvariantCulture);
}
