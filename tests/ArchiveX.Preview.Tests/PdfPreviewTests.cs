using System.Diagnostics;
using ArchiveX.Application.Preview;
using ArchiveX.Preview.Pdf;
using ArchiveX.Preview.Tests.Fixtures;
using ArchiveX.Tests.Support;

namespace ArchiveX.Preview.Tests;

public class PdfPreviewTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    public PdfPreviewTests()
        : this(new PdfPreviewProvider(PreviewLimits.Default), holdsFile: true)
    {
    }

    protected PdfPreviewTests(IPreviewProvider provider, bool holdsFile)
    {
        Provider = new PdfUnderTest(provider);
        HoldsFile = holdsFile;
    }

    /// <summary>The in-process renderer keeps the file open while a session is open; the worker-backed one does not (Phase 13.1).</summary>
    private bool HoldsFile { get; }

    private PdfUnderTest Provider { get; }

    private static async Task<(PreviewSource Source, FileTypeInfo Type)> FileAsync(TestDirectory dir, string name, byte[] bytes)
    {
        var source = TestSources.For(Synthetic.Write(dir.Combine(name), bytes));
        return (source, await TestSources.TypeOfAsync(source));
    }

    [Fact]
    public async Task Renders_pages_at_the_requested_scale()
    {
        using var dir = new TestDirectory();
        var (source, type) = await FileAsync(dir, "doc.pdf", Synthetic.Pdf(3));

        await using var session = (IPdfPreviewSession)await Provider.OpenAsync(source, type, PreviewOptions.Default, Ct);

        Assert.Equal(3, session.PageCount);
        Assert.Equal(3, session.Facts.PageCount);
        var (width, height) = session.GetPageSize(2);
        Assert.Equal(816, width, 1.0);   // 612 pt at 96 DPI
        Assert.Equal(1056, height, 1.0); // 792 pt at 96 DPI

        var page = await session.RenderPageAsync(1, 0.5, Ct);
        Assert.InRange(page.Width, 407, 409);
        Assert.InRange(page.Height, 527, 529);

        // White background with the teal square drawn by the content stream.
        var px = page.Pixels.ToArray();
        Assert.Equal(255, px[0]);
        Assert.Contains(Enumerable.Range(0, page.Width * page.Height), i => px[(i * 4) + 2] < 40 && px[(i * 4) + 1] > 120);
    }

    [Fact]
    public async Task Renders_are_kept_within_the_pixel_budget()
    {
        using var dir = new TestDirectory();
        var (source, type) = await FileAsync(dir, "doc.pdf", Synthetic.Pdf(1));
        var limits = PreviewLimits.Default with { PreviewMaxPixels = 1_000_000 };

        await using var session = (IPdfPreviewSession)await new PdfPreviewProvider(limits).OpenAsync(source, type, PreviewOptions.Default, Ct);
        var page = await session.RenderPageAsync(0, 20, Ct); // 16320 × 21120 requested

        Assert.True((long)page.Width * page.Height <= 1_000_000);
        Assert.InRange(page.Width / (double)page.Height, 0.76, 0.78);
    }

    [Fact]
    public async Task First_page_thumbnail()
    {
        using var dir = new TestDirectory();
        var (source, type) = await FileAsync(dir, "doc.pdf", Synthetic.Pdf(2));

        var thumb = await Provider.CreateThumbnailAsync(source, type, 96, Ct);

        Assert.InRange(Math.Max(thumb.Width, thumb.Height), 95, 96);
        Assert.True(PreviewHost.IsUnlocked(source.Path));
    }

    [Fact]
    public async Task Password_protected_documents_need_the_password()
    {
        using var dir = new TestDirectory();
        var (source, type) = await FileAsync(dir, "secret.pdf", Synthetic.Pdf(2, userPassword: "Acik-Sesam-2026"));

        var required = await Assert.ThrowsAsync<PreviewException>(() => Provider.OpenAsync(source, type, PreviewOptions.Default, Ct));
        Assert.Equal(PreviewFailure.PasswordRequired, required.Reason);
        Assert.DoesNotContain("Acik-Sesam-2026", required.Message, StringComparison.Ordinal);

        var wrong = await Assert.ThrowsAsync<PreviewException>(() =>
            Provider.OpenAsync(source, type, PreviewOptions.Default with { Password = "wrong" }, Ct));
        Assert.Equal(PreviewFailure.PasswordIncorrect, wrong.Reason);
        Assert.DoesNotContain("wrong", wrong.Message, StringComparison.Ordinal);
        Assert.True(PreviewHost.IsUnlocked(source.Path));

        await using var session = (IPdfPreviewSession)await Provider.OpenAsync(source, type, PreviewOptions.Default with { Password = "Acik-Sesam-2026" }, Ct);
        Assert.Equal(2, session.PageCount);
        var page = await session.RenderPageAsync(0, 0.25, Ct);
        Assert.True(page.Width > 0);
    }

    [Fact]
    public async Task Protected_documents_have_no_thumbnail_and_are_not_bypassed()
    {
        using var dir = new TestDirectory();
        var (source, type) = await FileAsync(dir, "secret.pdf", Synthetic.Pdf(1, userPassword: "pw"));

        var ex = await Assert.ThrowsAsync<PreviewException>(() => Provider.CreateThumbnailAsync(source, type, 96, Ct));
        Assert.Equal(PreviewFailure.PasswordRequired, ex.Reason);
    }

    public static TheoryData<string> CorruptKinds() => ["truncated", "garbage"];

    [Theory]
    [MemberData(nameof(CorruptKinds))]
    public async Task Corrupt_documents_fail_cleanly(string kind)
    {
        using var dir = new TestDirectory();
        var pdf = Synthetic.Pdf(2);
        var bytes = kind == "truncated" ? Synthetic.Truncate(pdf, pdf.Length / 3) : Synthetic.Garbage(50_000, "%PDF-1.4\n"u8.ToArray());
        var (source, type) = await FileAsync(dir, "broken.pdf", bytes);

        var ex = await Record.ExceptionAsync(async () =>
        {
            await using var session = (IPdfPreviewSession)await Provider.OpenAsync(source, type, PreviewOptions.Default, Ct);
            await session.RenderPageAsync(0, 0.25, Ct);
        });

        // Windows.Data.Pdf may repair a truncated file; when it cannot, the failure is a PreviewException, never a crash.
        if (ex is not null)
        {
            Assert.IsType<PreviewException>(ex);
        }

        Assert.True(PreviewHost.IsUnlocked(source.Path));
    }

    [Fact]
    public async Task Large_documents_open_quickly_and_render_any_page()
    {
        using var dir = new TestDirectory();
        var (source, type) = await FileAsync(dir, "large.pdf", Synthetic.Pdf(1500));

        var watch = Stopwatch.StartNew();
        await using var session = (IPdfPreviewSession)await Provider.OpenAsync(source, type, PreviewOptions.Default, Ct);
        var open = watch.Elapsed;
        var page = await session.RenderPageAsync(1499, 0.5, Ct);
        var total = watch.Elapsed;

        Assert.Equal(1500, session.PageCount);
        Assert.True(page.Width > 0);
        Assert.True(total < TimeSpan.FromSeconds(10), $"open {open.TotalMilliseconds:0} ms, last page {total.TotalMilliseconds:0} ms");
        TestContext.Current.SendDiagnosticMessage($"1500-page PDF: open {open.TotalMilliseconds:0} ms, open+render last page {total.TotalMilliseconds:0} ms");
    }

    [Fact]
    public async Task Rendering_can_be_cancelled_and_dispose_releases_the_file()
    {
        using var dir = new TestDirectory();
        var (source, type) = await FileAsync(dir, "doc.pdf", Synthetic.Pdf(2));
        var session = (IPdfPreviewSession)await Provider.OpenAsync(source, type, PreviewOptions.Default, Ct);
        Assert.Equal(!HoldsFile, PreviewHost.IsUnlocked(source.Path)); // the in-process renderer reads pages on demand

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.RenderPageAsync(0, 1, cts.Token));

        await session.DisposeAsync();
        Assert.True(PreviewHost.IsUnlocked(source.Path));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => session.RenderPageAsync(0, 1, Ct));
    }

    [Fact]
    public async Task Viewing_a_pdf_never_modifies_it()
    {
        using var dir = new TestDirectory();
        var (source, type) = await FileAsync(dir, "doc.pdf", Synthetic.Pdf(2, userPassword: "pw"));
        var before = PreviewHost.Snapshot(dir.Path);

        await using (var session = (IPdfPreviewSession)await Provider.OpenAsync(source, type, PreviewOptions.Default with { Password = "pw" }, Ct))
        {
            await session.RenderPageAsync(0, 1, Ct);
            await session.RenderPageAsync(1, 1, Ct);
        }

        Assert.Equal(before, PreviewHost.Snapshot(dir.Path));
    }
}

