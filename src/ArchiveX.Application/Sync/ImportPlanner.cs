using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ArchiveX.Application.Sync;

/// <summary>Counts of one analysis or apply (stored as the import's summary). Counts only: no names, paths or values.</summary>
public sealed class ImportCounters
{
    public long TagsNew { get; set; }

    public long TagsUpdated { get; set; }

    public long TagsMatchedByName { get; set; }

    public long TagsSame { get; set; }

    public long CollectionsNew { get; set; }

    public long CollectionsUpdated { get; set; }

    public long CollectionsSame { get; set; }

    public long ItemsMatched { get; set; }

    public long ItemsMatchedByLocation { get; set; }

    public long ItemsMatchedByContent { get; set; }

    public long ItemsCreated { get; set; }

    public long ItemsUpdated { get; set; }

    public long ItemsSame { get; set; }

    public long ItemsStale { get; set; }

    public long ItemsUnmatchedSkipped { get; set; }

    public long FieldsTakenIncoming { get; set; }

    public long FieldsKeptLocal { get; set; }

    public long FieldsMerged { get; set; }

    public long Conflicts { get; set; }

    public long ConflictsApplied { get; set; }

    public long DeletionsOffered { get; set; }

    public long DeletionsApplied { get; set; }

    public long DeletedHereKept { get; set; }

    public long Invalid { get; set; }

    public long ChangedSinceReview { get; set; }

    /// <summary>RA-03: listed changes a reviewed apply left alone because the review page never showed them.</summary>
    public long NotShown { get; set; }

    public long Placeholders { get; set; }

    private static readonly JsonSerializerOptions Options = new() { DefaultIgnoreCondition = JsonIgnoreCondition.Never };

    public string ToJson() => JsonSerializer.Serialize(this, Options);

    public static ImportCounters FromJson(string? json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return new ImportCounters();
        }

        try
        {
            return JsonSerializer.Deserialize<ImportCounters>(json, Options) ?? new ImportCounters();
        }
        catch (JsonException)
        {
            return new ImportCounters();
        }
    }
}

public enum PlanMode
{
    /// <summary>Find changes and conflicts; nothing is written to the catalog.</summary>
    Analyze = 0,

    /// <summary>Apply with the stored resolutions; decisions are re-derived from the current catalog (one code path, ADR-121).</summary>
    Apply = 1,
}

/// <summary>
/// The deterministic import planner (ADR-121): the same package, catalog state and resolutions always give the same changes, in the
/// same order. Analysis and apply run this same code; apply re-derives every decision from the current catalog, so a record changed
/// after the review is reported ("changed since review") and left alone instead of being overwritten with a stale decision.
/// </summary>
public sealed class ImportPlanner
{
    private readonly PortableManifest _manifest;
    private readonly Guid _thisDevice;
    private readonly ImportOptions _options;
    private readonly LocalDefinitions _defs;
    private readonly PlanMode _mode;
    private readonly Dictionary<Guid, Guid> _tagMap = [];
    private readonly HashSet<Guid> _tagUniverse = [];
    private readonly HashSet<Guid> _collectionUniverse = [];
    private readonly Dictionary<Guid, string> _incomingTagNames = [];
    private readonly Dictionary<Guid, string> _collectionNames = [];
    private readonly Dictionary<Guid, Guid?> _parents = [];

    public ImportPlanner(PortableManifest manifest, Guid thisDevice, ImportOptions options, LocalDefinitions definitions, PlanMode mode)
    {
        _manifest = manifest ?? throw new ArgumentNullException(nameof(manifest));
        _thisDevice = thisDevice;
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _defs = definitions ?? throw new ArgumentNullException(nameof(definitions));
        _mode = mode;
        foreach (var c in definitions.Collections.Values)
        {
            _collectionNames[c.Id] = c.Name;
            _parents[c.Id] = c.ParentId;
        }
    }

    public ImportCounters Counters { get; private set; } = new();

    /// <summary>Starts counting again (a resumed apply re-plans the definitions without counting them twice).</summary>
    public void ResetCounters() => Counters = new ImportCounters();

    public List<SyncConflict> NewConflicts { get; } = [];

    /// <summary>Apply mode: the stored conflict (with its resolution) of a record field, or null when the analysis did not find one.</summary>
    public Func<string, ConflictField, SyncConflict?> StoredConflict { get; set; } = (_, _) => null;

    /// <summary>CHECK2-007: analysis — every change this plan would make without a conflict, as the review shows it.</summary>
    public List<SyncChange> NewChanges { get; } = [];

    /// <summary>CHECK2-007: apply mode — the reviewed change of a record field, or null when the review did not show one.</summary>
    public Func<string, ConflictField, SyncChange?> ReviewedChange { get; set; } = (_, _) => null;

    /// <summary>
    /// RA-03: apply mode — a listed change is made only when the review page has shown it (<see cref="SyncChange.Shown"/>). A reviewed
    /// apply (the page) sets this; the internal programmatic apply used by tests and benchmarks does not.
    /// </summary>
    public bool RequireShown { get; set; }

    /// <summary>
    /// SR-04: the package was received over an authenticated LAN session from the device it names (set only by the import of a received
    /// package, never from anything inside the package). Only then are the agreements with that device used and moved: its bases, the
    /// export delivered to it, and the bases the package itself reports. A package opened from a file is unauthenticated whatever
    /// device id it names: every difference from a local value is a conflict the user decides, and no agreement moves.
    /// </summary>
    public bool PeerAuthenticated { get; set; }

    private bool Has(PortableCategories category) => _manifest.Categories.HasFlag(category);

    /// <summary>SR-04: the definition base agreed with the package's device, only for an authenticated package.</summary>
    private LocalObjectBase? ObjectBase(string key) => PeerAuthenticated ? _defs.ObjectBases.GetValueOrDefault(key) : null;

    /// <summary>SR-04: a base the package reports (its own claim), only for an authenticated package.</summary>
    private string? Claimed(string? baseHash) => PeerAuthenticated ? baseHash : null;

    /// <summary>
    /// TV-01: an id mapping ("their id X is our item or tag L") is remembered only for an authenticated package. Later imports follow a
    /// remembered mapping without asking, so a mapping written by a file (which can name any device and any ids) would decide where a
    /// later genuine package from a paired device lands. A file still matches by alias, name, location or content for its own review;
    /// it only leaves nothing behind that a later import trusts.
    /// </summary>
    private void Remember(ImportBatch batch, IdMapKind kind, Guid foreignId, Guid localId)
    {
        if (PeerAuthenticated)
        {
            batch.IdMaps.Add((kind, foreignId, localId));
        }
    }

