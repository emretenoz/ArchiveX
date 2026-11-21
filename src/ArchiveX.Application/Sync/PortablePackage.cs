using System.Buffers;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ArchiveX.Application.Sync;

/// <summary>
/// Writes a portable metadata package (ADR-120): a ZIP with <c>records.jsonl</c> (one JSON object per line, streamed, never held in
/// memory) and <c>manifest.json</c> (written last, with the SHA-256, byte and line count of the records). Records must be written in
/// rank order; items and tombstones in ascending id order (the reader detects duplicates without keeping ids).
/// </summary>
public sealed class PortablePackageWriter : IDisposable
{
    private static readonly byte[] NewLine = "\n"u8.ToArray();

    private readonly ZipArchive _zip;
    private readonly Stream _records;
    private readonly IncrementalHash _sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private readonly ArrayBufferWriter<byte> _line = new(4096);
    private long _bytes;
    private long _lines;
    private int _rank;
    private string? _lastOrderedId;
    private long _tags, _collections, _sources, _items, _tombstones;
    private bool _completed;

    private PortablePackageWriter(Stream output)
    {
        _zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8);
        _records = _zip.CreateEntry(PortableFormat.RecordsEntry, CompressionLevel.Optimal).Open();
    }

    public static PortablePackageWriter Create(Stream output)
    {
        ArgumentNullException.ThrowIfNull(output);
        return new PortablePackageWriter(output);
    }

    public PortableCounts Counts => new(_tags, _collections, _sources, _items, _tombstones);

    public long BytesWritten => _bytes;

    public void Write(PortableRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        ObjectDisposedException.ThrowIf(_completed, this);
        if (record.Rank < _rank)
        {
            throw new InvalidOperationException("Records must be written in rank order (tags, collections, sources, items, tombstones).");
        }

        if (record.Rank != _rank)
        {
            _rank = record.Rank;
            _lastOrderedId = null;
        }

        if (record is PortableItem or PortableTombstone)
        {
            var key = OrderKey(record);
            if (_lastOrderedId is not null && string.CompareOrdinal(key, _lastOrderedId) <= 0)
            {
                throw new InvalidOperationException("Items and tombstones must be written in ascending id order.");
            }

            _lastOrderedId = key;
        }

        _line.Clear();
        using (var json = new Utf8JsonWriter(_line, new JsonWriterOptions { SkipValidation = false }))
        {
            PortableJson.WriteRecord(json, record);
        }

        if (_line.WrittenCount > PortableFormat.MaxRecordBytes)
        {
            throw new PortablePackageException(PackageProblem.TooLarge, $"A record of {record.GetType().Name} {record.Id} is larger than {PortableFormat.MaxRecordBytes} bytes.");
        }

        _records.Write(_line.WrittenSpan);
        _records.Write(NewLine);
        _sha.AppendData(_line.WrittenSpan);
        _sha.AppendData(NewLine);
        _bytes += _line.WrittenCount + 1;
        _lines++;
        switch (record)
        {
            case PortableTag: _tags++; break;
            case PortableCollection: _collections++; break;
            case PortableSource: _sources++; break;
            case PortableItem: _items++; break;
            case PortableTombstone: _tombstones++; break;
        }
    }

    internal static string OrderKey(PortableRecord record) => record is PortableTombstone t
        ? ((int)t.Kind).ToString(CultureInfo.InvariantCulture) + ":" + t.Id.ToString("D")
        : record.Id.ToString("D");

    /// <summary>Closes the records, writes the manifest and the ZIP directory. The manifest's integrity fields are filled here.</summary>
    public PortableManifest Complete(PortableManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ObjectDisposedException.ThrowIf(_completed, this);
        _records.Dispose();
        var completed = manifest with
        {
            Counts = Counts,
            RecordsSha256 = Convert.ToHexStringLower(_sha.GetHashAndReset()),
            RecordsBytes = _bytes,
            RecordLines = _lines,
        };
        using (var stream = _zip.CreateEntry(PortableFormat.ManifestEntry, CompressionLevel.Optimal).Open())
        using (var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            PortableJson.WriteManifest(json, completed);
        }

        _zip.Dispose();
        _completed = true;
        return completed;
    }

    public void Dispose()
    {
        if (!_completed)
        {
            _records.Dispose();
            _zip.Dispose();
            _completed = true;
        }

        _sha.Dispose();
    }
}

/// <summary>
/// Reads a package strictly: exactly the two known entries, bounded sizes (the declared and the actual size), the manifest version
/// check before any record is read, and the records' SHA-256, byte and line count compared with the manifest when the last record has
/// been read (<see cref="ReadRecords"/> throws if they differ). Integrity is not authentication: a matching hash says the package is
/// complete and unchanged since it was written, not who wrote it (ADR-120).
/// </summary>
public sealed class PortablePackageReader : IDisposable
{
    private readonly FileStream _file;
    private readonly ZipArchive _zip;
    private readonly ZipArchiveEntry _recordsEntry;

    private PortablePackageReader(FileStream file, ZipArchive zip, ZipArchiveEntry records, PortableManifest manifest, bool newerMinor)
    {
        _file = file;
        _zip = zip;
        _recordsEntry = records;
        Manifest = manifest;
        IsNewerMinorVersion = newerMinor;
    }

