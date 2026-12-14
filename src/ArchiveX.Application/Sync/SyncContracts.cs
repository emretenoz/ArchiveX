using ArchiveX.Application.Catalog;

namespace ArchiveX.Application.Sync;

/// <summary>What to export (ADR-122). Selection uses the Phase 12 query model; exclusions are applied on top and shown in the preview.</summary>
public sealed record ExportRequest
{
    /// <summary>Filter part of a library query (paging ignored, trash excluded); null = the whole catalog.</summary>
    public ItemQuery? Filter { get; init; }

    /// <summary>Explicitly selected items (combined with <see cref="Filter"/> by AND when both are set).</summary>
    public IReadOnlyCollection<Guid>? ItemIds { get; init; }

    public PortableCategories Categories { get; init; } = PortableCategories.Default;

    public IReadOnlyCollection<Guid> ExcludeSources { get; init; } = [];

    /// <summary>Lower-case extensions without the dot ("tmp", "iso").</summary>
    public IReadOnlyCollection<string> ExcludeExtensions { get; init; } = [];

    /// <summary>Collections (and their sub-collections) whose members, definitions and memberships are left out.</summary>
    public IReadOnlyCollection<Guid> ExcludeCollections { get; init; } = [];

    public bool ExcludeUnavailable { get; init; }

    /// <summary>
    /// RA-03: the device this export is for. Its values then become an agreement with that device only (SyncPeerExportLedger): a reply
    /// from it may take values without a conflict where this catalog still holds what it sent. Null: the file may reach any device, and
    /// a reply asks (a conflict) until the package is sent to a paired device over the LAN.
    /// </summary>
    public Guid? Recipient { get; init; }

    public bool IsPartial => Filter is not null || ItemIds is not null || ExcludeSources.Count > 0 || ExcludeExtensions.Count > 0
        || ExcludeCollections.Count > 0 || ExcludeUnavailable;
}

public sealed record ExportPreview(
    long Items,
    long Tags,
    long Collections,
    long Sources,
    long Tombstones,
    long ExcludedItems,
    long ItemsWithContentText,
    long ItemsWithMediaLocation,
    PortableCategories Categories,
    bool Partial,
    IReadOnlyList<string> Notes);

public sealed record ExportResult(string Path, PortableManifest Manifest, long FileBytes, TimeSpan Duration);

/// <summary>One selected item as the export reads it, with the ids it depends on.</summary>
public sealed record ExportItemRef(Guid Id, IReadOnlyList<Guid> Tags, IReadOnlyList<Guid> Collections, IReadOnlyList<Guid> Sources);

/// <summary>An item as it is in this catalog, for comparison with an incoming record.</summary>
public sealed record LocalItem
{
    public required Guid Id { get; init; }

    public required string Name { get; init; }

    public string? Description { get; init; }

    public bool Favorite { get; init; }

    public bool Trashed { get; init; }

    public bool HasLocations { get; init; }

    public long SizeBytes { get; init; }

    public IReadOnlySet<Guid> Tags { get; init; } = new HashSet<Guid>();

    /// <summary>Manual collections only.</summary>
    public IReadOnlySet<Guid> Collections { get; init; } = new HashSet<Guid>();

    public LocalItemBase? Base { get; init; }

    /// <summary>
    /// CHECK2-007 / RA-03: what this catalog exported for the item to the device whose package is being read (SyncPeerExportLedger),
    /// or null. Never an export delivered to another device.
    /// </summary>
    public ExportedValues? Exported { get; init; }

    /// <summary>
    /// RA-03: for an item without a copy here, the details a package from that device would replace: the folder-relative locations
    /// recorded for that device, the media facts and the extracted text (empty / null when there are none, and for items with a copy).
    /// </summary>
    public IReadOnlyList<PortableLocation> ForeignLocations { get; init; } = [];

    public PortableMedia? Media { get; init; }

    public string? ContentText { get; init; }
}

/// <summary>
/// Check #2 (CHECK2-007): the values of one item in the last completed export of this catalog. A field that was not part of that export
/// is null. Hashes are <see cref="SyncHash.Text"/> values, as in the bases.
/// </summary>
public sealed record ExportedValues(string? NameHash, string? DescriptionHash, bool? Favorite, IReadOnlySet<Guid>? Tags, IReadOnlySet<Guid>? Collections);