    /// <summary>SR-04: a definition agreement moves only for an authenticated package.</summary>
    private void AgreeOn(ImportBatch batch, string key, string hash)
    {
        if (PeerAuthenticated)
        {
            batch.ObjectBases.Add((key, hash));
        }
    }

    // ------------------------------------------------------------------ tags
    public void PlanTags(IReadOnlyList<PortableTag> tags, ImportBatch batch)
    {
        ArgumentNullException.ThrowIfNull(tags);
        ArgumentNullException.ThrowIfNull(batch);
        var claimed = new HashSet<Guid>();
        foreach (var p in tags)
        {
            _incomingTagNames[p.Id] = p.Name;
            Guid? localId = null;
            if (_defs.Tags.ContainsKey(p.Id))
            {
                localId = p.Id;
            }
            else if (_defs.TagIdMap.TryGetValue(p.Id, out var mapped) && _defs.Tags.ContainsKey(mapped))
            {
                localId = mapped;
            }
            else if (_defs.TagsByNameKey.TryGetValue(p.Name.ToUpperInvariant(), out var byName) && !claimed.Contains(byName))
            {
                localId = byName;
                Remember(batch, IdMapKind.Tag, p.Id, byName);
                Counters.TagsMatchedByName++;
            }

            if (localId is null)
            {
                var key = "t:" + p.Id.ToString("D");
                var decidedInConflict = false;
                if (_defs.Tombstones.TryGetValue(key, out var deletedValue))
                {
                    if (DeletedHash(deletedValue, TombstoneKind.Tag) == p.Hash || Claimed(p.BaseHash) is { } claimedTag && DeletedHash(deletedValue, TombstoneKind.Tag) == claimedTag)
                    {
                        Counters.DeletedHereKept++;
                        continue; // deleted here, unchanged there: stays deleted (not in the universe)
                    }

                    var resolution = Decide(new SyncConflict
                    {
                        RecordKey = key, Field = ConflictField.Existence, Kind = ConflictKind.DeletedHereChangedThere, Label = p.Name,
                        LocalText = null, IncomingText = TagText(p.Name, p.Color), LocalHash = SyncHash.Null,
                    });
                    if (resolution != ConflictResolution.AcceptIncoming)
                    {
                        continue;
                    }

                    decidedInConflict = true;
                }

                if (_defs.TagsByNameKey.ContainsKey(p.Name.ToUpperInvariant()))
                {
                    Counters.Invalid++; // the name is taken by a tag already matched to another incoming tag
                    continue;
                }

                if (!decidedInConflict && !Propose(new SyncChange
                    {
                        RecordKey = key, Field = ConflictField.Existence, Kind = SyncChangeKind.Create, Label = p.Name,
                        IncomingText = TagText(p.Name, p.Color), LocalHash = SyncHash.Null, IncomingHash = p.Hash,
                    }))
                {
                    continue;
                }

                batch.Tags.Add(new TagChange(p.Id, p.Name, p.Color, Create: true));
                AgreeOn(batch, key, p.Hash);
                Counters.TagsNew++;
                Map(p.Id, p.Id, claimed);
                continue;
            }

            var local = _defs.Tags[localId.Value];
            Map(p.Id, local.Id, claimed);
            var objectKey = "t:" + local.Id.ToString("D");
            var localBase = ObjectBase(objectKey);
            var outcome = ThreeWay.Scalar(local.Hash, p.Hash, localBase?.Hash, Claimed(p.BaseHash));
            switch (outcome)
            {
                case FieldOutcome.Same:
                    Counters.TagsSame++;
                    AgreeOn(batch, objectKey, p.Hash);
                    break;
                case FieldOutcome.KeepLocal:
                    Counters.FieldsKeptLocal++;
                    AgreeOn(batch, objectKey, p.Hash);
                    break;
                case FieldOutcome.TakeIncoming:
                    if (NameTakenByOtherTag(p.Name, local.Id))
                    {
                        Counters.Invalid++;
                        break;
                    }

                    if (!Propose(new SyncChange
                        {
                            RecordKey = objectKey, Field = ConflictField.TagDefinition, Kind = SyncChangeKind.Update, Label = local.Name,
                            LocalText = TagText(local.Name, local.Color),
                            IncomingText = TagText(p.Name, p.Color), LocalHash = local.Hash, IncomingHash = p.Hash,
                        }))
                    {
                        break;
                    }

                    batch.Tags.Add(new TagChange(local.Id, p.Name, p.Color, Create: false));
                    batch.Expected[objectKey] = local.Hash;
                    AgreeOn(batch, objectKey, p.Hash);
                    Counters.TagsUpdated++;
                    Counters.FieldsTakenIncoming++;
                    break;
                default:
                {
                    var resolution = Decide(new SyncConflict
                    {
                        RecordKey = objectKey, Field = ConflictField.TagDefinition,
                        Kind = localBase is null && Claimed(p.BaseHash) is null ? ConflictKind.NoCommonBase : ConflictKind.BothChanged,
                        Label = local.Name, LocalText = TagText(local.Name, local.Color),
                        IncomingText = TagText(p.Name, p.Color), LocalHash = local.Hash,
                    });
                    if (resolution == ConflictResolution.AcceptIncoming && !NameTakenByOtherTag(p.Name, local.Id))
                    {
                        batch.Tags.Add(new TagChange(local.Id, p.Name, p.Color, Create: false));
                        Counters.TagsUpdated++;
                    }

                    if (resolution is ConflictResolution.AcceptIncoming or ConflictResolution.KeepLocal)
                    {
                        batch.Expected[objectKey] = local.Hash; // the base moves only while the tag is still as reviewed
                    }

                    if (resolution is ConflictResolution.AcceptIncoming or ConflictResolution.KeepLocal)
                    {
                        AgreeOn(batch, objectKey, p.Hash);
                    }

                    break;
                }
            }
        }
    }

    private void Map(Guid incoming, Guid local, HashSet<Guid> claimed)
    {
        _tagMap[incoming] = local;
        _tagUniverse.Add(local);
        claimed.Add(local);
    }

    private bool NameTakenByOtherTag(string name, Guid self) =>
        _defs.TagsByNameKey.TryGetValue(name.ToUpperInvariant(), out var other) && other != self;

    /// <summary>Incoming tag id → local id (after <see cref="PlanTags"/>); used to map smart filters.</summary>
    public IReadOnlyDictionary<Guid, Guid> TagMap => _tagMap;

