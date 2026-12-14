using ArchiveX.Application.Catalog;
using ArchiveX.Application.Sync;
using ArchiveX.Infrastructure.Catalog;
using ArchiveX.Tests.Support;

namespace ArchiveX.Integration.Tests.Sync;

/// <summary>
/// Check #2 (CHECK2-019): the item id carried by a transfer is the peer's claim. A received file joins that item only when its content is
/// proven or announced by the same peer; otherwise it becomes a new item and the existing item (tags, collections) is untouched.
/// </summary>
public class ReceivedFileAttachmentTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(TestLibrary Lib, Guid Item, Guid Transfer, Guid Peer)> SetupAsync(string localHash)
    {
        var lib = await TestLibrary.CreateAsync();
        var item = await lib.AddReferencedAsync("rapor.pdf", 1000);
        var location = Assert.Single(await lib.Catalog.GetLocationsAsync(item.Id, Ct));
        await using (var c = lib.Connections.Open())
        await using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "UPDATE FileLocations SET content_hash = $h WHERE id = $id";
            cmd.Parameters.AddWithValue("$h", localHash);
            cmd.Parameters.AddWithValue("$id", location.Id.ToString("D"));
            await cmd.ExecuteNonQueryAsync(Ct);
        }

        var peer = Guid.NewGuid();
        var transfer = Guid.NewGuid();
        await lib.Get<SqliteTransferStore>().CreateAsync(
            new TransferRecord(transfer, 1, peer, "Diğer PC", TransferState.Approved, new string('0', 64), lib.Directory.Combine("in"), 1, 1000, null,
                TestLibrary.Start, TestLibrary.Start, null, 0),
            [Row(item.Id, new string('b', 64))], Ct);
        return (lib, item.Id, transfer, peer);
    }

    private static TransferFileRow Row(Guid? item, string sha) => new(0, item, "rapor.pdf", 1000, sha, null, null, 0, TransferFileState.Verified, null, null);

    private static async Task<Guid> RegisterAsync(TestLibrary lib, Guid transfer, Guid item, string sha)
    {
        var path = lib.Directory.Combine("in", "rapor.pdf");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, new byte[1000], Ct);
        await lib.Get<SqliteTransferStore>().RegisterAsync(transfer, Row(item, sha), path, TestLibrary.Start, Ct);
        return (await lib.Catalog.FindByPathAsync(path, Ct))!.Id;
    }

    [Fact]
    public async Task A_file_with_different_content_does_not_join_the_item_the_peer_names()
    {
        var (lib, item, transfer, _) = await SetupAsync(new string('a', 64));
        using var _l = lib;
        var landed = await RegisterAsync(lib, transfer, item, new string('b', 64));
        Assert.NotEqual(item, landed);
        Assert.Single(await lib.Catalog.GetLocationsAsync(item, Ct)); // the existing item keeps exactly its own copy
    }

    [Fact]
    public async Task A_file_with_the_same_content_joins_the_named_item()
    {
        var hash = new string('c', 64);
        var (lib, item, transfer, _) = await SetupAsync(hash);
        using var _l = lib;
        Assert.Equal(item, await RegisterAsync(lib, transfer, item, hash));
        Assert.Equal(2, (await lib.Catalog.GetLocationsAsync(item, Ct)).Count);
    }
}