    public PortableManifest Manifest { get; }

    /// <summary>Written by a newer ArchiveX whose format this build can still read (unknown record kinds and fields are skipped).</summary>
    public bool IsNewerMinorVersion { get; }

    /// <exception cref="PortablePackageException">Not a package, damaged, truncated, or a version this build cannot read.</exception>
    public static PortablePackageReader Open(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024);
        ZipArchive? zip = null;
        try
        {
            try
            {
                zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true, Encoding.UTF8);
            }
            catch (InvalidDataException ex)
            {
                throw new PortablePackageException(file.Length < 22 ? PackageProblem.Truncated : PackageProblem.NotAPackage,
                    "The file is not an ArchiveX metadata package, or it is incomplete (its directory could not be read).", ex);
            }

            if (zip.Entries.Count != 2)
            {
                throw new PortablePackageException(PackageProblem.NotAPackage, "The file does not have the structure of an ArchiveX metadata package.");
            }

            var manifestEntry = zip.GetEntry(PortableFormat.ManifestEntry);
            var recordsEntry = zip.GetEntry(PortableFormat.RecordsEntry);
            if (manifestEntry is null || recordsEntry is null)
            {
                throw new PortablePackageException(PackageProblem.NotAPackage, "The file does not have the structure of an ArchiveX metadata package.");
            }

            if (manifestEntry.Length > PortableFormat.MaxManifestBytes || recordsEntry.Length > PortableFormat.MaxRecordsBytes)
            {
                throw new PortablePackageException(PackageProblem.TooLarge, "The package is larger than ArchiveX accepts.");
            }

            byte[] manifestBytes;
            try
            {
                using var stream = manifestEntry.Open();
                manifestBytes = ReadBounded(stream, PortableFormat.MaxManifestBytes);
            }
            catch (InvalidDataException ex)
            {
                throw new PortablePackageException(PackageProblem.Corrupt, "The package manifest is damaged.", ex);
            }

            var (manifest, newerMinor) = PortableJson.ReadManifest(manifestBytes);
            if (manifest.RecordsBytes != recordsEntry.Length)
            {
                throw new PortablePackageException(PackageProblem.IntegrityMismatch, "The package records do not have the size its manifest states.");
            }

            return new PortablePackageReader(file, zip, recordsEntry, manifest, newerMinor);
        }
        catch
        {
            zip?.Dispose();
            file.Dispose();
            throw;
        }
    }

    private static byte[] ReadBounded(Stream stream, int max)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
        {
            if (buffer.Length + read > max)
            {
                throw new PortablePackageException(PackageProblem.TooLarge, "The package manifest is larger than ArchiveX accepts.");
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    /// <summary>
    /// Streams the records in file order. Throws <see cref="PortablePackageException"/> on the first malformed record, on records out of
    /// order or duplicated, and — after the last line — when the content does not match the manifest. Callers that change anything must
    /// first complete one full pass (<see cref="PortablePackageValidator"/>).
    /// </summary>
    public IEnumerable<PortableRecord> ReadRecords(CancellationToken cancellationToken)
    {
        Stream stream;
        try
        {
            stream = _recordsEntry.Open();
        }
        catch (InvalidDataException ex)
        {
            throw new PortablePackageException(PackageProblem.Corrupt, "The package records are damaged.", ex);
        }

        using (stream)
        using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            var buffer = new byte[64 * 1024];
            var line = new ArrayBufferWriter<byte>(4096);
            long bytes = 0, lines = 0;
            var rank = 0;
            string? lastOrdered = null;
            int read;
            while (true)
            {
                try
                {
                    read = stream.Read(buffer, 0, buffer.Length);
                }
                catch (InvalidDataException ex)
                {
                    throw new PortablePackageException(PackageProblem.Corrupt, "The package records are damaged (decompression failed).", ex);
                }

                if (read == 0)
                {
                    break;
                }

                cancellationToken.ThrowIfCancellationRequested();
                sha.AppendData(buffer, 0, read);
                bytes += read;
                if (bytes > Manifest.RecordsBytes)
                {
                    throw new PortablePackageException(PackageProblem.IntegrityMismatch, "The package records are longer than its manifest states.");
                }

                var start = 0;
                for (var i = 0; i < read; i++)
                {
                    if (buffer[i] != (byte)'\n')
                    {
                        continue;
                    }

                    if (line.WrittenCount + (i - start) > PortableFormat.MaxRecordBytes)
                    {
                        throw new PortablePackageException(PackageProblem.TooLarge, $"Record {lines + 1} is larger than {PortableFormat.MaxRecordBytes} bytes.");
                    }

                    line.Write(buffer.AsSpan(start, i - start));
                    lines++;
                    if (lines > PortableFormat.MaxRecords)
                    {
                        throw new PortablePackageException(PackageProblem.TooLarge, "The package has more records than ArchiveX accepts.");
                    }

                    var record = PortableJson.ReadRecord(line.WrittenSpan, lines, IsNewerMinorVersion);
                    line.Clear();
                    start = i + 1;
                    if (record is null)
                    {
                        continue; // a record kind from a newer minor version
                    }

                    if (record.Rank < rank)
                    {
                        throw new PortablePackageException(PackageProblem.WrongOrder, $"Record {lines} is out of order.");
                    }

                    if (record.Rank != rank)
                    {
                        rank = record.Rank;
                        lastOrdered = null;
                    }

                    if (record is PortableItem or PortableTombstone)
                    {
                        var key = PortablePackageWriter.OrderKey(record);
                        if (lastOrdered is not null && string.CompareOrdinal(key, lastOrdered) <= 0)
                        {
                            throw new PortablePackageException(string.Equals(key, lastOrdered, StringComparison.Ordinal) ? PackageProblem.DuplicateId : PackageProblem.WrongOrder,
                                string.Equals(key, lastOrdered, StringComparison.Ordinal) ? $"Record {lines}: the id {record.Id} appears twice." : $"Record {lines} is out of order.");
                        }

                        lastOrdered = key;
                    }

                    yield return record;
                }

                if (line.WrittenCount + (read - start) > PortableFormat.MaxRecordBytes)
                {
                    throw new PortablePackageException(PackageProblem.TooLarge, $"Record {lines + 1} is larger than {PortableFormat.MaxRecordBytes} bytes.");
                }

                line.Write(buffer.AsSpan(start, read - start));
            }

            if (line.WrittenCount > 0)
            {
                throw new PortablePackageException(PackageProblem.Truncated, "The last package record is incomplete.");
            }

            if (bytes != Manifest.RecordsBytes || lines != Manifest.RecordLines)
            {
                throw new PortablePackageException(PackageProblem.Truncated, "The package records are shorter than its manifest states.");
            }

            if (!string.Equals(Convert.ToHexStringLower(sha.GetHashAndReset()), Manifest.RecordsSha256, StringComparison.Ordinal))
            {
                throw new PortablePackageException(PackageProblem.IntegrityMismatch, "The package records do not match the checksum in its manifest (the file was changed or damaged).");
            }
        }
    }

    public void Dispose()
    {
        _zip.Dispose();
        _file.Dispose();
    }
}