    // ------------------------------------------------------------------ collections
    public void PlanCollections(IReadOnlyList<PortableCollection> collections, Func<string, string?> normalizeFilter, ImportBatch batch)
    {
        ArgumentNullException.ThrowIfNull(collections);
        ArgumentNullException.ThrowIfNull(normalizeFilter);
        ArgumentNullException.ThrowIfNull(batch);
        var present = new HashSet<Guid>(_defs.Collections.Keys);
        foreach (var p in collections)
        {
            var key = "c:" + p.Id.ToString("D");
            _collectionNames[p.Id] = p.Name;
            string? filter = null;
            if (p.IsSmart)
            {
                if (!Has(PortableCategories.SmartCollections))
                {
                    continue;
                }

                filter = normalizeFilter(p.Filter!);
                if (filter is null)
                {
                    Counters.Invalid++;
                    continue;
                }
            }

            var incomingHash = SyncHash.Collection(p.ParentId, p.Name, p.Description, p.IsSmart, filter);
            if (p.ParentId is { } parent && !present.Contains(parent))
            {
                Counters.Invalid++; // its parent is deleted here (and stays deleted) or could not be created
                continue;
            }

            if (!_defs.Collections.TryGetValue(p.Id, out var local))
            {
                var decidedInConflict = false;
                if (_defs.Tombstones.TryGetValue(key, out var deletedValue))
                {
                    var deletedHash = DeletedHash(deletedValue, TombstoneKind.Collection);
                    if (deletedHash == incomingHash || deletedHash == p.Hash || (Claimed(p.BaseHash) is { } claimedCollection && deletedHash == claimedCollection))
                    {
                        Counters.DeletedHereKept++;
                        continue;
                    }

                    var resolution = Decide(new SyncConflict
                    {
                        RecordKey = key, Field = ConflictField.Existence, Kind = ConflictKind.DeletedHereChangedThere, Label = p.Name,
                        IncomingText = CollectionText(p.Name, p.ParentId, p.Description, p.IsSmart, filter), LocalHash = SyncHash.Null,
                    });
                    if (resolution != ConflictResolution.AcceptIncoming)
                    {
                        continue;
                    }

                    decidedInConflict = true;
                }

                if (!decidedInConflict && !Propose(new SyncChange
                    {
                        RecordKey = key, Field = ConflictField.Existence, Kind = SyncChangeKind.Create, Label = p.Name,
                        IncomingText = CollectionText(p.Name, p.ParentId, p.Description, p.IsSmart, filter), LocalHash = SyncHash.Null, IncomingHash = incomingHash,
                    }))
                {
                    continue;
                }

                batch.Collections.Add(new CollectionChange(p.Id, p.ParentId, p.Name, p.Description, p.IsSmart, filter, Create: true));
                AgreeOn(batch, key, incomingHash);
                present.Add(p.Id);
                _parents[p.Id] = p.ParentId;
                if (!p.IsSmart)
                {
                    _collectionUniverse.Add(p.Id);
                }

                Counters.CollectionsNew++;
                continue;
            }

            if (!local.IsSmart && !p.IsSmart)
            {
                _collectionUniverse.Add(p.Id);
            }

            var localBase = ObjectBase(key);
            var outcome = ThreeWay.Scalar(local.Hash, incomingHash, localBase?.Hash, Claimed(p.BaseHash));
            var change = new CollectionChange(p.Id, p.ParentId, p.Name, p.Description, p.IsSmart, filter, Create: false);
            switch (outcome)
            {
                case FieldOutcome.Same:
                    Counters.CollectionsSame++;
                    AgreeOn(batch, key, incomingHash);
                    break;
                case FieldOutcome.KeepLocal:
                    Counters.FieldsKeptLocal++;
                    AgreeOn(batch, key, incomingHash);
                    break;
                case FieldOutcome.TakeIncoming:
                    if (!CanUpdate(local, change))
                    {
                        Counters.Invalid++;
                    }
                    else if (Propose(new SyncChange
                        {
                            RecordKey = key, Field = ConflictField.CollectionDefinition, Kind = SyncChangeKind.Update, Label = local.Name,
                            LocalText = CollectionText(local.Name, local.ParentId, local.Description, local.IsSmart, local.Filter),
                            IncomingText = CollectionText(p.Name, p.ParentId, p.Description, p.IsSmart, filter), LocalHash = local.Hash, IncomingHash = incomingHash,
                        }))
                    {
                        batch.Collections.Add(change);
                        batch.Expected[key] = local.Hash;
                        AgreeOn(batch, key, incomingHash);
                        _parents[p.Id] = p.ParentId;
                        Counters.CollectionsUpdated++;
                        Counters.FieldsTakenIncoming++;
                    }

                    break;
                default:
                {
                    var resolution = Decide(new SyncConflict
                    {
                        RecordKey = key, Field = ConflictField.CollectionDefinition,
                        Kind = localBase is null && Claimed(p.BaseHash) is null ? ConflictKind.NoCommonBase : ConflictKind.BothChanged,
                        Label = local.Name, LocalText = CollectionText(local.Name, local.ParentId, local.Description, local.IsSmart, local.Filter),
                        IncomingText = CollectionText(p.Name, p.ParentId, p.Description, p.IsSmart, filter), LocalHash = local.Hash,
                    });
                    if (resolution == ConflictResolution.AcceptIncoming)
                    {
                        if (CanUpdate(local, change))
                        {
                            batch.Collections.Add(change);
                            _parents[p.Id] = p.ParentId;
                            Counters.CollectionsUpdated++;
                        }
                        else
                        {
                            Counters.Invalid++;
                        }
                    }

                    if (resolution is ConflictResolution.AcceptIncoming or ConflictResolution.KeepLocal)
                    {
                        batch.Expected[key] = local.Hash;
                        AgreeOn(batch, key, incomingHash);
                    }

                    break;
                }
            }
        }
    }

    /// <summary>RA-03: every field of a collection definition Apply writes: name, parent, description and (smart) the filter.</summary>
    private string CollectionText(string name, Guid? parent, string? description, bool isSmart, string? filter) => ReviewText.Join(
    [
        ReviewText.Line(ReviewText.Name, name),
        ReviewText.Line(ReviewText.Parent, parent is { } p ? _collectionNames.TryGetValue(p, out var parentName) ? parentName : p.ToString("D") : null),
        ReviewText.Line(ReviewText.Description, string.IsNullOrEmpty(description) ? null : description),
        ReviewText.Line(ReviewText.Filter, isSmart ? filter ?? string.Empty : null),
    ]);

    private static string TagText(string name, string? color) =>
        ReviewText.Join([ReviewText.Line(ReviewText.Name, name), ReviewText.Line(ReviewText.Color, color)]);

