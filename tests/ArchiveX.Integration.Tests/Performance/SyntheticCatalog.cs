using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using ArchiveX.Domain.Library;
using ArchiveX.Domain.Search;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Integration.Tests.Performance;

/// <summary>
/// Reproducible synthetic catalog (records only — no files exist on disk). Generated with a fixed seed, so every run at
/// the same size produces identical rows. Distribution (documented in docs/PERFORMANCE.md):
/// <list type="bullet">
/// <item>names "word-word-NNNNNNN.ext" from 40 Turkish/English words (each word in ~5 % of names), weighted extensions;</item>
/// <item>sizes log-uniform 1 KiB – 1 GiB; added times spread over 3 years; 2 % favorites; 0.5 % in the trash;</item>
/// <item>90 % referenced (one source, 500 files per folder), 10 % managed (one blob each);</item>
/// <item>50 tags (skewed: tag 0 is the most common), 0–2 tags per item; 30 collections (10 roots × 2 children), 25 % of items in one;</item>
/// <item>full-text rows written exactly like <c>SearchIndexWriter</c> (normalized name, extension, path, tags, collections).</item>
/// </list>
/// Templates are cached in %TEMP%\ArchiveX.Bench (synthetic data only; safe to delete) and copied into an isolated
/// <see cref="TestDirectory"/> for every run, so the user's real catalog is never involved.
/// </summary>
internal static class SyntheticCatalog
{
    /// <summary>Bump when the generator changes so stale templates are not reused.</summary>
    public const int GeneratorVersion = 2;

    public const string SourceRoot = @"D:\SyntheticArchive";

    public static readonly string[] Words =
    [
        "rapor", "fatura", "tatil", "proje", "sozlesme", "toplanti", "aile", "dugun", "okul", "ofis",
        "invoice", "holiday", "project", "contract", "meeting", "family", "wedding", "school", "office", "summer",
        "winter", "beach", "mountain", "city", "concert", "birthday", "scan", "receipt", "draft", "final",
        "budget", "plan", "design", "logo", "photo", "video", "music", "backup", "archive", "notes",
    ];

    private static readonly (string Ext, int Weight)[] Extensions =
    [
        (".jpg", 35), (".png", 10), (".pdf", 10), (".docx", 8), (".txt", 7), (".mp4", 5), (".xlsx", 5),
        (".mp3", 5), (".heic", 4), (".zip", 3), (".psd", 3), (".bin", 5),
    ];

    public static readonly Guid SourceId = new("0190a000-0000-7000-8000-000000000001");

    public const int TagCount = 50;
    public const int CollectionCount = 30;

    public static Guid TagId(int i) => new($"0190a000-0000-7000-8001-{i:D12}");

    public static Guid CollectionId(int i) => new($"0190a000-0000-7000-8002-{i:D12}");

    public static string TemplateDirectory =>
        Path.Combine(Path.GetTempPath(), "ArchiveX.Bench");

    public static string TemplatePath(int items) =>
        Path.Combine(TemplateDirectory, $"catalog-g{GeneratorVersion}-{items}.db");

    /// <summary>
    /// Creates an isolated library seeded with <paramref name="items"/> synthetic records (from a cached template when one
    /// exists). Returns the seeding time when the template had to be generated.
    /// </summary>
    public static async Task<(TestDirectory Directory, TimeSpan? SeedTime)> PrepareAsync(int items)
    {
        var template = TemplatePath(items);
        TimeSpan? seedTime = null;
        if (!File.Exists(template))
        {
            seedTime = await CreateTemplateAsync(items, template);
        }

        var dir = new TestDirectory();
        var db = Path.Combine(dir.Combine("appdata"), "library", "archivex.db");
        Directory.CreateDirectory(Path.GetDirectoryName(db)!);
        File.Copy(template, db);
        return (dir, seedTime);
    }

    private static async Task<TimeSpan> CreateTemplateAsync(int items, string template)
    {
        Directory.CreateDirectory(TemplateDirectory);
        using var dir = new TestDirectory();
        var watch = Stopwatch.StartNew();
        var lib = await TestLibrary.CreateAsync(dir);
        try
        {
            Seed(lib.Connections, items);
        }
        finally
        {
            lib.CloseKeepingFiles();
        }

        watch.Stop();
        var temp = template + ".tmp";
        File.Copy(lib.Paths.DatabaseFile, temp, overwrite: true);
        File.Move(temp, template, overwrite: true);
        return watch.Elapsed;
    }

    /// <summary>Deterministic name of item <paramref name="i"/> (used by benchmarks to pick known search terms).</summary>
    public static string NameOf(int i, Random rnd, out string ext)
    {
        ext = PickExtension(rnd);
        return string.Create(CultureInfo.InvariantCulture,
            $"{Words[rnd.Next(Words.Length)]}-{Words[rnd.Next(Words.Length)]}-{i:D7}{ext}");
    }

    private static string PickExtension(Random rnd)
    {
        var total = Extensions.Sum(e => e.Weight);
        var pick = rnd.Next(total);
        foreach (var (ext, weight) in Extensions)
        {
            if (pick < weight)
            {
                return ext;
            }

            pick -= weight;
        }

        return ".bin";
    }

