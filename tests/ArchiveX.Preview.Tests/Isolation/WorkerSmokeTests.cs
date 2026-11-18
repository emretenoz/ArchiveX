using ArchiveX.Application.Preview;
using ArchiveX.Domain.Library;
using ArchiveX.Preview.Isolation;
using ArchiveX.Preview.Tests.Fixtures;
using ArchiveX.Tests.Support;

namespace ArchiveX.Preview.Tests.Isolation;

public class WorkerSmokeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_real_worker_process_decodes_a_thumbnail(bool low)
    {
        using var dir = new TestDirectory();
        var source = TestSources.For(Synthetic.Write(dir.Combine("a.png"), await Synthetic.PngAsync(300, 200)), StorageKind.Referenced);
        var type = await TestSources.TypeOfAsync(source);
        using var pool = new MediaWorkerPool(new MediaWorkerOptions { LowIntegrity = low, StartTimeout = TimeSpan.FromSeconds(8) });

        var response = await pool.ExecuteAsync(WorkerOperation.ImageThumbnail, source, type, PreviewLimits.Default, 96, 96 * 96, TimeSpan.FromSeconds(15), false, Ct);

        var image = Assert.Single(response.Images);
        Assert.Equal((96, 64), (image.Width, image.Height));
        TestContext.Current.TestOutputHelper?.WriteLine(pool.Statistics.ToString());
        Assert.NotNull(pool.Statistics.Restrictions);
    }
}
