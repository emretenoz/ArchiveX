using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace ArchiveX.Infrastructure.Persistence.Migrations;

/// <summary>A forward-only schema change. The checksum detects scripts edited after release.</summary>
public sealed record Migration(int Version, string Name, string Sql)
{
    /// <summary>SHA-256 of the script with normalized line endings.</summary>
    public string Checksum { get; } = Convert.ToHexStringLower(
        SHA256.HashData(Encoding.UTF8.GetBytes(Sql.ReplaceLineEndings("\n"))));
}

/// <summary>Loads the migrations embedded in this assembly (<c>Scripts/NNNN_name.sql</c>).</summary>
public static partial class EmbeddedMigrations
{
    private static readonly Lazy<IReadOnlyList<Migration>> Cache = new(Load);

    public static IReadOnlyList<Migration> All => Cache.Value;

    private static Migration[] Load()
    {
        var assembly = typeof(EmbeddedMigrations).Assembly;
        var migrations = new List<Migration>();
        foreach (var resource in assembly.GetManifestResourceNames())
        {
            var match = ResourceName().Match(resource);
            if (!match.Success)
            {
                continue;
            }

            using var stream = assembly.GetManifestResourceStream(resource)
                ?? throw new InvalidOperationException($"Missing resource {resource}.");
            using var reader = new StreamReader(stream, Encoding.UTF8);
            migrations.Add(new Migration(
                int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture),
                match.Groups[2].Value,
                reader.ReadToEnd()));
        }

        return migrations.OrderBy(m => m.Version).ToArray();
    }

    [GeneratedRegex(@"\.Persistence\.Migrations\.Scripts\.(\d{4})_([A-Za-z0-9_]+)\.sql$")]
    private static partial Regex ResourceName();
}