    public static void Seed(ArchiveX.Infrastructure.Persistence.SqliteConnectionFactory connections, int items)
    {
        var rnd = new Random(20261117);
        var baseTime = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        const long ThreeYears = 3L * 365 * 24 * 3600 * 1000;

        using var c = connections.Open();
        Exec(c, null, "PRAGMA synchronous = OFF"); // seeding only (disposable template); the app always uses FULL
        using var tx = c.BeginTransaction();

        Exec(c, tx, "INSERT INTO Sources (id, root_path, root_key, display_name, availability, added_utc, last_scan_utc, scan_number) VALUES ($id, $p, $k, 'Synthetic', 1, $t, $t, 1)",
            ("$id", SourceId.ToString("D")), ("$p", SourceRoot), ("$k", PathKey.From(SourceRoot)), ("$t", baseTime));

        var tagNames = new string[TagCount];
        for (var t = 0; t < TagCount; t++)
        {
            tagNames[t] = $"tag{t:D2}-{Words[t % Words.Length]}";
            Exec(c, tx, "INSERT INTO Tags (id, name, name_key, color) VALUES ($id, $n, $k, '#336699')",
                ("$id", TagId(t).ToString("D")), ("$n", tagNames[t]), ("$k", tagNames[t].ToUpperInvariant()));
        }

        var collectionNames = new string[CollectionCount];
        for (var k = 0; k < CollectionCount; k++)
        {
            collectionNames[k] = $"collection{k:D2}";
            Guid? parent = k < 10 ? null : CollectionId((k - 10) / 2);
            Exec(c, tx, "INSERT INTO Collections (id, parent_id, name, created_utc, modified_utc) VALUES ($id, $p, $n, $t, $t)",
                ("$id", CollectionId(k).ToString("D")), ("$p", parent?.ToString("D")), ("$n", collectionNames[k]), ("$t", baseTime));
        }

        using var item = Prepare(c, tx, """
            INSERT INTO LibraryItems (id, display_name, sort_name, extension, is_favorite, size_bytes, content_hash, storage_presence, availability, added_utc, modified_utc, trashed_utc)
            VALUES ($id, $name, $sort, $ext, $fav, $size, $hash, $sp, 1, $added, $added, $trash)
            """, "$id", "$name", "$sort", "$ext", "$fav", "$size", "$hash", "$sp", "$added", "$trash");
        using var refLoc = Prepare(c, tx, """
            INSERT INTO FileLocations (id, item_id, kind, source_id, path, path_key, dir_key, availability, size_bytes, last_write_utc, last_seen_utc, seen_scan, added_utc)
            VALUES ($lid, $id, 2, $src, $path, $key, $dir, 1, $size, $added, $added, 1, $added)
            """, "$lid", "$id", "$src", "$path", "$key", "$dir", "$size", "$added");
        using var blob = Prepare(c, tx, "INSERT INTO ManagedBlobs (hash, size_bytes, relative_path, stored_utc, last_verified_utc) VALUES ($h, $size, $rel, $added, $added)",
            "$h", "$size", "$rel", "$added");
        using var mLoc = Prepare(c, tx, """
            INSERT INTO FileLocations (id, item_id, kind, blob_hash, availability, size_bytes, last_seen_utc, added_utc)
            VALUES ($lid, $id, 1, $h, 1, $size, $added, $added)
            """, "$lid", "$id", "$h", "$size", "$added");
        using var tag = Prepare(c, tx, "INSERT INTO ItemTags (item_id, tag_id) VALUES ($id, $tag)", "$id", "$tag");
        using var member = Prepare(c, tx, "INSERT INTO CollectionItems (collection_id, item_id, added_utc) VALUES ($col, $id, $added)", "$col", "$id", "$added");
        using var doc = Prepare(c, tx, "INSERT INTO IndexDocuments (doc_id, item_id, indexed_utc) VALUES ($doc, $id, $added)", "$doc", "$id", "$added");
        using var fts = Prepare(c, tx, "INSERT INTO ItemSearch (rowid, name, extension, path, description, tags, collections, content) VALUES ($doc, $name, $ext, $path, '', $tags, $cols, '')",
            "$doc", "$name", "$ext", "$path", "$tags", "$cols");

        var source = SourceId.ToString("D");
        Span<byte> hashBytes = stackalloc byte[32];
        Span<byte> seedBytes = stackalloc byte[8];
        var tagList = new List<string>(2);
        for (var i = 0; i < items; i++)
        {
            var id = new Guid(string.Create(CultureInfo.InvariantCulture, $"0190b000-0000-7000-8000-{i:D12}")).ToString("D");
            var name = NameOf(i, rnd, out var ext);
            var size = (long)Math.Pow(2, 10 + (rnd.NextDouble() * 20));
            var added = baseTime - (long)(rnd.NextDouble() * ThreeYears);
            var favorite = rnd.Next(50) == 0;
            var trashed = rnd.Next(200) == 0;
            var managed = rnd.Next(10) == 0;
            string? hash = null;
            string path = string.Empty;
            if (managed)
            {
                BitConverter.TryWriteBytes(seedBytes, (long)i);
                SHA256.HashData(seedBytes, hashBytes);
                hash = Convert.ToHexStringLower(hashBytes);
            }

            Set(item, id, name, name.ToUpperInvariant(), LibraryItem.ExtensionOf(name), favorite ? 1 : 0, size, hash, managed ? 1 : 2, added, trashed ? added : null);
            item.ExecuteNonQuery();
            var lid = new Guid(string.Create(CultureInfo.InvariantCulture, $"0190c000-0000-7000-8000-{i:D12}")).ToString("D");
            if (managed)
            {
                Set(blob, hash, size, $"blobs/{hash![..2]}/{hash[2..4]}/{hash}", added);
                blob.ExecuteNonQuery();
                Set(mLoc, lid, id, hash, size, added);
                mLoc.ExecuteNonQuery();
            }
            else
            {
                var folder = string.Create(CultureInfo.InvariantCulture, $@"{SourceRoot}\{2024 + (i % 3)}\folder{i / 500:D5}");
                path = folder + "\\" + name;
                Set(refLoc, lid, id, source, path, PathKey.From(path), PathKey.From(folder), size, added);
                refLoc.ExecuteNonQuery();
            }

            tagList.Clear();
            var tagCount = rnd.Next(10) switch { < 4 => 0, < 8 => 1, _ => 2 };
            for (var t = 0; t < tagCount; t++)
            {
                var r = rnd.NextDouble();
                var tagIndex = (int)(TagCount * r * r);
                if (tagList.Contains(tagNames[tagIndex]))
                {
                    continue;
                }

                tagList.Add(tagNames[tagIndex]);
                Set(tag, id, TagId(tagIndex).ToString("D"));
                tag.ExecuteNonQuery();
            }

            var collection = string.Empty;
            if (rnd.Next(4) == 0)
            {
                var k = rnd.Next(CollectionCount);
                collection = collectionNames[k];
                Set(member, CollectionId(k).ToString("D"), id, added);
                member.ExecuteNonQuery();
            }

            Set(doc, i + 1, id, added);
            doc.ExecuteNonQuery();
            tagList.Sort(StringComparer.Ordinal);
            Set(fts, i + 1, SearchText.Normalize(name), SearchText.Normalize(LibraryItem.ExtensionOf(name)), SearchText.Normalize(path),
                SearchText.Normalize(string.Join(" | ", tagList)), SearchText.Normalize(collection));
            fts.ExecuteNonQuery();
        }

        // Rows were written without name trigram rows (like a library upgraded from schema 5): mark the trigram table incomplete
        // so name search scans until the backfill ran (a template generated at schema 6 would otherwise claim "ready").
        Exec(c, tx, "UPDATE Settings SET value = 'pending' WHERE key = 'search.trigram.state'");
        tx.Commit();
        Exec(c, null, "PRAGMA wal_checkpoint(TRUNCATE)");
    }