/// <summary>
/// The stored sync base of an item. Read for an import, it is the base agreed with the package's device (SyncPeerItemState, RA-03), so
/// <see cref="Origin"/> is that device; written by an import, it is also the newest agreement with any device (SyncItemState).
/// </summary>
public sealed record LocalItemBase(Guid Origin, long OriginSequence, string? NameHash, string? DescriptionHash, bool? Favorite, IReadOnlySet<Guid>? Tags, IReadOnlySet<Guid>? Collections)
{
    /// <summary>Per device, the newest package sequence whose state of this item this catalog has incorporated.</summary>
    public IReadOnlyDictionary<Guid, long> Seen { get; init; } = new Dictionary<Guid, long>();

    /// <summary>RA-03: hash of the placeholder details last taken from this device (an item without a copy here), or null.</summary>
    public string? DetailsHash { get; init; }
}

public sealed record LocalTag(Guid Id, string Name, string? Color)
{
    public string Hash => SyncHash.Tag(Name, Color);
}

[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "Collection is the domain term.")]
public sealed record LocalCollection(Guid Id, Guid? ParentId, string Name, string? Description, bool IsSmart, string? Filter, bool HasMembers, bool HasChildren)
{
    public string Hash => SyncHash.Collection(ParentId, Name, Description, IsSmart, Filter);
}

public sealed record LocalObjectBase(string Hash, Guid Origin, long OriginSequence);

/// <summary>A registered folder of this catalog, offered as a mapping target for a foreign folder.</summary>
public sealed record LocalSourceInfo(Guid Id, string Name, string RootPath, bool IsOnline);

public enum IdMapKind
{
    Tag = 1,
    Collection = 2,
    Item = 3,
}

/// <summary>Everything the import planner needs from the catalog in one read (definitions are bounded, items are read in batches).</summary>
public sealed record LocalDefinitions(
    IReadOnlyDictionary<Guid, LocalTag> Tags,
    IReadOnlyDictionary<string, Guid> TagsByNameKey,
    IReadOnlyDictionary<Guid, LocalCollection> Collections,
    IReadOnlyDictionary<string, LocalObjectBase> ObjectBases,
    IReadOnlyDictionary<string, string?> Tombstones,
    IReadOnlyDictionary<Guid, Guid> TagIdMap,
    IReadOnlyDictionary<Guid, Guid> SourceMap)
{
    /// <summary>SR-05: this library stores media coordinates (Phase 13 setting); otherwise Apply drops them and the review does not show them.</summary>
    public bool StoresMediaLocation { get; init; }
}

/// <summary>Candidate local ids for incoming items (by id, recorded map, aliases, mapped folder path, content hash).</summary>
public sealed record ItemMatchQuery(Guid IncomingId, IReadOnlyList<Guid> Aliases, IReadOnlyList<(Guid LocalSourceId, string RelativePath, long Size)> Paths, string? ContentSha256);

public enum ItemMatchKind
{
    None = 0,
    SameId = 1,
    RecordedMatch = 2,
    Alias = 3,
    MappedLocation = 4,
    ContentHash = 5,
}

public sealed record ItemMatch(Guid IncomingId, Guid? LocalId, ItemMatchKind Kind, bool DeletedHere);

/// <summary>The catalog side of portability (SQLite in Infrastructure). Reads are bounded pages; writes are batches in one transaction each.</summary>
public interface ISyncCatalog
{
    // ------------------------------------------------------------------ export
    Task<long> CountExportItemsAsync(ExportRequest request, CancellationToken cancellationToken);

    /// <summary>Ids (ascending) of the selected items after <paramref name="afterId"/>, with the definitions they refer to.</summary>
    Task<IReadOnlyList<ExportItemRef>> ReadExportRefsAsync(ExportRequest request, Guid? afterId, int limit, CancellationToken cancellationToken);

    /// <summary>Writes the ids of the whole selection (ascending, 16 bytes big-endian each) to <paramref name="output"/> in one statement.</summary>
    Task<long> WriteSelectionAsync(ExportRequest request, Stream output, CancellationToken cancellationToken);

    Task<IReadOnlyList<ExportItemRef>> ReadRefsAsync(IReadOnlyList<Guid> ids, CancellationToken cancellationToken);

