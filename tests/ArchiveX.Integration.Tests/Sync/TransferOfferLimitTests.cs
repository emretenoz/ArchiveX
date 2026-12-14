using System.Text.Json;
using ArchiveX.Application.Sync;
using ArchiveX.Infrastructure.Sync.Lan;

namespace ArchiveX.Integration.Tests.Sync;

/// <summary>
/// Check #2 (CHECK2-008): a paired peer's transfer offer whose sizes would overflow a sum is refused as a protocol error, before the app
/// (approval prompt, progress, free-space check) ever adds the sizes up.
/// </summary>
public class TransferOfferLimitTests
{
    private static JsonElement Offer(Guid transferId, IReadOnlyList<TransferFileInfo> files, string? planSha = null) =>
        JsonSerializer.SerializeToElement(new
        {
            transferId,
            planSha256 = planSha ?? LanSyncService.PlanHash(transferId, files),
            files = files.Select(f => new { idx = f.Index, name = f.Name, size = f.SizeBytes, sha256 = f.Sha256 }).ToArray(),
        });

    private static List<TransferFileInfo> Files(int count, long size) =>
        [.. Enumerable.Range(0, count).Select(i => new TransferFileInfo(i, null, $"dosya-{i}.bin", size, new string('a', 64)))];

    [Fact]
    public void A_valid_offer_is_accepted()
    {
        var id = Guid.NewGuid();
        var files = Files(3, 1_000);
        var parsed = LanSyncService.ParseOfferFiles(Offer(id, files), id, LanSyncService.PlanHash(id, files));
        Assert.Equal(3, parsed.Count);
    }

    [Fact]
    public void Five_files_of_two_to_the_61_bytes_are_refused_not_summed()
    {
        var id = Guid.NewGuid();
        var files = Files(5, (1L << 61) - 1); // the audit's case: each exactly at the old per-file bound (long.MaxValue / 4); the checked total overflows
        var offer = Offer(id, files);
        Assert.Throws<LanProtocolException>(() => LanSyncService.ParseOfferFiles(offer, id, LanSyncService.PlanHash(id, files)));
    }

    [Theory]
    [InlineData(1, LanSyncService.MaxTransferBytes + 1)] // one file over the limit
    [InlineData(2, (LanSyncService.MaxTransferBytes / 2) + 1)] // each allowed, the total is not
    public void Offers_over_the_size_limit_are_refused(int count, long size)
    {
        var id = Guid.NewGuid();
        var files = Files(count, size);
        var offer = Offer(id, files);
        Assert.Throws<LanProtocolException>(() => LanSyncService.ParseOfferFiles(offer, id, LanSyncService.PlanHash(id, files)));
    }

    [Fact]
    public void An_offer_exactly_at_the_limit_is_accepted_and_its_total_does_not_overflow()
    {
        var id = Guid.NewGuid();
        var files = Files(2, LanSyncService.MaxTransferBytes / 2);
        var parsed = LanSyncService.ParseOfferFiles(Offer(id, files), id, LanSyncService.PlanHash(id, files));
        Assert.Equal(LanSyncService.MaxTransferBytes, parsed.Sum(f => f.SizeBytes));
    }
}