    /// <summary>Synthetic files on disk for scan benchmarks: nested folders, deterministic sizes and times.</summary>
    public static int WriteFileTree(string root, int files, int filesPerFolder = 50, int nestedDepth = 0)
    {
        var rnd = new Random(42);
        var time = new DateTime(2025, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        var written = 0;
        var payload = new byte[256];
        for (var i = 0; i < files; i++)
        {
            var folder = Path.Combine(root, $"a{i / (filesPerFolder * 20):D3}", $"b{i / filesPerFolder:D5}");
            if (i % filesPerFolder == 0)
            {
                Directory.CreateDirectory(folder);
            }

            var path = Path.Combine(folder, NameOf(i, rnd, out _));
            using (var f = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.None))
            {
                f.Write(payload, 0, 1 + (i % payload.Length));
            }

            File.SetLastWriteTimeUtc(path, time.AddMinutes(i));
            written++;
        }

        // One deeply nested branch (deep folders are walked iteratively; the scanner uses an explicit stack).
        var deep = root;
        for (var d = 0; d < nestedDepth; d++)
        {
            deep = Path.Combine(deep, $"nested{d:D2}");
        }

        if (nestedDepth > 0)
        {
            Directory.CreateDirectory(deep);
            File.WriteAllText(Path.Combine(deep, "deep-file.txt"), "deep");
            written++;
        }

        return written;
    }

    private static SqliteCommand Prepare(SqliteConnection c, SqliteTransaction tx, string sql, params string[] names)
    {
        var command = c.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var name in names)
        {
            command.Parameters.Add(new SqliteParameter { ParameterName = name });
        }

        command.Prepare();
        return command;
    }

    private static void Set(SqliteCommand command, params object?[] values)
    {
        for (var i = 0; i < values.Length; i++)
        {
            command.Parameters[i].Value = values[i] ?? DBNull.Value;
        }
    }

    private static void Exec(SqliteConnection c, SqliteTransaction? tx, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = c.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        command.ExecuteNonQuery();
    }

    public static string Describe(int items) => string.Create(CultureInfo.InvariantCulture,
        $"{items:N0} synthetic records (generator v{GeneratorVersion}, seed 20261117)");
}