    Task<IReadOnlyList<PortableTag>> ReadTagsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>Collections in parent-before-child order, including the ancestors of the requested ones.</summary>
    Task<IReadOnlyList<PortableCollection>> ReadCollectionsAsync(IReadOnlyCollection<Guid> ids, bool includeFilters, CancellationToken cancellationToken);

    /// <summary>All smart collections (saved searches) and the tag/collection ids their filters refer to.</summary>
    Task<IReadOnlyList<(Guid Id, IReadOnlyList<Guid> References)>> ReadSmartCollectionRefsAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<PortableSource>> ReadSourcesAsync(IReadOnlyCollection<Guid> ids, bool includeRootPaths, CancellationToken cancellationToken);

    /// <summary>CHECK2-007: records, in a staging area, the values of items written to the export <paramref name="exportId"/>.</summary>
    Task StageExportedAsync(Guid exportId, IReadOnlyList<(Guid ItemId, ExportedValues Values)> items, CancellationToken cancellationToken);

    /// <summary>
    /// CHECK2-007: the export is complete (file in place): its staged values become the ledger, in one transaction. RA-03: with a
    /// <paramref name="recipient"/>, they are also bound to that device in the same transaction.
    /// </summary>
    Task CommitExportedAsync(Guid exportId, Guid packageId, Guid? recipient, CancellationToken cancellationToken);

    /// <summary>
    /// RA-03: the package <paramref name="packageId"/> was delivered to <paramref name="peer"/> (sent over the LAN to that paired device):
    /// the ledger values that export recorded (fields of its <paramref name="categories"/> only), where no later export replaced them, become an agreement with that device. Returns the
    /// number of items bound.
    /// </summary>
    Task<long> BindExportToPeerAsync(Guid packageId, Guid peer, PortableCategories categories, CancellationToken cancellationToken);

    /// <summary>CHECK2-007: the export failed: its staged values are dropped; staging older than a day is dropped too (crash leftovers).</summary>
    Task DiscardExportedAsync(Guid exportId, CancellationToken cancellationToken);

    Task<IReadOnlyList<PortableItem>> ReadItemsAsync(IReadOnlyList<Guid> ids, PortableCategories categories, IReadOnlySet<Guid> collectionUniverse, IReadOnlySet<Guid> excludedSources, CancellationToken cancellationToken);

    Task<IReadOnlyList<PortableTombstone>> ReadTombstonesAsync(bool includeItems, CancellationToken cancellationToken);

    /// <summary>Items with extracted text / stored GPS among the selection (privacy notes in the preview).</summary>
    Task<(long ContentText, long MediaLocation)> CountSensitiveAsync(ExportRequest request, CancellationToken cancellationToken);

    // ------------------------------------------------------------------ import: reads
    /// <summary>Definitions, with the tag/collection bases agreed with <paramref name="origin"/> (RA-03).</summary>
    Task<LocalDefinitions> ReadDefinitionsAsync(Guid origin, CancellationToken cancellationToken);

    Task<IReadOnlyList<ItemMatch>> MatchItemsAsync(IReadOnlyList<ItemMatchQuery> queries, bool matchByContent, CancellationToken cancellationToken);

    /// <summary>Items as they are here, with the base agreed with <paramref name="peer"/> and the export delivered to it (RA-03).</summary>
    Task<IReadOnlyDictionary<Guid, LocalItem>> ReadLocalItemsAsync(IReadOnlyCollection<Guid> ids, Guid peer, CancellationToken cancellationToken);

    Task<IReadOnlyList<LocalSourceInfo>> ListLocalSourcesAsync(CancellationToken cancellationToken);

    /// <summary>Maps tag/collection ids of an incoming smart filter to local ids and validates it; null when it cannot be used here.</summary>
    string? NormalizeIncomingFilter(string filter, IReadOnlyDictionary<Guid, Guid> idMap);

    // ------------------------------------------------------------------ import: records of the import itself
    Task CreateImportAsync(ImportRecord record, CancellationToken cancellationToken);

    Task UpdateImportAsync(Guid importId, ImportState state, string? summaryJson, long? cursor, long? conflicts, long? unresolved, string? errorMessage, CancellationToken cancellationToken);

    Task<ImportRecord?> GetImportAsync(Guid importId, CancellationToken cancellationToken);

