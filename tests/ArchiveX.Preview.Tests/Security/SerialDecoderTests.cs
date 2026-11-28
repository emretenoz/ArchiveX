namespace ArchiveX.Preview.Tests.Security;

/// <summary>
/// Tests that feed hostile files to the Windows decoders run alone, after the parallel tests. On the CI runner the malformed
/// PDFs of the corpus kept Windows.Data.Pdf busy up to the 30 s operation timeout while
/// <c>PdfPreviewTests.Large_documents_open_quickly_and_render_any_page</c> measured its 10 s budget in parallel (open took
/// 26.9 s; GitHub Actions run 44060224801). Isolation keeps the timing test meaningful without loosening it.
/// Since ADR-150 the timing test itself (<c>LargePdfLatencyTests</c>) runs here too: the parallel phase of a full solution run
/// loaded the machine enough to push it past its budget.
/// </summary>
[CollectionDefinition(nameof(SerialDecoderTests), DisableParallelization = true)]
public sealed class SerialDecoderTests
{
}