    /// <summary>Kind changes (manual ↔ smart with members) and parent cycles are refused.</summary>
    private bool CanUpdate(LocalCollection local, CollectionChange change)
    {
        if (local.IsSmart != change.IsSmart)
        {
            return false;
        }

        for (var current = change.ParentId; current is { } c; current = _parents.GetValueOrDefault(c))
        {
            if (c == local.Id)
            {
                return false;
            }
        }

        return true;
    }

    // ------------------------------------------------------------------ items
    public void PlanItems(IReadOnlyList<PortableItem> items, IReadOnlyDictionary<Guid, ItemMatch> matches, IReadOnlyDictionary<Guid, LocalItem> locals, ImportBatch batch)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(matches);
        ArgumentNullException.ThrowIfNull(locals);
        ArgumentNullException.ThrowIfNull(batch);
        foreach (var record in items)
        {
            var p = Effective(record); // SR-05: the review and Apply both read only this
            var match = matches.GetValueOrDefault(p.Id) ?? new ItemMatch(p.Id, null, ItemMatchKind.None, false);
            if (match.LocalId is not { } localId || !locals.TryGetValue(localId, out var local))
            {
                PlanUnmatched(p, match, batch);
                continue;
            }

            switch (match.Kind)
            {
                case ItemMatchKind.MappedLocation:
                    Counters.ItemsMatchedByLocation++;
                    Remember(batch, IdMapKind.Item, p.Id, local.Id);
                    break;
                case ItemMatchKind.ContentHash:
                    Counters.ItemsMatchedByContent++;
                    Remember(batch, IdMapKind.Item, p.Id, local.Id);
                    break;
                case ItemMatchKind.Alias:
                    Remember(batch, IdMapKind.Item, p.Id, local.Id);
                    break;
            }

            Counters.ItemsMatched++;
            if (PeerAuthenticated && local.Base is { } b && b.Origin == _manifest.OriginDeviceId && b.OriginSequence > _manifest.Sequence)
            {
                Counters.ItemsStale++; // an older package than one already imported from that device
                continue;
            }

            PlanFields(p, local, batch);
        }
    }

    /// <summary>
    /// SR-05: the item as Apply may write it — fields of categories the manifest does not declare are dropped (whatever the record
    /// carries), and media coordinates are dropped where this library does not store them. The review texts and the written values
    /// are both made from this one value, so the review shows every field Apply writes.
    /// </summary>
    internal PortableItem Effective(PortableItem p)
    {
        ArgumentNullException.ThrowIfNull(p);
        var media = Has(PortableCategories.Media) ? p.Media : null;
        if (media is not null && !(Has(PortableCategories.MediaLocation) && _defs.StoresMediaLocation))
        {
            media = media with { Latitude = null, Longitude = null, AltitudeM = null };
        }

        return p with
        {
            Description = Has(PortableCategories.Descriptions) ? p.Description : null,
            Favorite = Has(PortableCategories.Favorites) && p.Favorite,
            Tags = Has(PortableCategories.Tags) ? p.Tags : [],
            Collections = Has(PortableCategories.Collections) ? p.Collections : [],
            Locations = Has(PortableCategories.Locations) ? p.Locations : [],
            Media = media,
            ContentText = Has(PortableCategories.ContentText) ? p.ContentText : null,
            Base = PeerAuthenticated ? p.Base : null, // SR-04: an unauthenticated package's claimed base is not evidence
        };
    }

    private void PlanUnmatched(PortableItem p, ItemMatch match, ImportBatch batch)
    {
        if (match.DeletedHere)
        {
            var resolution = Decide(new SyncConflict
            {
                RecordKey = "i:" + p.Id.ToString("D"), Field = ConflictField.Existence, Kind = ConflictKind.DeletedHereChangedThere,
                Label = p.Name, IncomingText = NewItemText(p, Has(PortableCategories.Tags) ? MapTags(p.Tags) : new HashSet<Guid>(),
                    Has(PortableCategories.Collections) ? InCollectionUniverse(p.Collections) : new HashSet<Guid>(), DetailsText(p)),
                LocalHash = SyncHash.Null,
            });
            if (resolution != ConflictResolution.AcceptIncoming)
            {
                return;
            }
        }
        else if (!_options.CreateUnmatched)
        {
            Counters.ItemsUnmatchedSkipped++;
            return;
        }
        var tags = Has(PortableCategories.Tags) ? MapTags(p.Tags) : new HashSet<Guid>();
        var collections = Has(PortableCategories.Collections) ? InCollectionUniverse(p.Collections) : new HashSet<Guid>();
        var details = DetailsText(p);
        if (!match.DeletedHere)
        {
            // RA-03: the review shows every field the new record gets, and the hash covers all of it.
            var text = NewItemText(p, tags, collections, details);
            if (!Propose(new SyncChange
                {
                    RecordKey = "i:" + p.Id.ToString("D"), Field = ConflictField.Existence, Kind = SyncChangeKind.Create, Label = p.Name,
                    IncomingText = text, LocalHash = SyncHash.Null, IncomingHash = SyncHash.Text(text),
                }))
            {
                return;
            }
        }

        batch.Items.Add(new ItemChange
        {
            LocalId = p.Id,
            CreateFrom = p,
            Tags = tags,
            Collections = collections,
            ForeignLocations = p.Locations,
            Media = p.Media,
            ContentText = p.ContentText,
            NewBase = PeerAuthenticated
                ? new LocalItemBase(_manifest.OriginDeviceId, _manifest.Sequence, SyncHash.Text(p.Name),
                    Has(PortableCategories.Descriptions) ? SyncHash.Text(p.Description) : null,
                    Has(PortableCategories.Favorites) ? p.Favorite : null,
                    Has(PortableCategories.Tags) ? tags : null,
                    Has(PortableCategories.Collections) ? collections : null)
                {
                    Seen = MergeSeen(null, p.Base?.Seen),
                    DetailsHash = details is null ? null : SyncHash.Text(details),
                }
                // SR-04: an item created from a file is marked as imported (a metadata-only item), with no agreed value and no sequence.
                : new LocalItemBase(_manifest.OriginDeviceId, 0, null, null, null, null, null),
        });
        Counters.ItemsCreated++;
        Counters.Placeholders++;
    }

    private void PlanFields(PortableItem p, LocalItem local, ImportBatch batch)
    {
        var key = "i:" + local.Id.ToString("D");
        var conflictsBefore = Counters.Conflicts;
        // SR-04: the agreements with the package's device (bases, the export delivered to it, the bases the package reports) count only
        // for an authenticated package; for a file every field compares local against incoming alone (equal, or a conflict).
        var lb = PeerAuthenticated ? local.Base : null;
        var ib = PeerAuthenticated ? p.Base : null;

        // RA-03: the export ledger read for this item is the one delivered to the package's device; it vouches for the local value only
        // when the package's base also says it came from this device.
        var exported = ib is not null && ib.Origin == _thisDevice ? local.Exported : null;
        var hints = new AgreementHints(
            IncomingBaseCameFromUs: ib is not null && ib.Origin == _thisDevice,
            LocalBaseCameFromExporter: lb is not null && lb.Origin == _manifest.OriginDeviceId,
            WeIncorporatedIncomingBase: ib is not null && lb is not null && lb.Seen.TryGetValue(ib.Origin, out var weSaw) && weSaw >= ib.Sequence,
            ExporterIncorporatedLocalBase: lb is not null && ib is not null && ib.Seen.TryGetValue(lb.Origin, out var theySaw) && theySaw >= lb.OriginSequence);
        var changed = false;
        string? name = null;
        string? description = null;
        var descriptionChanged = false;
        bool? favorite = null;
        IReadOnlySet<Guid>? tags = null;
        IReadOnlySet<Guid>? collections = null;

        // Bases after this import (incoming values unless a field is skipped or left unresolved).
        var nameBase = lb?.NameHash;
        var descBase = lb?.DescriptionHash;
        var favBase = lb?.Favorite;
        var tagBase = lb?.Tags;
        var colBase = lb?.Collections;

        // ---- name
        {
            var l = SyncHash.Text(local.Name);
            var i = SyncHash.Text(p.Name);
            var (take, setBase) = Resolve(ThreeWay.Scalar(l, i, lb?.NameHash, ib?.NameHash, hints, exported?.NameHash), key, ConflictField.Name, lb?.NameHash is null && ib?.NameHash is null,
                local.Name, local.Name, p.Name, l, i, canMerge: false, out _);
            if (take)
            {
                name = p.Name;
                changed = true;
            }

            if (setBase)
            {
                nameBase = i;
            }
        }

        // ---- description
        if (Has(PortableCategories.Descriptions))
        {
            var l = SyncHash.Text(local.Description);
            var i = SyncHash.Text(p.Description);
            var (take, setBase) = Resolve(ThreeWay.Scalar(l, i, lb?.DescriptionHash, ib?.DescriptionHash, hints, exported?.DescriptionHash), key, ConflictField.Description,
                lb?.DescriptionHash is null && ib?.DescriptionHash is null, local.Name, local.Description, p.Description, l, i, canMerge: false, out _);
            if (take)
            {
                description = p.Description;
                descriptionChanged = true;
                changed = true;
            }

            if (setBase)
            {
                descBase = i;
            }
        }

        // ---- favorite
        if (Has(PortableCategories.Favorites))
        {
            var l = local.Favorite ? "1" : "0";
            var i = p.Favorite ? "1" : "0";
            var (take, setBase) = Resolve(ThreeWay.Scalar(l, i, Fav(lb?.Favorite), Fav(ib?.Favorite), hints, Fav(exported?.Favorite)), key, ConflictField.Favorite,
                lb?.Favorite is null && ib?.Favorite is null, local.Name, l, i, l, i, canMerge: false, out _);
            if (take)
            {
                favorite = p.Favorite;
                changed = true;
            }

            if (setBase)
            {
                favBase = p.Favorite;
            }
        }

        // ---- tags (restricted to the tags the package defines)
        if (Has(PortableCategories.Tags))
        {
            var result = PlanSet(key, ConflictField.Tags, local.Name, local.Tags, MapTags(p.Tags), lb?.Tags, ib?.Tags is null ? null : MapTags(ib.Tags),
                lb is not null && lb.Origin == _manifest.OriginDeviceId, ib is not null && ib.Origin == _thisDevice, _tagUniverse, TagNameLocal, hints, exported?.Tags);
            if (result.NewValue is not null)
            {
                tags = result.NewValue;
                changed = true;
            }

            if (result.SetBase)
            {
                tagBase = WithBase(lb?.Tags, MapTags(p.Tags), _tagUniverse);
            }
        }

        // ---- manual collection memberships
        if (Has(PortableCategories.Collections))
        {
            var incoming = InCollectionUniverse(p.Collections);
            var result = PlanSet(key, ConflictField.Collections, local.Name, local.Collections, incoming, lb?.Collections,
                ib?.Collections is null ? null : InCollectionUniverse(ib.Collections),
                lb is not null && lb.Origin == _manifest.OriginDeviceId, ib is not null && ib.Origin == _thisDevice, _collectionUniverse, CollectionName, hints, exported?.Collections);
            if (result.NewValue is not null)
            {
                collections = result.NewValue;
                changed = true;
            }

            if (result.SetBase)
            {
                colBase = WithBase(lb?.Collections, incoming, _collectionUniverse);
            }
        }

        // ---- details of an item without a copy here (RA-03: decided like every other field, against the details it has now, which the
        // review shows next to the incoming ones; an unchanged repeat is not listed again)
        var placeholder = !local.HasLocations;
        var detailsBase = lb?.DetailsHash;
        var writeDetails = false;
        if (placeholder && DetailsText(p) is { } details)
        {
            // Only what this package would replace: this device's locations (when it carries locations), media facts and text (when it
            // carries them).
            var localDetails = DetailsText(Has(PortableCategories.Locations) ? local.ForeignLocations : null, p.Media is null ? null : local.Media,
                p.ContentText is { Length: > 0 } ? local.ContentText : null);
            var localHash = localDetails is null ? SyncHash.Null : SyncHash.Text(localDetails);
            var detailsHash = SyncHash.Text(details);
            var agreed = lb is null ? null : lb.DetailsHash ?? SyncHash.Null;
            var (take, setBase) = Resolve(ThreeWay.Scalar(localHash, detailsHash, agreed, null), key, ConflictField.Details, agreed is null, local.Name,
                localDetails, details, localHash, detailsHash, canMerge: false, out _);
            if (take)
            {
                writeDetails = true;
                changed = true;
            }

            if (setBase)
            {
                detailsBase = detailsHash;
            }
        }

        if (changed)
        {
            Counters.ItemsUpdated++;
        }
        else if (Counters.Conflicts == conflictsBefore)
        {
            Counters.ItemsSame++; // an item with an open conflict is neither "identical" nor "updated"
        }

        batch.Items.Add(new ItemChange
        {
            LocalId = local.Id,
            Name = name,
            DescriptionChanged = descriptionChanged,
            Description = description,
            Favorite = favorite,
            Tags = tags,
            Collections = collections,
            ForeignLocations = writeDetails && Has(PortableCategories.Locations) ? p.Locations : null,
            Media = writeDetails ? p.Media : null,
            ContentText = writeDetails ? p.ContentText : null,
            NewBase = PeerAuthenticated
                ? new LocalItemBase(_manifest.OriginDeviceId, _manifest.Sequence, nameBase, descBase, favBase, tagBase, colBase)
                {
                    Seen = MergeSeen(lb?.Seen, ib?.Seen),
                    DetailsHash = detailsBase,
                }
                : null, // SR-04: a file moves no agreement
            Expected = local,
        });
    }

    /// <summary>Pointwise maximum of both maps and this package (a version-vector merge).</summary>
    private Dictionary<Guid, long> MergeSeen(IReadOnlyDictionary<Guid, long>? local, IReadOnlyDictionary<Guid, long>? incoming)
    {
        var map = new Dictionary<Guid, long>();
        foreach (var source in new[] { local, incoming })
        {
            foreach (var (device, seq) in source ?? new Dictionary<Guid, long>())
            {
                if (device != _thisDevice && seq > map.GetValueOrDefault(device))
                {
                    map[device] = seq;
                }
            }
        }

        map[_manifest.OriginDeviceId] = Math.Max(map.GetValueOrDefault(_manifest.OriginDeviceId), _manifest.Sequence);
        return map;
    }

    private static string? Fav(bool? value) => value is null ? null : value.Value ? "1" : "0";

    /// <summary>The new base of a set field: the incoming value inside the universe, the old base outside it.</summary>
    private static SortedSet<Guid> WithBase(IReadOnlySet<Guid>? oldBase, IReadOnlySet<Guid> incoming, HashSet<Guid> universe)
    {
        var result = new SortedSet<Guid>(incoming);
        if (oldBase is not null)
        {
            foreach (var e in oldBase)
            {
                if (!universe.Contains(e))
                {
                    result.Add(e);
                }
            }
        }

        return result;
    }

    private readonly record struct SetResult(IReadOnlySet<Guid>? NewValue, bool SetBase);

    private SetResult PlanSet(string key, ConflictField field, string label, IReadOnlySet<Guid> localAll, IReadOnlySet<Guid> incoming, IReadOnlySet<Guid>? localBaseAll,
        IReadOnlySet<Guid>? incomingBase, bool localBaseIsAncestor, bool incomingBaseIsAncestor, HashSet<Guid> universe, Func<Guid, string> nameOf, AgreementHints hints,
        IReadOnlySet<Guid>? exportedAll)
    {
        var local = Restrict(localAll, universe);
        var localBase = localBaseAll is null ? null : Restrict(localBaseAll, universe);
        var ib = incomingBase is null ? null : Restrict(incomingBase, universe);
        var exported = exportedAll is null ? null : Restrict(exportedAll, universe);

        // CHECK2-007: a base that claims to come from this device is a common ancestor only if this device really exported it.
        IReadOnlySet<Guid>? ancestor = localBaseIsAncestor && localBase is not null ? localBase
            : incomingBaseIsAncestor && ib is not null && exported is not null && exported.SetEquals(ib) ? ib
            : localBase is not null && ib is not null && localBase.SetEquals(ib) ? localBase
            : null;
        var outcome = ThreeWay.Set(local, incoming, localBase, ib, ancestor, hints, exported);
        SortedSet<Guid>? inside = null;
        var setBase = false;
        SyncChangeKind? proposal = null; // CHECK2-007: a change without a conflict must have been shown in the review
        switch (outcome)
        {
            case FieldOutcome.Same:
                setBase = true;
                break;
            case FieldOutcome.KeepLocal:
                Counters.FieldsKeptLocal++;
                setBase = true;
                break;
            case FieldOutcome.TakeIncoming:
                inside = new SortedSet<Guid>(incoming);
                setBase = true;
                proposal = SyncChangeKind.Update;
                break;
            case FieldOutcome.Merge:
                inside = ThreeWay.MergeSets(local, incoming, ancestor!);
                setBase = true;
                proposal = SyncChangeKind.Merge;
                break;
            default:
            {
                var resolution = Decide(new SyncConflict
                {
                    RecordKey = key, Field = field, Kind = localBase is null && ib is null ? ConflictKind.NoCommonBase : ConflictKind.BothChanged,
                    Label = label, LocalText = Display(Names(local, nameOf)), IncomingText = Display(Names(incoming, nameOf)),
                    LocalHash = SyncHash.SetText(local), CanMerge = true,
                });
                switch (resolution)
                {
                    case ConflictResolution.AcceptIncoming:
                        inside = new SortedSet<Guid>(incoming);
                        setBase = true;
                        break;
                    case ConflictResolution.Merge:
                        inside = new SortedSet<Guid>(local.Union(incoming));
                        setBase = true;
                        break;
                    case ConflictResolution.KeepLocal:
                        setBase = true;
                        break;
                }

                break;
            }
        }

        if (inside is null || inside.SetEquals(local))
        {
            if (proposal == SyncChangeKind.Merge)
            {
                Counters.FieldsMerged++; // merged to the local value: nothing changes, nothing to review
            }

            return new SetResult(null, setBase);
        }

        if (proposal is { } kind)
        {
            if (!Propose(new SyncChange
                {
                    RecordKey = key, Field = field, Kind = kind, Label = label, LocalText = Display(Names(local, nameOf)), IncomingText = Display(Names(inside, nameOf)),
                    LocalHash = SyncHash.SetText(local), IncomingHash = SyncHash.SetText(inside),
                }))
            {
                return new SetResult(null, false);
            }

            if (kind == SyncChangeKind.Merge)
            {
                Counters.FieldsMerged++;
            }
            else
            {
                Counters.FieldsTakenIncoming++;
            }
        }

        // Elements outside the package's universe are never touched.
        var result = new SortedSet<Guid>(localAll.Where(e => !universe.Contains(e)));
        result.UnionWith(inside);
        return new SetResult(result, setBase);
    }

    private static HashSet<Guid> Restrict(IReadOnlySet<Guid> set, HashSet<Guid> universe) => set.Where(universe.Contains).ToHashSet();

    private static string Names(IReadOnlySet<Guid> ids, Func<Guid, string> nameOf) =>
        string.Join(", ", ids.Select(nameOf).Order(StringComparer.CurrentCultureIgnoreCase));

    private string TagNameLocal(Guid id) => _defs.Tags.TryGetValue(id, out var t) ? t.Name
        : _tagMap.FirstOrDefault(kv => kv.Value == id) is { Key: var k } && _incomingTagNames.TryGetValue(k, out var n) ? n : id.ToString("D")[..8];

    private string CollectionName(Guid id) => _collectionNames.TryGetValue(id, out var n) ? n : id.ToString("D")[..8];

    private HashSet<Guid> MapTags(IEnumerable<Guid> incomingIds)
    {
        var set = new HashSet<Guid>();
        foreach (var id in incomingIds)
        {
            if (_tagMap.TryGetValue(id, out var local))
            {
                set.Add(local);
            }
        }

        return set;
    }

    private HashSet<Guid> InCollectionUniverse(IEnumerable<Guid> ids) => ids.Where(_collectionUniverse.Contains).ToHashSet();

    /// <summary>
    /// Decides a scalar field. Returns whether to take the incoming value and whether the base moves to the incoming value.
    /// </summary>
    private (bool Take, bool SetBase) Resolve(FieldOutcome outcome, string key, ConflictField field, bool noBase, string label, string? localText,
        string? incomingText, string localHash, string incomingHash, bool canMerge, out ConflictResolution resolution)
    {
        resolution = ConflictResolution.Unresolved;
        switch (outcome)
        {
            case FieldOutcome.Same:
                return (false, true);
            case FieldOutcome.KeepLocal:
                Counters.FieldsKeptLocal++;
                return (false, true);
            case FieldOutcome.TakeIncoming:
                if (!Propose(new SyncChange
                    {
                        RecordKey = key, Field = field, Kind = SyncChangeKind.Update, Label = label, LocalText = Display(localText), IncomingText = Display(incomingText),
                        LocalHash = localHash, IncomingHash = incomingHash,
                    }))
                {
                    return (false, false);
                }

                Counters.FieldsTakenIncoming++;
                return (true, true);
            default:
                resolution = Decide(new SyncConflict
                {
                    RecordKey = key, Field = field, Kind = noBase ? ConflictKind.NoCommonBase : ConflictKind.BothChanged, Label = label,
                    LocalText = Display(localText), IncomingText = Display(incomingText), LocalHash = localHash, CanMerge = canMerge,
                });
                return resolution switch
                {
                    ConflictResolution.AcceptIncoming => (true, true),
                    ConflictResolution.KeepLocal => (false, true),
                    _ => (false, false),
                };
        }
    }

    /// <summary>
    /// CHECK2-007: a change without a conflict. Analysis records it for the review and returns true. Apply returns true only when the
    /// review showed exactly this change (same record, field, kind, local value and planned value); otherwise the change is not made, it
    /// is counted as changed since the review, and the base of the field does not move (the next import compares it again).
    /// </summary>
    private bool Propose(SyncChange change)
    {
        if (_mode == PlanMode.Analyze)
        {
            NewChanges.Add(change);
            return true;
        }

        var reviewed = ReviewedChange(change.RecordKey, change.Field);
        if (reviewed is not null && reviewed.Kind == change.Kind
            && string.Equals(reviewed.LocalHash, change.LocalHash, StringComparison.Ordinal)
            && string.Equals(reviewed.IncomingHash, change.IncomingHash, StringComparison.Ordinal))
        {
            if (RequireShown && !reviewed.Shown)
            {
                Counters.NotShown++; // RA-03: listed, but the review page never showed it
                return false;
            }

            return true;
        }

        Counters.ChangedSinceReview++;
        return false;
    }

    /// <summary>
    /// Analysis: records the conflict and returns Unresolved (nothing is applied). Apply: returns the stored resolution when the local
    /// value is still the one the user reviewed; otherwise the field is left alone and counted as changed since the review.
    /// </summary>
    private ConflictResolution Decide(SyncConflict conflict)
    {
        Counters.Conflicts++;
        if (_mode == PlanMode.Analyze)
        {
            NewConflicts.Add(conflict);
            return ConflictResolution.Unresolved;
        }

        var stored = StoredConflict(conflict.RecordKey, conflict.Field);
        if (stored is null || !string.Equals(stored.LocalHash, conflict.LocalHash, StringComparison.Ordinal))
        {
            Counters.ChangedSinceReview++;
            return ConflictResolution.Unresolved;
        }

        if (stored.Resolution is ConflictResolution.AcceptIncoming or ConflictResolution.Merge or ConflictResolution.KeepLocal)
        {
            Counters.ConflictsApplied++;
        }

        return stored.Resolution == ConflictResolution.Merge && !conflict.CanMerge ? ConflictResolution.Unresolved : stored.Resolution;
    }

    // ------------------------------------------------------------------ tombstones
    public void PlanTombstones(IReadOnlyList<PortableTombstone> tombstones, IReadOnlyDictionary<Guid, LocalItem> localItems, ImportBatch batch)
    {
        ArgumentNullException.ThrowIfNull(tombstones);
        ArgumentNullException.ThrowIfNull(localItems);
        ArgumentNullException.ThrowIfNull(batch);
        foreach (var t in tombstones)
        {
            switch (t.Kind)
            {
                case TombstoneKind.Tag:
                {
                    var localId = _defs.Tags.ContainsKey(t.Id) ? t.Id : _defs.TagIdMap.TryGetValue(t.Id, out var m) ? m : (Guid?)null;
                    if (localId is not { } id || !_defs.Tags.TryGetValue(id, out var local))
                    {
                        continue;
                    }

                    var key = "t:" + id.ToString("D");
                    PlanDeletion(key, local.Name, local.Hash, t.ValueHash, ObjectBase(key)?.Hash,
                        () => { batch.TagsToDelete.Add(id); batch.Expected[key] = local.Hash; }, TagText(local.Name, local.Color));
                    break;
                }

                case TombstoneKind.Collection:
                {
                    if (!_defs.Collections.TryGetValue(t.Id, out var local))
                    {
                        continue;
                    }

                    var key = "c:" + t.Id.ToString("D");
                    if (local.HasChildren)
                    {
                        Counters.Invalid++;
                        continue;
                    }

                    PlanDeletion(key, local.Name, local.Hash, t.ValueHash, ObjectBase(key)?.Hash,
                        () => { batch.CollectionsToDelete.Add(t.Id); batch.Expected[key] = local.Hash; },
                        CollectionText(local.Name, local.ParentId, local.Description, local.IsSmart, local.Filter));
                    break;
                }

                default:
                    if (localItems.TryGetValue(t.Id, out var item) && !item.Trashed)
                    {
                        Counters.DeletionsOffered++;
                        if (_options.ApplyDeletions && Propose(new SyncChange
                            {
                                RecordKey = "i:" + item.Id.ToString("D"), Field = ConflictField.Existence, Kind = SyncChangeKind.Delete, Label = item.Name,
                                LocalText = Display(item.Name), LocalHash = SyncHash.Text(item.Name), IncomingHash = SyncHash.Null,
                            }))
                        {
                            batch.ItemsToTrash.Add(item.Id); // reversible: the Trash, never a permanent deletion
                            batch.Expected["i:" + item.Id.ToString("D")] = SyncHash.Text(item.Name);
                            Counters.DeletionsApplied++;
                        }
                    }

                    break;
            }
        }
    }

    private void PlanDeletion(string key, string label, string localHash, string? deletedHash, string? localBase, Action delete, string localText)
    {
        if (deletedHash is not null && (localHash == deletedHash || localHash == localBase))
        {
            Counters.DeletionsOffered++;
            if (_options.ApplyDeletions && Propose(new SyncChange
                {
                    RecordKey = key, Field = ConflictField.Existence, Kind = SyncChangeKind.Delete, Label = label, LocalText = Display(localText),
                    LocalHash = localHash, IncomingHash = SyncHash.Null,
                }))
            {
                delete();
                Counters.DeletionsApplied++;
            }

            return;
        }

        var resolution = Decide(new SyncConflict
        {
            RecordKey = key, Field = ConflictField.Existence, Kind = ConflictKind.DeletedThereChangedHere, Label = label,
            LocalText = localText, IncomingText = null, LocalHash = localHash,
        });
        if (resolution == ConflictResolution.AcceptIncoming)
        {
            delete();
            Counters.DeletionsApplied++;
        }
    }

    /// <summary>Hash of a tombstone's stored definition (written by the deletion triggers as JSON).</summary>
    public static string? DeletedHash(string? valueJson, TombstoneKind kind)
    {
        if (string.IsNullOrEmpty(valueJson))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(valueJson);
            var r = doc.RootElement;
            string? S(string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            if (kind == TombstoneKind.Tag)
            {
                return SyncHash.Tag(S("name") ?? string.Empty, S("color"));
            }

            var smart = r.TryGetProperty("smart", out var sm) && sm.ValueKind == JsonValueKind.Number && sm.GetInt32() == 1;
            Guid? parent = Guid.TryParseExact(S("parent"), "D", out var p) ? p : null;
            return SyncHash.Collection(parent, S("name") ?? string.Empty, S("description"), smart, S("filter"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>RA-03: values are stored whole (at most the package's own limits); the review page neutralises and lays them out.</summary>
    private static string? Display(string? text) => text;

    /// <summary>
    /// RA-03: what an item without a copy here takes from the package besides its user metadata: folder-relative locations, media
    /// facts and extracted text; null when there is none.
    /// </summary>
    internal string? DetailsText(PortableItem p) => DetailsText(Has(PortableCategories.Locations) ? p.Locations : null, p.Media, p.ContentText);

    /// <summary>
    /// RA-03: the review text of placeholder details, the same for the incoming and the local side (locations in a fixed order, so the
    /// same details always give the same text); null for none. <paramref name="locations"/> null: not part of the comparison.
    /// </summary>
    private static string? DetailsText(IReadOnlyList<PortableLocation>? locations, PortableMedia? media, string? contentText)
    {
        var lines = new List<string?>();
        foreach (var l in (locations ?? []).OrderBy(l => l.RelativePath, StringComparer.Ordinal).ThenBy(l => l.SizeBytes))
        {
            lines.Add(ReviewText.Line(ReviewText.Location, l.RelativePath + " (" + ReviewText.Bytes(l.SizeBytes) + ")"));
        }

        if (media is { } m)
        {
            var facts = new List<string>();
            void Add(string label, object? value)
            {
                if (value is not null && (value is not string s || s.Length > 0))
                {
                    facts.Add(label + " " + Convert.ToString(value, CultureInfo.InvariantCulture));
                }
            }

            Add("category", m.Category);
            Add("format", m.Format);
            if (m.Width is not null || m.Height is not null)
            {
                facts.Add(Convert.ToString(m.Width, CultureInfo.InvariantCulture) + "×" + Convert.ToString(m.Height, CultureInfo.InvariantCulture));
            }

            Add("duration ms", m.DurationMs);
            Add("taken", m.TakenLocalMs is { } t ? DateTimeOffset.FromUnixTimeMilliseconds(t).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : null);
            Add("offset min", m.TakenOffsetMinutes);
            Add("camera", string.Join(' ', new[] { m.CameraMake, m.CameraModel }.Where(x => !string.IsNullOrEmpty(x))));
            Add("lens", m.Lens);
            Add("title", m.Title);
            Add("artist", m.Artist);
            Add("album", m.Album);
            Add("genre", m.Genre);
            Add("year", m.Year);
            if (m.Latitude is not null || m.Longitude is not null)
            {
                facts.Add("GPS " + Convert.ToString(m.Latitude, CultureInfo.InvariantCulture) + ", " + Convert.ToString(m.Longitude, CultureInfo.InvariantCulture)
                    + (m.AltitudeM is { } alt ? ", " + alt.ToString(CultureInfo.InvariantCulture) + " m" : string.Empty));
            }

            lines.Add(ReviewText.Line(ReviewText.Media, string.Join("; ", facts)));
        }

        if (contentText is { Length: > 0 } text)
        {
            lines.Add(ReviewText.Line(ReviewText.Text, text));
        }

        return lines.Count == 0 ? null : ReviewText.Join(lines);
    }

    /// <summary>RA-03: every field a new item gets.</summary>
    private string NewItemText(PortableItem p, HashSet<Guid> tags, HashSet<Guid> collections, string? details) => ReviewText.Join(
    [
        ReviewText.Line(ReviewText.Name, p.Name),
        ReviewText.Line(ReviewText.Description, string.IsNullOrEmpty(p.Description) ? null : p.Description), // SR-05: p is the effective item
        ReviewText.Line(ReviewText.Favorite, p.Favorite ? "1" : "0"),
        ReviewText.Line(ReviewText.Tags, tags.Count == 0 ? null : Names(tags, TagNameLocal)),
        ReviewText.Line(ReviewText.Collections, collections.Count == 0 ? null : Names(collections, CollectionName)),
        ReviewText.Line(ReviewText.Size, ReviewText.Bytes(p.SizeBytes)),
        ReviewText.Line(ReviewText.Added, DateTimeOffset.FromUnixTimeMilliseconds(Math.Clamp(p.AddedUtcMs, 0, 253_402_300_799_999)).ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture)),
        details,
    ]);

    internal static string Invariant(long value) => value.ToString(CultureInfo.InvariantCulture);
}