    Task<IReadOnlyList<ImportRecord>> ListImportsAsync(int limit, CancellationToken cancellationToken);

    Task UpdateImportOptionsAsync(Guid importId, string optionsJson, CancellationToken cancellationToken);

    Task ClearConflictsAsync(Guid importId, CancellationToken cancellationToken);

    /// <summary>
    /// CHECK2-007 (schema 15): a new analysis starts. Its conflicts and reviewed changes are cleared and the review revision grows, in
    /// one transaction; returns the new revision.
    /// </summary>
    Task<long> StartAnalysisAsync(Guid importId, CancellationToken cancellationToken);

    /// <summary>CHECK2-007: records the changes an analysis found (each record and field at most once per import).</summary>
    Task SaveChangesAsync(Guid importId, IReadOnlyList<SyncChange> changes, CancellationToken cancellationToken);

    /// <summary>CHECK2-007: a page of the reviewed changes, optionally of one field, in analysis order.</summary>
    Task<IReadOnlyList<SyncChange>> ReadChangesAsync(Guid importId, ConflictField? field, long afterSeq, int limit, CancellationToken cancellationToken);

    /// <summary>CHECK2-007: number of reviewed changes per field.</summary>
    Task<IReadOnlyDictionary<ConflictField, long>> CountChangesAsync(Guid importId, CancellationToken cancellationToken);

    /// <summary>RA-03: the review page has shown these changes (only shown changes are applied by a reviewed apply).</summary>
    Task MarkChangesShownAsync(Guid importId, IReadOnlyCollection<long> seqs, CancellationToken cancellationToken);

    /// <summary>RA-03: number of changes of the import the review page has shown.</summary>
    Task<long> CountShownChangesAsync(Guid importId, CancellationToken cancellationToken);

    /// <summary>CHECK2-007: the reviewed changes of the given record keys (apply checks each planned change against them).</summary>
    Task<IReadOnlyDictionary<(string RecordKey, ConflictField Field), SyncChange>> ReadChangesForAsync(Guid importId, IReadOnlyCollection<string> recordKeys, CancellationToken cancellationToken);

    Task SaveConflictsAsync(Guid importId, IReadOnlyList<SyncConflict> conflicts, CancellationToken cancellationToken);

    Task<IReadOnlyList<SyncConflict>> ReadConflictsAsync(Guid importId, ConflictKind? kind, long afterSeq, int limit, CancellationToken cancellationToken);

    Task<IReadOnlyDictionary<ConflictKind, (long Total, long Unresolved)>> CountConflictsAsync(Guid importId, CancellationToken cancellationToken);

    /// <summary>Resolution for every conflict of one import and record keys (all, or one kind, or the given sequence numbers).</summary>
    Task<long> SetResolutionAsync(Guid importId, ConflictResolution resolution, ConflictKind? kind, IReadOnlyCollection<long>? seqs, bool onlyUnresolved, CancellationToken cancellationToken);

    Task<IReadOnlyDictionary<(string RecordKey, ConflictField Field), SyncConflict>> ReadConflictsForAsync(Guid importId, IReadOnlyCollection<string> recordKeys, CancellationToken cancellationToken);

    Task SetSourceMapAsync(Guid origin, Guid foreignSourceId, Guid? localSourceId, CancellationToken cancellationToken);

    // ------------------------------------------------------------------ import: apply
    /// <summary>
    /// Applies one batch and moves the import cursor in the same transaction (a resumed apply never applies a batch twice). RA-03: each
    /// record is written only while it still has the value the batch was planned from (compare-on-old-value inside the transaction);
    /// a record changed in between is left alone, its base does not move, and it is counted. Returns that count.
    /// </summary>
    Task<long> ApplyBatchAsync(Guid importId, ImportBatch batch, long cursor, CancellationToken cancellationToken);

    Task RecordPeerAsync(Guid origin, string label, long sequence, Guid packageId, CancellationToken cancellationToken);

    /// <summary>Metadata-only items imported from other devices (no local copy yet).</summary>
    Task<long> CountPlaceholdersAsync(CancellationToken cancellationToken);
}

public enum ImportState
{
    Review = 0,
    Applying = 1,
    Completed = 2,
    Cancelled = 3,
    Failed = 4,
    Interrupted = 5,
    Discarded = 6,
}

