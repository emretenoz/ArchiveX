namespace ArchiveX.Application.Sync;

/// <summary>Version domains and limits of the portable metadata format (docs/PORTABLE_FORMAT.md, ADR-120).</summary>
public static class PortableFormat
{
    public const string FormatName = "archivex-metadata";

    /// <summary>The version this build writes.</summary>
    public const int CurrentVersion = 1;

    /// <summary>The newest <c>minReaderVersion</c> this build can read.</summary>
    public const int ReaderVersion = 1;

    public const string FileExtension = ".axmeta";
    public const string ManifestEntry = "manifest.json";
    public const string RecordsEntry = "records.jsonl";

    public const int MaxManifestBytes = 1024 * 1024;
    public const int MaxRecordBytes = 4 * 1024 * 1024;
    public const long MaxRecordsBytes = 32L * 1024 * 1024 * 1024;
    public const long MaxRecords = 50_000_000;
    public const int MaxDefinitions = 500_000;
    public const int MaxListLength = 10_000;
    public const int MaxTextLength = 10_000;
    public const int MaxContentTextLength = 1024 * 1024;
    public const int MaxDepth = 16;
}

/// <summary>What a package carries. Names are always present; everything else is a choice made at export (privacy, ADR-122).</summary>
[Flags]
public enum PortableCategories
{
    None = 0,
    Descriptions = 1,
    Favorites = 2,
    Tags = 4,
    Collections = 8,
    SmartCollections = 16,
    Locations = 32,
    FolderPaths = 64,
    Media = 128,
    MediaLocation = 256,
    ContentText = 512,
    Tombstones = 1024,

    /// <summary>The default selection: organization, no paths beyond folder-relative ones, no media facts, no extracted text.</summary>
    Default = Descriptions | Favorites | Tags | Collections | SmartCollections | Locations | Tombstones,
}

public static class PortableCategoryNames
{
    private static readonly (PortableCategories Flag, string Name)[] Names =
    [
        (PortableCategories.Descriptions, "descriptions"), (PortableCategories.Favorites, "favorites"), (PortableCategories.Tags, "tags"),
        (PortableCategories.Collections, "collections"), (PortableCategories.SmartCollections, "smartCollections"),
        (PortableCategories.Locations, "locations"), (PortableCategories.FolderPaths, "folderPaths"), (PortableCategories.Media, "media"),
        (PortableCategories.MediaLocation, "mediaLocation"), (PortableCategories.ContentText, "contentText"),
        (PortableCategories.Tombstones, "tombstones"),
    ];

    public static IEnumerable<string> ToNames(PortableCategories categories) =>
        Names.Where(n => categories.HasFlag(n.Flag)).Select(n => n.Name);

    /// <summary>Unknown names (from a newer minor version) are ignored.</summary>
    public static PortableCategories FromNames(IEnumerable<string> names)
    {
        var result = PortableCategories.None;
        foreach (var name in names)
        {
            foreach (var (flag, n) in Names)
            {
                if (string.Equals(n, name, StringComparison.Ordinal))
                {
                    result |= flag;
                }
            }
        }

        return result;
    }
}

public abstract record PortableRecord(Guid Id)
{
    /// <summary>Order of record kinds in a package (definitions before the items that refer to them).</summary>
    public abstract int Rank { get; }
}

public sealed record PortableTag(Guid Id, string Name, string? Color) : PortableRecord(Id)
{
    public override int Rank => 0;

    /// <summary>The exporter's sync base for this tag (hash), when it has one.</summary>
    public string? BaseHash { get; init; }

    public string Hash => SyncHash.Tag(Name, Color);
}

[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "Collection is the domain term.")]
public sealed record PortableCollection(Guid Id, Guid? ParentId, string Name, string? Description, bool IsSmart, string? Filter) : PortableRecord(Id)
{
    public override int Rank => 1;

    public string? BaseHash { get; init; }

    public string Hash => SyncHash.Collection(ParentId, Name, Description, IsSmart, Filter);
}

/// <summary>A folder registered on the exporting device. <see cref="RootPath"/> only when folder paths were chosen for export.</summary>
public sealed record PortableSource(Guid Id, string Name, string? RootPath) : PortableRecord(Id)
{
    public override int Rank => 2;
}

/// <summary>Where the exporting device keeps the file: a registered folder and a path relative to it (never an absolute path).</summary>
public sealed record PortableLocation(Guid SourceId, string RelativePath, long SizeBytes, long? LastWriteUtcMs);

/// <summary>A subset of Phase 13 media facts (derived data; GPS only with <see cref="PortableCategories.MediaLocation"/>).</summary>
public sealed record PortableMedia
{
    public int? Category { get; init; }

    public string? Format { get; init; }

    public int? Width { get; init; }

