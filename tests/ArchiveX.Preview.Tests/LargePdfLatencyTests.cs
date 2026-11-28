using System.Diagnostics;
using ArchiveX.Application.Preview;
using ArchiveX.Preview.Pdf;
using ArchiveX.Preview.Tests.Fixtures;
using ArchiveX.Preview.Tests.Security;
using ArchiveX.Tests.Support;

namespace ArchiveX.Preview.Tests;

/// <summary>
/// A 1,500-page PDF opens and renders its last page within 10 s, in-process and through the decoder worker (Phase 5, 13.1).
/// </summary>
/// <remarks>
/// Moved out of <see cref="PdfPreviewTests"/> into the serial collection (ADR-150): in the parallel phase of a full solution
/// run (seven test processes on the development machine's 12 logical processors) this wall-clock check took 8–15 s and
/// failed, against 0.7–1.0 s alone. Running it alone in its process keeps the 10 s budget unchanged and meaningful.
/// </remarks>
[Collection(nameof(SerialDecoderTests))]
public sealed class LargePdfLatencyTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private static readonly Preview.Isolation.MediaWorkerPool Pool = new(new Preview.Isolation.MediaWorkerOptions());

    [Fact]
    public Task Large_documents_open_quickly_and_render_any_page_in_process() =>
        OpenAndRenderLastPageAsync(new PdfPreviewProvider(PreviewLimits.Default));

    [Fact]
    public Task Large_documents_open_quickly_and_render_any_page_through_the_worker() =>
        OpenAndRenderLastPageAsync(new Preview.Isolation.IsolatedPdfProvider(Pool, PreviewLimits.Default));

    private static async Task OpenAndRenderLastPageAsync(IPreviewProvider provider)
    {
        using var dir = new TestDirectory();
        var source = TestSources.For(Synthetic.Write(dir.Combine("large.pdf"), Synthetic.Pdf(1500)));
        var type = await TestSources.TypeOfAsync(source);

        var watch = Stopwatch.StartNew();
        await using var session = (IPdfPreviewSession)await provider.OpenAsync(source, type, PreviewOptions.Default, Ct);
        var open = watch.Elapsed;
        var page = await session.RenderPageAsync(1499, 0.5, Ct);
        var total = watch.Elapsed;

        Assert.Equal(1500, session.PageCount);
        Assert.True(page.Width > 0);
        Assert.True(total < TimeSpan.FromSeconds(10), $"open {open.TotalMilliseconds:0} ms, last page {total.TotalMilliseconds:0} ms");
        TestContext.Current.SendDiagnosticMessage($"1500-page PDF: open {open.TotalMilliseconds:0} ms, open+render last page {total.TotalMilliseconds:0} ms");
    }
}