/// <summary>Summary of a package that passed full validation.</summary>
public sealed record PackageSummary(
    PortableManifest Manifest,
    bool IsNewerMinorVersion,
    IReadOnlyList<PortableSource> Sources,
    IReadOnlyDictionary<Guid, long> ItemsPerSource,
    long ItemsWithoutLocation,
    long TotalItemBytes);

/// <summary>
/// One full pass over a package before anything is changed: structure, order, duplicate ids, references (every tag, collection,
/// parent and folder an item or collection refers to is defined in the package), value rules (names, colors, hashes), the record
/// counts and the checksum. Definitions (tags, collections, folders) are bounded by <see cref="PortableFormat.MaxDefinitions"/>.
/// </summary>
public static class PortablePackageValidator
{
    public static PackageSummary Validate(PortablePackageReader reader, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var tags = new HashSet<Guid>();
        var collections = new HashSet<Guid>();
        var manual = new HashSet<Guid>();
        var sources = new List<PortableSource>();
        var sourceIds = new HashSet<Guid>();
        var perSource = new Dictionary<Guid, long>();
        long items = 0, tombstones = 0, withoutLocation = 0, totalBytes = 0;
        foreach (var record in reader.ReadRecords(cancellationToken))
        {
            switch (record)
            {
                case PortableTag t:
                    Definition(tags, t.Id, "tag");
                    break;
                case PortableCollection c:
                    if (c.ParentId is { } parent && !collections.Contains(parent))
                    {
                        throw Invalid(PackageProblem.InvalidReference, $"Collection {c.Id} refers to parent {parent}, which is not defined before it.");
                    }

                    Definition(collections, c.Id, "collection");
                    if (!c.IsSmart)
                    {
                        manual.Add(c.Id);
                    }

                    break;
                case PortableSource s:
                    Definition(sourceIds, s.Id, "folder");
                    sources.Add(s);
                    break;
                case PortableItem i:
                    items++;
                    totalBytes += i.SizeBytes;
                    foreach (var tag in i.Tags)
                    {
                        if (!tags.Contains(tag))
                        {
                            throw Invalid(PackageProblem.InvalidReference, $"Item {i.Id} refers to tag {tag}, which the package does not define.");
                        }
                    }

                    foreach (var collection in i.Collections)
                    {
                        if (!manual.Contains(collection))
                        {
                            throw Invalid(PackageProblem.InvalidReference, $"Item {i.Id} refers to collection {collection}, which the package does not define as a manual collection.");
                        }
                    }

                    if (i.Locations.Count == 0)
                    {
                        withoutLocation++;
                    }

                    foreach (var location in i.Locations.Select(l => l.SourceId).Distinct())
                    {
                        if (!sourceIds.Contains(location))
                        {
                            throw Invalid(PackageProblem.InvalidReference, $"Item {i.Id} refers to folder {location}, which the package does not define.");
                        }

                        perSource[location] = perSource.GetValueOrDefault(location) + 1;
                    }

                    break;
                case PortableTombstone:
                    tombstones++;
                    break;
            }
        }

        var counts = reader.Manifest.Counts;
        if (counts.Tags != tags.Count || counts.Collections != collections.Count || counts.Sources != sources.Count
            || counts.Items != items || counts.Tombstones != tombstones)
        {
            throw Invalid(PackageProblem.IntegrityMismatch, "The package does not contain the number of records its manifest states.");
        }

        return new PackageSummary(reader.Manifest, reader.IsNewerMinorVersion, sources, perSource, withoutLocation, totalBytes);
    }