public sealed record ImportRecord
{
    public required Guid Id { get; init; }

    public required Guid PackageId { get; init; }

    /// <summary>ArchiveX's private copy of the package (the user's file may move or change after review).</summary>
    public required string PackagePath { get; init; }

    public required string PackageSha256 { get; init; }

    public required Guid Origin { get; init; }

    public required string OriginLabel { get; init; }

    public required long Sequence { get; init; }

    public ImportState State { get; init; }

    public string? OptionsJson { get; init; }

    public string? SummaryJson { get; init; }

    public long Cursor { get; init; }

    public long Conflicts { get; init; }

    public long Unresolved { get; init; }

    public string? Error { get; init; }

    public required DateTimeOffset CreatedUtc { get; init; }

    public DateTimeOffset? AppliedUtc { get; init; }

    public DateTimeOffset? FinishedUtc { get; init; }

    /// <summary>CHECK2-007 (schema 15): grows with every analysis; a review screen applies only the revision it shows.</summary>
    public long ReviewRevision { get; init; }
}

public enum ConflictField
{
    Name = 0,
    Description = 1,
    Favorite = 2,
    Tags = 3,
    Collections = 4,
    TagDefinition = 5,
    CollectionDefinition = 6,
    Existence = 7,

    /// <summary>
    /// RA-03: the details an item without a copy here takes from the package: folder-relative locations, media facts, extracted text.
    /// </summary>
    Details = 8,
}

public enum ConflictKind
{
    /// <summary>Both devices changed the value since they last agreed.</summary>
    BothChanged = 0,

    /// <summary>The record exists on both devices with different values and no common base is known (first sync).</summary>
    NoCommonBase = 1,

    /// <summary>Deleted on the other device, changed here since the last agreement.</summary>
    DeletedThereChangedHere = 2,

    /// <summary>Deleted here, still present (and changed) on the other device.</summary>
    DeletedHereChangedThere = 3,
}

public enum ConflictResolution
{
    Unresolved = 0,
    KeepLocal = 1,
    AcceptIncoming = 2,

    /// <summary>Sets only: keep the union of both values.</summary>
    Merge = 3,

    /// <summary>Change nothing and ask again on the next import.</summary>
    Skip = 4,
}

public sealed record SyncConflict
{
    public long Seq { get; init; }

    /// <summary>"i:&lt;id&gt;", "t:&lt;id&gt;", "c:&lt;id&gt;" (local id space).</summary>
    public required string RecordKey { get; init; }

    public required ConflictField Field { get; init; }

    public required ConflictKind Kind { get; init; }

    /// <summary>What the record is called (item, tag or collection name) for display.</summary>
    public string? Label { get; init; }

    public string? LocalText { get; init; }

    public string? IncomingText { get; init; }

    /// <summary>Hash of the local value when the conflict was found (a later change makes the decision stale).</summary>
    public string? LocalHash { get; init; }

    public bool CanMerge { get; init; }

    public ConflictResolution Resolution { get; init; }
}

/// <summary>What a reviewed change does to its record (CHECK2-007). Values are stored (SyncImportChanges.kind).</summary>
public enum SyncChangeKind
{
    /// <summary>A field takes the incoming value.</summary>
    Update = 0,

    /// <summary>A set (tags, collection memberships) becomes the element-wise merge of both sides.</summary>
    Merge = 1,

    /// <summary>A record that does not exist here is created (items as metadata-only entries).</summary>
    Create = 2,

    /// <summary>A record deleted on the other device is deleted here (items go to the Trash).</summary>
    Delete = 3,
}

/// <summary>
/// One change an import would make without a conflict, as the review shows it (CHECK2-007): the record, the field, the current and
/// the incoming value. Applying makes this change only while the local value still hashes to <see cref="LocalHash"/> and the planned
/// value to <see cref="IncomingHash"/>; anything else is reported as changed since the review and left alone.
/// </summary>
public sealed record SyncChange
{
    public long Seq { get; init; }

    /// <summary>"i:&lt;id&gt;", "t:&lt;id&gt;", "c:&lt;id&gt;" (local id space; incoming id for records that are created).</summary>
    public required string RecordKey { get; init; }

    public required ConflictField Field { get; init; }

    public required SyncChangeKind Kind { get; init; }

    public string? Label { get; init; }