/// <summary>Both PDF providers behind one shape for the shared tests.</summary>
internal sealed class PdfUnderTest(IPreviewProvider provider)
{
    public Task<IPreviewSession> OpenAsync(PreviewSource source, FileTypeInfo type, PreviewOptions options, CancellationToken ct) =>
        provider.OpenAsync(source, type, options, ct);

    public Task<RasterImage> CreateThumbnailAsync(PreviewSource source, FileTypeInfo type, int maxEdge, CancellationToken ct) =>
        ((IThumbnailProvider)provider).CreateThumbnailAsync(source, type, maxEdge, ct);

    public Task<MediaFacts> ExtractFactsAsync(PreviewSource source, FileTypeInfo type, CancellationToken ct) =>
        provider.ExtractFactsAsync(source, type, ct);
}

/// <summary>Phase 13.1: the same PDF behaviour through the decoder worker process.</summary>
public sealed class IsolatedPdfPreviewTests : PdfPreviewTests
{
    private static readonly Preview.Isolation.MediaWorkerPool Pool = new(new Preview.Isolation.MediaWorkerOptions());

    public IsolatedPdfPreviewTests()
        : base(new Preview.Isolation.IsolatedPdfProvider(Pool, PreviewLimits.Default), holdsFile: false)
    {
    }
}