    private static void Definition(HashSet<Guid> set, Guid id, string what)
    {
        if (!set.Add(id))
        {
            throw Invalid(PackageProblem.DuplicateId, $"The {what} {id} is defined twice.");
        }

        if (set.Count > PortableFormat.MaxDefinitions)
        {
            throw Invalid(PackageProblem.TooLarge, $"The package defines more than {PortableFormat.MaxDefinitions} {what}s.");
        }
    }

    private static PortablePackageException Invalid(PackageProblem problem, string message) => new(problem, message);
}

/// <summary>JSON encoding of manifests and records. Strict: wrong types, missing required fields and out-of-range values are errors.</summary>
internal static class PortableJson
{
    private static readonly JsonDocumentOptions DocumentOptions = new() { MaxDepth = PortableFormat.MaxDepth, AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow };

    public static void WriteManifest(Utf8JsonWriter w, PortableManifest m)
    {
        w.WriteStartObject();
        w.WriteString("format", PortableFormat.FormatName);
        w.WriteNumber("formatVersion", m.FormatVersion);
        w.WriteNumber("minReaderVersion", m.MinReaderVersion);
        w.WriteString("packageId", m.PackageId.ToString("D"));
        w.WriteNumber("createdUtc", m.CreatedUtc.ToUnixTimeMilliseconds());
        w.WriteStartObject("origin");
        w.WriteString("deviceId", m.OriginDeviceId.ToString("D"));
        w.WriteString("label", m.OriginLabel);
        w.WriteEndObject();
        w.WriteNumber("sequence", m.Sequence);
        w.WriteNumber("catalogSchema", m.CatalogSchema);
        if (m.AppVersion is not null)
        {
            w.WriteString("app", m.AppVersion);
        }

        w.WriteBoolean("partial", m.Partial);
        w.WriteStartArray("categories");
        foreach (var name in PortableCategoryNames.ToNames(m.Categories))
        {
            w.WriteStringValue(name);
        }

        w.WriteEndArray();
        w.WriteStartObject("counts");
        w.WriteNumber("tags", m.Counts.Tags);
        w.WriteNumber("collections", m.Counts.Collections);
        w.WriteNumber("sources", m.Counts.Sources);
        w.WriteNumber("items", m.Counts.Items);
        w.WriteNumber("tombstones", m.Counts.Tombstones);
        w.WriteEndObject();
        w.WriteStartObject("records");
        w.WriteString("entry", PortableFormat.RecordsEntry);
        w.WriteString("sha256", m.RecordsSha256);
        w.WriteNumber("bytes", m.RecordsBytes);
        w.WriteNumber("lines", m.RecordLines);
        w.WriteEndObject();
        w.WriteEndObject();
    }