    public int? Height { get; init; }

    public long? DurationMs { get; init; }

    public long? TakenLocalMs { get; init; }

    public int? TakenOffsetMinutes { get; init; }

    public string? CameraMake { get; init; }

    public string? CameraModel { get; init; }

    public string? Lens { get; init; }

    public string? Title { get; init; }

    public string? Artist { get; init; }

    public string? Album { get; init; }

    public string? Genre { get; init; }

    public int? Year { get; init; }

    public double? Latitude { get; init; }

    public double? Longitude { get; init; }

    public double? AltitudeM { get; init; }
}

/// <summary>The exporter's sync base for an item, per field (ADR-121). <see cref="Origin"/>: the device that base came from.</summary>
public sealed record PortableItemBase
{
    public Guid Origin { get; init; }

    /// <summary>Package sequence of the origin that set this base.</summary>
    public long Sequence { get; init; }

    /// <summary>The exporter's "seen" map for the item (device → newest sequence incorporated).</summary>
    public IReadOnlyDictionary<Guid, long> Seen { get; init; } = new Dictionary<Guid, long>();

    public string? NameHash { get; init; }

    public string? DescriptionHash { get; init; }

    public bool? Favorite { get; init; }

    public IReadOnlyList<Guid>? Tags { get; init; }

    public IReadOnlyList<Guid>? Collections { get; init; }
}

public sealed record PortableItem(Guid Id, string Name) : PortableRecord(Id)
{
    public override int Rank => 3;

    public string? Description { get; init; }

    public bool Favorite { get; init; }

    public long SizeBytes { get; init; }

    /// <summary>SHA-256 of the content, when the exporting catalog knows it (managed copies, hashed referenced files).</summary>
    public string? ContentSha256 { get; init; }

    public long AddedUtcMs { get; init; }

    public IReadOnlyList<Guid> Tags { get; init; } = [];

    public IReadOnlyList<Guid> Collections { get; init; } = [];

    public IReadOnlyList<PortableLocation> Locations { get; init; } = [];

    public PortableMedia? Media { get; init; }

    public string? ContentText { get; init; }

    /// <summary>Ids other devices use for this item (matches recorded by earlier imports).</summary>
    public IReadOnlyList<Guid> Aliases { get; init; } = [];

    public PortableItemBase? Base { get; init; }
}

public enum TombstoneKind
{
    Item = 0,
    Tag = 1,
    Collection = 2,
}

/// <summary>A permanent deletion on the exporting device. <see cref="ValueHash"/>: hash of the deleted tag/collection definition.</summary>
public sealed record PortableTombstone(Guid Id, TombstoneKind Kind, long DeletedUtcMs, string? ValueHash) : PortableRecord(Id)
{
    public override int Rank => 4;
}

public sealed record PortableCounts(long Tags, long Collections, long Sources, long Items, long Tombstones)
{
    public long Total => Tags + Collections + Sources + Items + Tombstones;
}

public sealed record PortableManifest
{
    public required Guid PackageId { get; init; }

    public int FormatVersion { get; init; } = PortableFormat.CurrentVersion;

    public int MinReaderVersion { get; init; } = PortableFormat.ReaderVersion;

    public required DateTimeOffset CreatedUtc { get; init; }

    public required Guid OriginDeviceId { get; init; }

    public required string OriginLabel { get; init; }

    public required long Sequence { get; init; }

    public int CatalogSchema { get; init; }

    public string? AppVersion { get; init; }

    /// <summary>True when the export was limited by a filter, a selection or exclusions (absence is then not deletion).</summary>
    public bool Partial { get; init; }

    public PortableCategories Categories { get; init; }

    public required PortableCounts Counts { get; init; }

    public required string RecordsSha256 { get; init; }

    public required long RecordsBytes { get; init; }

    public required long RecordLines { get; init; }
}

public enum PackageProblem
{
    NotAPackage = 0,
    Corrupt = 1,
    Truncated = 2,
    UnsupportedVersion = 3,
    IntegrityMismatch = 4,
    MissingField = 5,
    InvalidField = 6,
    DuplicateId = 7,
    InvalidReference = 8,
    TooLarge = 9,
    OwnPackage = 10,
    WrongOrder = 11,
}

/// <summary>A package that is refused before anything in the catalog changes.</summary>
public sealed class PortablePackageException : Exception
{
    public PortablePackageException(PackageProblem problem, string message)
        : base(message) => Problem = problem;

    public PortablePackageException(PackageProblem problem, string message, Exception inner)
        : base(message, inner) => Problem = problem;

    public PortablePackageException()
    {
    }

    public PortablePackageException(string message)
        : base(message)
    {
    }

    public PortablePackageException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public PackageProblem Problem { get; }
}
