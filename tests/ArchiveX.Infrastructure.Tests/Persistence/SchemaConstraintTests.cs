using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Infrastructure.Tests.Persistence;

/// <summary>
/// The schema itself must refuse invalid states, independent of the C# services
/// (defense in depth against bugs and manual edits).
/// </summary>
public class SchemaConstraintTests
{
    private const string Hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    private static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static void InsertItem(SqliteConnection c, string id) =>
        Exec(c, $"INSERT INTO LibraryItems (id, display_name, sort_name, added_utc, modified_utc) VALUES ('{id}', 'x', 'X', 0, 0)");

    [Fact]
    public async Task Location_for_unknown_item_is_rejected()
    {
        using var lib = await TestLibrary.CreateAsync();
        using var c = lib.Connections.Open();

        var ex = Assert.Throws<SqliteException>(() => Exec(c,
            "INSERT INTO FileLocations (id, item_id, kind, path, path_key, added_utc) VALUES ('l1', 'missing', 2, 'C:\\a', 'C:\\A', 0)"));
        Assert.Equal(787, ex.SqliteExtendedErrorCode);
    }

    [Theory]
    [InlineData("INSERT INTO FileLocations (id, item_id, kind, path, path_key, added_utc) VALUES ('l1', 'i1', 1, 'C:\\a', 'C:\\A', 0)")]
    [InlineData("INSERT INTO FileLocations (id, item_id, kind, added_utc) VALUES ('l1', 'i1', 2, 0)")]
    [InlineData("INSERT INTO FileLocations (id, item_id, kind, path, path_key, added_utc) VALUES ('l1', 'i1', 3, 'C:\\a', 'C:\\A', 0)")]
    public async Task Location_must_match_its_storage_kind(string sql)
    {
        using var lib = await TestLibrary.CreateAsync();
        using var c = lib.Connections.Open();
        InsertItem(c, "i1");

        Assert.Throws<SqliteException>(() => Exec(c, sql));
    }

    [Fact]
    public async Task Referenced_blob_cannot_be_deleted()
    {
        using var lib = await TestLibrary.CreateAsync();
        using var c = lib.Connections.Open();
        InsertItem(c, "i1");
        Exec(c, $"INSERT INTO ManagedBlobs (hash, size_bytes, relative_path, stored_utc) VALUES ('{Hash}', 1, 'blobs/x', 0)");
        Exec(c, $"INSERT INTO FileLocations (id, item_id, kind, blob_hash, added_utc) VALUES ('l1', 'i1', 1, '{Hash}', 0)");

        Assert.Throws<SqliteException>(() => Exec(c, $"DELETE FROM ManagedBlobs WHERE hash = '{Hash}'"));
    }

    [Fact]
    public async Task Blob_retained_by_a_version_cannot_be_deleted()
    {
        using var lib = await TestLibrary.CreateAsync();
        using var c = lib.Connections.Open();
        InsertItem(c, "i1");
        Exec(c, $"INSERT INTO ManagedBlobs (hash, size_bytes, relative_path, stored_utc) VALUES ('{Hash}', 1, 'blobs/x', 0)");
        Exec(c, $"INSERT INTO FileVersions (id, item_id, blob_hash, created_utc) VALUES ('v1', 'i1', '{Hash}', 0)");

        Assert.Throws<SqliteException>(() => Exec(c, $"DELETE FROM ManagedBlobs WHERE hash = '{Hash}'"));
    }

    [Fact]
    public async Task Item_with_locations_cannot_be_hard_deleted()
    {
        using var lib = await TestLibrary.CreateAsync();
        var item = await lib.AddReferencedAsync("keep.txt");
        using var c = lib.Connections.Open();

        Assert.Throws<SqliteException>(() => Exec(c, $"DELETE FROM LibraryItems WHERE id = '{item.Id:D}'"));
    }

    [Fact]
    public async Task Collection_cannot_be_its_own_parent()
    {
        using var lib = await TestLibrary.CreateAsync();
        using var c = lib.Connections.Open();

        Assert.Throws<SqliteException>(() => Exec(c,
            "INSERT INTO Collections (id, parent_id, name, created_utc, modified_utc) VALUES ('c1', 'c1', 'x', 0, 0)"));
    }

    [Fact]
    public async Task Strict_tables_reject_wrong_types()
    {
        using var lib = await TestLibrary.CreateAsync();
        using var c = lib.Connections.Open();

        Assert.Throws<SqliteException>(() => Exec(c,
            "INSERT INTO LibraryItems (id, display_name, sort_name, size_bytes, added_utc, modified_utc) VALUES ('i9', 'x', 'X', 'big', 0, 0)"));
    }
}