    public static (PortableManifest Manifest, bool NewerMinor) ReadManifest(byte[] bytes)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(bytes, DocumentOptions);
        }
        catch (JsonException ex)
        {
            throw new PortablePackageException(PackageProblem.Corrupt, "The package manifest is not valid JSON.", ex);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !string.Equals(Str(root, "format", 64, required: true), PortableFormat.FormatName, StringComparison.Ordinal))
            {
                throw new PortablePackageException(PackageProblem.NotAPackage, "The file is not an ArchiveX metadata package.");
            }

            var version = Int(root, "formatVersion", required: true)!.Value;
            var minReader = Int(root, "minReaderVersion", required: true)!.Value;
            if (version < 1 || minReader < 1 || minReader > version)
            {
                throw new PortablePackageException(PackageProblem.InvalidField, "The package declares an invalid format version.");
            }

            if (minReader > PortableFormat.ReaderVersion)
            {
                throw new PortablePackageException(PackageProblem.UnsupportedVersion,
                    $"The package was written in format version {version}, which needs a newer ArchiveX (this one reads up to version {PortableFormat.ReaderVersion}). Nothing was changed.");
            }

            var origin = Obj(root, "origin");
            var counts = Obj(root, "counts");
            var records = Obj(root, "records");
            var manifest = new PortableManifest
            {
                FormatVersion = version,
                MinReaderVersion = minReader,
                PackageId = Id(root, "packageId", required: true)!.Value,
                CreatedUtc = DateTimeOffset.FromUnixTimeMilliseconds(Range(Long(root, "createdUtc", required: true)!.Value, 0, 253_402_300_799_999, "createdUtc")),
                OriginDeviceId = Id(origin, "deviceId", required: true)!.Value,
                OriginLabel = DeviceIdentity.NormalizeLabel(Str(origin, "label", DeviceIdentity.MaxLabelLength, required: true)),
                Sequence = Range(Long(root, "sequence", required: true)!.Value, 1, long.MaxValue, "sequence"),
                CatalogSchema = Int(root, "catalogSchema") ?? 0,
                AppVersion = Str(root, "app", 100),
                Partial = Bool(root, "partial") ?? false,
                Categories = PortableCategoryNames.FromNames(StrArray(root, "categories")),
                Counts = new PortableCounts(
                    Range(Long(counts, "tags", required: true)!.Value, 0, PortableFormat.MaxDefinitions, "counts.tags"),
                    Range(Long(counts, "collections", required: true)!.Value, 0, PortableFormat.MaxDefinitions, "counts.collections"),
                    Range(Long(counts, "sources", required: true)!.Value, 0, PortableFormat.MaxDefinitions, "counts.sources"),
                    Range(Long(counts, "items", required: true)!.Value, 0, PortableFormat.MaxRecords, "counts.items"),
                    Range(Long(counts, "tombstones", required: true)!.Value, 0, PortableFormat.MaxRecords, "counts.tombstones")),
                RecordsSha256 = Sha(records, "sha256", required: true)!,
                RecordsBytes = Range(Long(records, "bytes", required: true)!.Value, 0, PortableFormat.MaxRecordsBytes, "records.bytes"),
                RecordLines = Range(Long(records, "lines", required: true)!.Value, 0, PortableFormat.MaxRecords, "records.lines"),
            };
            if (!string.Equals(Str(records, "entry", 64, required: true), PortableFormat.RecordsEntry, StringComparison.Ordinal))
            {
                throw new PortablePackageException(PackageProblem.InvalidField, "The package manifest names an unknown records entry.");
            }

            return (manifest, version > PortableFormat.CurrentVersion);
        }
    }

    public static void WriteRecord(Utf8JsonWriter w, PortableRecord record)
    {
        w.WriteStartObject();
        switch (record)
        {
            case PortableTag t:
                w.WriteString("t", "tag");
                w.WriteString("id", t.Id.ToString("D"));
                w.WriteString("name", t.Name);
                OptString(w, "color", t.Color);
                OptString(w, "base", t.BaseHash);
                break;
            case PortableCollection c:
                w.WriteString("t", "col");
                w.WriteString("id", c.Id.ToString("D"));
                OptString(w, "parent", c.ParentId?.ToString("D"));
                w.WriteString("name", c.Name);
                OptString(w, "desc", c.Description);
                w.WriteBoolean("smart", c.IsSmart);
                OptString(w, "filter", c.Filter);
                OptString(w, "base", c.BaseHash);
                break;
            case PortableSource s:
                w.WriteString("t", "src");
                w.WriteString("id", s.Id.ToString("D"));
                w.WriteString("name", s.Name);
                OptString(w, "root", s.RootPath);
                break;
            case PortableItem i:
                WriteItem(w, i);
                break;
            case PortableTombstone d:
                w.WriteString("t", "tomb");
                w.WriteString("kind", d.Kind switch { TombstoneKind.Tag => "tag", TombstoneKind.Collection => "col", _ => "item" });
                w.WriteString("id", d.Id.ToString("D"));
                w.WriteNumber("deleted", d.DeletedUtcMs);
                OptString(w, "hash", d.ValueHash);
                break;
            default:
                throw new ArgumentException("Unknown record type.", nameof(record));
        }

        w.WriteEndObject();
    }

    private static void WriteItem(Utf8JsonWriter w, PortableItem i)
    {
        w.WriteString("t", "item");
        w.WriteString("id", i.Id.ToString("D"));
        w.WriteString("name", i.Name);
        OptString(w, "desc", i.Description);
        if (i.Favorite)
        {
            w.WriteBoolean("fav", true);
        }

        w.WriteNumber("size", i.SizeBytes);
        OptString(w, "sha256", i.ContentSha256);
        w.WriteNumber("added", i.AddedUtcMs);
        Ids(w, "tags", i.Tags);
        Ids(w, "cols", i.Collections);
        if (i.Locations.Count > 0)
        {
            w.WriteStartArray("loc");
            foreach (var l in i.Locations)
            {
                w.WriteStartObject();
                w.WriteString("src", l.SourceId.ToString("D"));
                w.WriteString("rel", l.RelativePath);
                w.WriteNumber("size", l.SizeBytes);
                if (l.LastWriteUtcMs is { } lw)
                {
                    w.WriteNumber("write", lw);
                }

                w.WriteEndObject();
            }

            w.WriteEndArray();
        }

        if (i.Media is { } m)
        {
            w.WriteStartObject("media");
            OptInt(w, "category", m.Category);
            OptString(w, "format", m.Format);
            OptInt(w, "width", m.Width);
            OptInt(w, "height", m.Height);
            OptLong(w, "durationMs", m.DurationMs);
            OptLong(w, "takenLocal", m.TakenLocalMs);
            OptInt(w, "takenOffset", m.TakenOffsetMinutes);
            OptString(w, "cameraMake", m.CameraMake);
            OptString(w, "cameraModel", m.CameraModel);
            OptString(w, "lens", m.Lens);
            OptString(w, "title", m.Title);
            OptString(w, "artist", m.Artist);
            OptString(w, "album", m.Album);
            OptString(w, "genre", m.Genre);
            OptInt(w, "year", m.Year);
            OptDouble(w, "lat", m.Latitude);
            OptDouble(w, "lon", m.Longitude);
            OptDouble(w, "alt", m.AltitudeM);
            w.WriteEndObject();
        }

        OptString(w, "content", i.ContentText);
        Ids(w, "aka", i.Aliases);
        if (i.Base is { } b)
        {
            w.WriteStartObject("base");
            w.WriteString("o", b.Origin.ToString("D"));
            w.WriteNumber("s", b.Sequence);
            if (b.Seen.Count > 0)
            {
                w.WriteStartObject("seen");
                foreach (var (device, seq) in b.Seen.OrderBy(kv => kv.Key.ToString("D"), StringComparer.Ordinal))
                {
                    w.WriteNumber(device.ToString("D"), seq);
                }

                w.WriteEndObject();
            }

            OptString(w, "name", b.NameHash);
            OptString(w, "desc", b.DescriptionHash);
            if (b.Favorite is { } f)
            {
                w.WriteBoolean("fav", f);
            }

            if (b.Tags is not null)
            {
                IdsAlways(w, "tags", b.Tags);
            }

            if (b.Collections is not null)
            {
                IdsAlways(w, "cols", b.Collections);
            }

            w.WriteEndObject();
        }
    }

    /// <summary>Null for a record kind this build does not know, when the package is a newer minor version.</summary>
    public static PortableRecord? ReadRecord(ReadOnlySpan<byte> line, long number, bool newerMinor)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line.ToArray(), DocumentOptions);
        }
        catch (JsonException ex)
        {
            throw new PortablePackageException(PackageProblem.Corrupt, $"Record {number} is not valid JSON.", ex);
        }

        using (document)
        {
            var r = document.RootElement;
            if (r.ValueKind != JsonValueKind.Object)
            {
                throw new PortablePackageException(PackageProblem.InvalidField, $"Record {number} is not an object.");
            }

            try
            {
                var type = Str(r, "t", 16, required: true);
                switch (type)
                {
                    case "tag":
                        return new PortableTag(Id(r, "id", required: true)!.Value, Domain.Organization.Tag.NormalizeName(Str(r, "name", Domain.Organization.Tag.MaxNameLength, required: true)!),
                            Domain.Organization.Tag.NormalizeColor(Str(r, "color", 7)))
                        { BaseHash = Hash(r, "base") };
                    case "col":
                    {
                        var smart = Bool(r, "smart", required: true)!.Value;
                        var filter = Str(r, "filter", 65_536);
                        if (smart != (filter is not null))
                        {
                            throw new PortablePackageException(PackageProblem.InvalidField, "a smart collection needs a filter and a manual collection has none");
                        }

                        return new PortableCollection(Id(r, "id", required: true)!.Value, Id(r, "parent"),
                            Domain.Organization.LibraryCollection.NormalizeName(Str(r, "name", Domain.Organization.LibraryCollection.MaxNameLength, required: true)!),
                            NullIfBlank(Str(r, "desc", PortableFormat.MaxTextLength)), smart, filter)
                        { BaseHash = Hash(r, "base") };
                    }

                    case "src":
                        return new PortableSource(Id(r, "id", required: true)!.Value,
                            Domain.Search.UntrustedText.RequireSafeName(Str(r, "name", 260, required: true)!.Trim(), "folder name", "name"),
                            Str(r, "root", 32_767));
                    case "item":
                        return ReadItem(r);
                    case "tomb":
                    {
                        var kind = Str(r, "kind", 8, required: true) switch
                        {
                            "item" => TombstoneKind.Item,
                            "tag" => TombstoneKind.Tag,
                            "col" => TombstoneKind.Collection,
                            _ => throw new PortablePackageException(PackageProblem.InvalidField, "unknown tombstone kind"),
                        };
                        return new PortableTombstone(Id(r, "id", required: true)!.Value, kind, Long(r, "deleted", required: true)!.Value, Hash(r, "hash"));
                    }

                    default:
                        if (newerMinor)
                        {
                            return null;
                        }

                        throw new PortablePackageException(PackageProblem.InvalidField, $"unknown record type '{type}'");
                }
            }
            catch (PortablePackageException ex) when (!ex.Message.StartsWith("Record ", StringComparison.Ordinal))
            {
                throw new PortablePackageException(ex.Problem, $"Record {number}: {ex.Message}", ex);
            }
            catch (ArgumentException ex)
            {
                throw new PortablePackageException(PackageProblem.InvalidField, $"Record {number}: {ex.Message}", ex);
            }
        }
    }

    private static PortableItem ReadItem(JsonElement r)
    {
        var name = Str(r, "name", 1024, required: true)!.Trim();
        if (name.Length == 0)
        {
            throw new PortablePackageException(PackageProblem.InvalidField, "an item name is empty");
        }

        var locations = new List<PortableLocation>();
        if (r.TryGetProperty("loc", out var loc))
        {
            foreach (var l in Array(loc, "loc"))
            {
                var rel = Str(l, "rel", 32_767, required: true)!;
                if (!IsSafeRelative(rel))
                {
                    throw new PortablePackageException(PackageProblem.InvalidField, "a folder-relative path is not a plain relative path");
                }

                locations.Add(new PortableLocation(Id(l, "src", required: true)!.Value, rel,
                    Range(Long(l, "size", required: true)!.Value, 0, long.MaxValue, "size"), Long(l, "write")));
            }
        }

        PortableMedia? media = null;
        if (r.TryGetProperty("media", out var m))
        {
            if (m.ValueKind != JsonValueKind.Object)
            {
                throw new PortablePackageException(PackageProblem.InvalidField, "media is not an object");
            }

            media = new PortableMedia
            {
                Category = Int(m, "category") is { } cat ? (int)Range(cat, 1, 3, "category") : null,
                Format = Str(m, "format", 100),
                Width = Positive(Int(m, "width"), "width"),
                Height = Positive(Int(m, "height"), "height"),
                DurationMs = Long(m, "durationMs") is { } d ? Range(d, 0, long.MaxValue, "durationMs") : null,
                TakenLocalMs = Long(m, "takenLocal"),
                TakenOffsetMinutes = Int(m, "takenOffset") is { } o ? (int)Range(o, -1080, 1080, "takenOffset") : null,
                CameraMake = Str(m, "cameraMake", 1000),
                CameraModel = Str(m, "cameraModel", 1000),
                Lens = Str(m, "lens", 1000),
                Title = Str(m, "title", 1000),
                Artist = Str(m, "artist", 1000),
                Album = Str(m, "album", 1000),
                Genre = Str(m, "genre", 1000),
                Year = Int(m, "year") is { } y ? (int)Range(y, 1, 9999, "year") : null,
                Latitude = Dbl(m, "lat") is { } lat ? RangeD(lat, -90, 90, "lat") : null,
                Longitude = Dbl(m, "lon") is { } lon ? RangeD(lon, -180, 180, "lon") : null,
                AltitudeM = Dbl(m, "alt"),
            };
            if ((media.Latitude is null) != (media.Longitude is null))
            {
                throw new PortablePackageException(PackageProblem.InvalidField, "a location needs both latitude and longitude");
            }
        }

        PortableItemBase? itemBase = null;
        if (r.TryGetProperty("base", out var b))
        {
            if (b.ValueKind != JsonValueKind.Object)
            {
                throw new PortablePackageException(PackageProblem.InvalidField, "base is not an object");
            }

            itemBase = new PortableItemBase
            {
                Origin = Id(b, "o", required: true)!.Value,
                Sequence = Long(b, "s") ?? 0,
                Seen = SeenMap(b),
                NameHash = Hash(b, "name"),
                DescriptionHash = Hash(b, "desc"),
                Favorite = Bool(b, "fav"),
                Tags = b.TryGetProperty("tags", out _) ? IdArray(b, "tags") : null,
                Collections = b.TryGetProperty("cols", out _) ? IdArray(b, "cols") : null,
            };
        }

        var tags = IdArray(r, "tags");
        var cols = IdArray(r, "cols");
        if (tags.Distinct().Count() != tags.Count || cols.Distinct().Count() != cols.Count)
        {
            throw new PortablePackageException(PackageProblem.DuplicateId, "an item lists a tag or collection twice");
        }

        return new PortableItem(Id(r, "id", required: true)!.Value, name)
        {
            Description = NullIfBlank(Str(r, "desc", PortableFormat.MaxTextLength)),
            Favorite = Bool(r, "fav") ?? false,
            SizeBytes = Range(Long(r, "size", required: true)!.Value, 0, long.MaxValue, "size"),
            ContentSha256 = Sha(r, "sha256"),
            AddedUtcMs = Long(r, "added", required: true)!.Value,
            Tags = tags,
            Collections = cols,
            Locations = locations,
            Media = media,
            ContentText = Str(r, "content", PortableFormat.MaxContentTextLength),
            Aliases = IdArray(r, "aka"),
            Base = itemBase,
        };
    }

    private static Dictionary<Guid, long> SeenMap(JsonElement parent)
    {
        var map = new Dictionary<Guid, long>();
        if (!parent.TryGetProperty("seen", out var seen))
        {
            return map;
        }

        if (seen.ValueKind != JsonValueKind.Object)
        {
            throw new PortablePackageException(PackageProblem.InvalidField, "'seen' is not an object");
        }

        foreach (var p in seen.EnumerateObject())
        {
            if (map.Count >= 1000 || !Guid.TryParseExact(p.Name, "D", out var device) || p.Value.ValueKind != JsonValueKind.Number || !p.Value.TryGetInt64(out var seq) || seq < 0)
            {
                throw new PortablePackageException(PackageProblem.InvalidField, "'seen' contains an invalid entry");
            }

            map[device] = seq;
        }

        return map;
    }

    /// <summary>A relative path below a folder: no root, drive, "..", "." or empty component, no stream or device syntax.</summary>
    internal static bool IsSafeRelative(string relative)
    {
        if (string.IsNullOrEmpty(relative) || relative.Contains('/') || relative.Contains(':') || relative[0] == '\\')
        {
            return false;
        }

        foreach (var part in relative.Split('\\'))
        {
            if (part.Length == 0 || part is "." or ".." || !Security.PathPolicy.IsSafeName(part))
            {
                return false;
            }
        }

        return true;
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static int? Positive(int? value, string name) => value is { } v ? (int)Range(v, 1, int.MaxValue, name) : null;

    private static void OptString(Utf8JsonWriter w, string name, string? value)
    {
        if (value is not null)
        {
            w.WriteString(name, value);
        }
    }

    private static void OptInt(Utf8JsonWriter w, string name, int? value)
    {
        if (value is { } v)
        {
            w.WriteNumber(name, v);
        }
    }

    private static void OptLong(Utf8JsonWriter w, string name, long? value)
    {
        if (value is { } v)
        {
            w.WriteNumber(name, v);
        }
    }

    private static void OptDouble(Utf8JsonWriter w, string name, double? value)
    {
        if (value is { } v && double.IsFinite(v))
        {
            w.WriteNumber(name, v);
        }
    }

    private static void Ids(Utf8JsonWriter w, string name, IReadOnlyList<Guid> ids)
    {
        if (ids.Count > 0)
        {
            IdsAlways(w, name, ids);
        }
    }

    private static void IdsAlways(Utf8JsonWriter w, string name, IReadOnlyList<Guid> ids)
    {
        w.WriteStartArray(name);
        foreach (var id in ids)
        {
            w.WriteStringValue(id.ToString("D"));
        }

        w.WriteEndArray();
    }

    private static JsonElement Obj(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Object)
        {
            throw new PortablePackageException(PackageProblem.MissingField, $"'{name}' is missing or not an object");
        }

        return value;
    }

    private static JsonElement.ArrayEnumerator Array(JsonElement value, string name)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > PortableFormat.MaxListLength)
        {
            throw new PortablePackageException(PackageProblem.InvalidField, $"'{name}' is not a list of at most {PortableFormat.MaxListLength} entries");
        }

        return value.EnumerateArray();
    }

    private static List<Guid> IdArray(JsonElement parent, string name)
    {
        var list = new List<Guid>();
        if (!parent.TryGetProperty(name, out var value))
        {
            return list;
        }

        foreach (var entry in Array(value, name))
        {
            if (entry.ValueKind != JsonValueKind.String || !Guid.TryParseExact(entry.GetString(), "D", out var id))
            {
                throw new PortablePackageException(PackageProblem.InvalidField, $"'{name}' contains a value that is not an id");
            }

            list.Add(id);
        }

        return list;
    }

    private static List<string> StrArray(JsonElement parent, string name)
    {
        var list = new List<string>();
        if (!parent.TryGetProperty(name, out var value))
        {
            return list;
        }

        foreach (var entry in Array(value, name))
        {
            if (entry.ValueKind != JsonValueKind.String)
            {
                throw new PortablePackageException(PackageProblem.InvalidField, $"'{name}' contains a value that is not text");
            }

            list.Add(entry.GetString()!);
        }

        return list;
    }

    private static string? Str(JsonElement parent, string name, int maxLength, bool required = false)
    {
        if (!parent.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return required ? throw new PortablePackageException(PackageProblem.MissingField, $"'{name}' is missing") : null;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw new PortablePackageException(PackageProblem.InvalidField, $"'{name}' is not text");
        }

        var text = value.GetString()!;
        if (text.Length > maxLength)
        {
            throw new PortablePackageException(PackageProblem.InvalidField, $"'{name}' is longer than {maxLength} characters");
        }

        if (text.Contains('\0'))
        {
            throw new PortablePackageException(PackageProblem.InvalidField, $"'{name}' contains a NUL character");
        }

        return text;
    }

    private static Guid? Id(JsonElement parent, string name, bool required = false)
    {
        var text = Str(parent, name, 36, required);
        if (text is null)
        {
            return null;
        }

        return Guid.TryParseExact(text, "D", out var id) && id != Guid.Empty
            ? id
            : throw new PortablePackageException(PackageProblem.InvalidField, $"'{name}' is not a valid id");
    }

    private static string? Hash(JsonElement parent, string name)
    {
        var text = Str(parent, name, 32);
        if (text is null)
        {
            return null;
        }

        return text == SyncHash.Null || (text.Length == 32 && text.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
            ? text
            : throw new PortablePackageException(PackageProblem.InvalidField, $"'{name}' is not a valid value hash");
    }

    private static string? Sha(JsonElement parent, string name, bool required = false)
    {
        var text = Str(parent, name, 64, required);
        return text is null || SyncHash.IsSha256Hex(text)
            ? text
            : throw new PortablePackageException(PackageProblem.InvalidField, $"'{name}' is not a SHA-256 value");
    }

    private static long? Long(JsonElement parent, string name, bool required = false)
    {
        if (!parent.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return required ? throw new PortablePackageException(PackageProblem.MissingField, $"'{name}' is missing") : null;
        }

        return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)
            ? number
            : throw new PortablePackageException(PackageProblem.InvalidField, $"'{name}' is not a whole number");
    }

    private static int? Int(JsonElement parent, string name, bool required = false)
    {
        var value = Long(parent, name, required);
        return value is null ? null : value is >= int.MinValue and <= int.MaxValue
            ? (int)value.Value
            : throw new PortablePackageException(PackageProblem.InvalidField, $"'{name}' is out of range");
    }

    private static double? Dbl(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number)
            ? number
            : throw new PortablePackageException(PackageProblem.InvalidField, $"'{name}' is not a number");
    }

    private static bool? Bool(JsonElement parent, string name, bool required = false)
    {
        if (!parent.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return required ? throw new PortablePackageException(PackageProblem.MissingField, $"'{name}' is missing") : null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new PortablePackageException(PackageProblem.InvalidField, $"'{name}' is not true or false"),
        };
    }

    private static long Range(long value, long min, long max, string name) =>
        value >= min && value <= max ? value : throw new PortablePackageException(PackageProblem.InvalidField, $"'{name}' is out of range");

    private static double RangeD(double value, double min, double max, string name) =>
        value >= min && value <= max ? value : throw new PortablePackageException(PackageProblem.InvalidField, $"'{name}' is out of range");

    internal static string Format(long value) => value.ToString(CultureInfo.InvariantCulture);
}