    public string? LocalText { get; init; }

    public string? IncomingText { get; init; }

    public required string LocalHash { get; init; }

    public required string IncomingHash { get; init; }

    /// <summary>RA-03: the review page has shown this change; a reviewed apply makes only shown changes.</summary>
    public bool Shown { get; init; }
}

/// <summary>User choices for one import.</summary>
public sealed record ImportOptions
{
    /// <summary>Foreign folder id → local registered folder id (only lookups of catalogued paths; nothing is scanned).</summary>
    public IReadOnlyDictionary<Guid, Guid> SourceMap { get; init; } = new Dictionary<Guid, Guid>();

    /// <summary>Create metadata-only entries for incoming items with no local match.</summary>
    public bool CreateUnmatched { get; init; } = true;

    /// <summary>Match by a unique identical SHA-256 content hash.</summary>
    public bool MatchByContent { get; init; } = true;

    /// <summary>Apply deletions made on the other device where nothing changed here (off by default; items go to the Trash).</summary>
    public bool ApplyDeletions { get; init; }
}

/// <summary>Changes of one apply batch (local id space). Each list is applied in order.</summary>
public sealed record ImportBatch
{
    public Guid Origin { get; init; }

    public long Sequence { get; init; }

    /// <summary>
    /// SR-04: the package was received over an authenticated LAN session from <see cref="Origin"/>. Only then are agreements with that
    /// device (SyncPeerItemState, SyncPeerObjectState) written; a package opened from a file never moves them.
    /// </summary>
    public bool PeerAuthenticated { get; init; }

    public List<TagChange> Tags { get; } = [];

    public List<CollectionChange> Collections { get; } = [];

    public List<ItemChange> Items { get; } = [];

    public List<(string RecordKey, string Hash)> ObjectBases { get; } = [];

    public List<(IdMapKind Kind, Guid ForeignId, Guid LocalId)> IdMaps { get; } = [];

    public List<Guid> TagsToDelete { get; } = [];

    public List<Guid> CollectionsToDelete { get; } = [];

    public List<Guid> ItemsToTrash { get; } = [];

    /// <summary>
    /// RA-03: per record key ("t:", "c:", "i:"), the hash of the local value the plan was made from, for tag and collection updates and
    /// deletions and item moves to the Trash (item names). The write compares it inside its transaction and leaves a changed record alone.
    /// </summary>
    public Dictionary<string, string> Expected { get; } = new(StringComparer.Ordinal);

    public bool IsEmpty => Tags.Count == 0 && Collections.Count == 0 && Items.Count == 0 && ObjectBases.Count == 0 && IdMaps.Count == 0
        && TagsToDelete.Count == 0 && CollectionsToDelete.Count == 0 && ItemsToTrash.Count == 0;
}

public sealed record TagChange(Guid LocalId, string Name, string? Color, bool Create);

public sealed record CollectionChange(Guid LocalId, Guid? ParentId, string Name, string? Description, bool IsSmart, string? Filter, bool Create);

/// <summary>An item change. Null fields are unchanged. <see cref="NewBase"/> replaces the stored base.</summary>
public sealed record ItemChange
{
    public required Guid LocalId { get; init; }

    /// <summary>Create a metadata-only item with this id.</summary>
    public PortableItem? CreateFrom { get; init; }

    public string? Name { get; init; }

    public bool DescriptionChanged { get; init; }

    public string? Description { get; init; }

    public bool? Favorite { get; init; }

    /// <summary>The complete new tag set (local ids) when tags change.</summary>
    public IReadOnlySet<Guid>? Tags { get; init; }

    /// <summary>The complete new manual collection set when memberships change.</summary>
    public IReadOnlySet<Guid>? Collections { get; init; }

    /// <summary>Foreign locations of a metadata-only item (replaced for this origin).</summary>
    public IReadOnlyList<PortableLocation>? ForeignLocations { get; init; }

    public PortableMedia? Media { get; init; }

    public string? ContentText { get; init; }

    public LocalItemBase? NewBase { get; init; }

    /// <summary>
    /// RA-03: the item as it was when this change was planned (null for a new item). The write changes the item only while every field
    /// it writes still has this value; otherwise nothing of the change is written (base included) and the item is counted.
    /// </summary>
    public LocalItem? Expected { get; init; }
}
