using System.Globalization;
using ArchiveX.Application.Preview;
using ArchiveX.Infrastructure.Persistence;

namespace ArchiveX.Infrastructure.Catalog;

/// <summary>
/// Extracted media facts in the existing <c>Metadata</c> key/value table (no migration needed). Only keys starting
/// with <c>media.</c> are read or written; <c>content.text</c> (search content) is never touched, so the full-text
/// index does not need updating.
/// </summary>
public sealed class SqliteItemMetadataStore : IItemMetadataStore
{
    private const string IdentityKey = "media.@identity";
    private const string RecordedKey = "media.@recorded_utc";

    private readonly SqliteExecutor _db;

    public SqliteItemMetadataStore(SqliteExecutor db) => _db = db ?? throw new ArgumentNullException(nameof(db));

    public Task<RecordedMediaFacts?> GetMediaFactsAsync(Guid itemId, CancellationToken cancellationToken = default) =>
        _db.ReadAsync(
            c =>
            {
                var values = new Dictionary<string, string>(StringComparer.Ordinal);
                using (var command = c.Command(null,
                    "SELECT key, value FROM Metadata WHERE item_id = $id AND key >= 'media.' AND key < 'media/' AND value IS NOT NULL",
                    ("$id", itemId.ToDb())))
                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        values[reader.GetString(0)] = reader.GetString(1);
                    }
                }

                if (!values.TryGetValue(IdentityKey, out var identity)
                    || !values.TryGetValue(RecordedKey, out var recordedText)
                    || !long.TryParse(recordedText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var recorded))
                {
                    return (RecordedMediaFacts?)null;
                }

                return new RecordedMediaFacts(MediaFacts.FromKeyValues(values), identity, recorded.ToTime());
            },
            cancellationToken);

    public Task<int?> GetOriginZoneAsync(Guid itemId, CancellationToken cancellationToken = default) =>
        _db.ReadAsync(
            c => int.TryParse(
                    c.Scalar<string>(null, "SELECT value FROM Metadata WHERE item_id = $id AND key = $k",
                        ("$id", itemId.ToDb()), ("$k", Application.Security.ZoneIdentifier.MetadataKey)),
                    NumberStyles.None, CultureInfo.InvariantCulture, out var zone) && zone is >= 0 and <= 4
                ? zone
                : (int?)null,
            cancellationToken);

    public Task RecordMediaFactsAsync(Guid itemId, MediaFacts facts, string contentIdentity, DateTimeOffset recordedUtc, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentIdentity);
        var values = facts.ToKeyValues();
        return _db.WriteAsync(
            (c, tx) =>
            {
                var id = itemId.ToDb();
                if (c.Scalar<long>(tx, "SELECT count(*) FROM LibraryItems WHERE id = $id", ("$id", id)) == 0)
                {
                    return; // the item was removed meanwhile; nothing to record
                }

                c.Execute(tx, "DELETE FROM Metadata WHERE item_id = $id AND key >= 'media.' AND key < 'media/'", ("$id", id));
                foreach (var (key, value) in values)
                {
                    Insert(key, value);
                }

                Insert(IdentityKey, contentIdentity);
                Insert(RecordedKey, recordedUtc.ToDb().ToString(CultureInfo.InvariantCulture));

                void Insert(string key, string value) =>
                    c.Execute(tx, "INSERT INTO Metadata (item_id, key, value) VALUES ($id, $k, $v)", ("$id", id), ("$k", key), ("$v", value));
            },
            cancellationToken);
    }
}
