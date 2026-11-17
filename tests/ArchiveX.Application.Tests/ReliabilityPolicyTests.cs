using ArchiveX.Application.Diagnostics;
using ArchiveX.Application.Jobs;

namespace ArchiveX.Application.Tests;

public class ReliabilityPolicyTests
{
    [Theory]
    [InlineData(32, true, "io.locked")]
    [InlineData(33, true, "io.locked")]
    [InlineData(21, true, "io.device-unavailable")]
    [InlineData(112, false, "io.disk-full")]
    [InlineData(39, false, "io.disk-full")]
    [InlineData(5, false, "io.error")]
    public void IO_errors_are_classified_by_their_Win32_code(int win32, bool transient, string code)
    {
        var result = RetryPolicy.Classify(new IOException("x", unchecked((int)0x80070000) | win32));
        Assert.Equal(transient, result.Transient);
        Assert.Equal(code, result.Code);
    }

    [Fact]
    public void Access_denied_and_programming_errors_are_permanent()
    {
        Assert.False(RetryPolicy.Classify(new UnauthorizedAccessException()).Transient);
        Assert.False(RetryPolicy.Classify(new InvalidOperationException()).Transient);
        Assert.False(RetryPolicy.Classify(new FileNotFoundException()).Transient);
        Assert.True(RetryPolicy.Classify(new TimeoutException()).Transient);
        Assert.True(RetryPolicy.Classify(new JobFailedException("x", "y", transient: true)).Transient);
    }

    [Fact]
    public void Backoff_is_exponential_and_capped()
    {
        var b = TimeSpan.FromSeconds(2);
        var max = TimeSpan.FromMinutes(5);
        Assert.Equal(TimeSpan.FromSeconds(2), RetryPolicy.Backoff(1, b, max));
        Assert.Equal(TimeSpan.FromSeconds(4), RetryPolicy.Backoff(2, b, max));
        Assert.Equal(TimeSpan.FromSeconds(16), RetryPolicy.Backoff(4, b, max));
        Assert.Equal(max, RetryPolicy.Backoff(20, b, max));
        Assert.Equal(max, RetryPolicy.Backoff(1000, b, max));
        Assert.Equal(TimeSpan.Zero, RetryPolicy.Backoff(3, TimeSpan.Zero, max));
    }

    [Fact]
    public void Invalid_payloads_fail_permanently_instead_of_retrying()
    {
        var ex = Assert.Throws<JobFailedException>(() => JobJson.Deserialize<FolderScanPayload>("{not json", "payload"));
        Assert.False(ex.Transient);
        Assert.Throws<JobFailedException>(() => JobJson.Deserialize<FolderScanPayload>(null, "payload"));
    }

    private static DiagnosticRedactor Redactor(bool absolute = false) => new(
        [(@"C:\Users\Ayşe\AppData\Local\ArchiveX", "<data>"), (@"D:\Vault", "<vault>"), (@"E:\Fotoğraflar", "<source-1>"), (@"C:\Users\Ayşe", "%USERPROFILE%")],
        absolute, "Ayşe");

    [Fact]
    public void Known_roots_become_placeholders_and_other_paths_are_removed()
    {
        var r = Redactor();
        Assert.Equal(@"<data>\library\archivex.db", r.Redact(@"C:\Users\Ayşe\AppData\Local\ArchiveX\library\archivex.db"));
        // Phase 9 (ADR-068): nothing the user named below a referenced folder survives redaction.
        Assert.Equal(@"Copy of '<source-1>\<path>' failed", r.Redact(@"Copy of 'E:\Fotoğraflar\2026\tapu.pdf' failed"));
        Assert.Equal(@"Access to the path '<path>' is denied.", r.Redact(@"Access to the path 'F:\Gizli\maaş bordrosu.xlsx' is denied."));
        Assert.Equal(@"share '<path>'", r.Redact(@"share '\\nas\aile\vergi.pdf'"));
        Assert.Equal(@"%USERPROFILE%\Desktop", r.Redact(@"C:\Users\Ayşe\Desktop"));
        Assert.Equal("user <user> logged", r.Redact("user Ayşe logged"));
        Assert.DoesNotContain("Ayşe", r.Redact(@"C:\Users\Ayşe\Documents\x.txt and Ayşe"));
    }

    [Theory]
    [InlineData("password=hunter2", "password=<redacted>")]
    [InlineData("Token: abc.def.ghi", "Token: <redacted>")]
    [InlineData("api_key=sk-12345", "api_key=<redacted>")]
    [InlineData("\"apiKey\":\"s3cr3t\"", "\"apiKey\":\"<redacted>\"")]
    [InlineData("Authorization: Bearer eyJhbGciOi.payload.sig", "Authorization: <redacted>")]
    [InlineData("header Bearer eyJhbGciOi", "header Bearer <redacted>")]
    public void Secrets_are_always_masked(string input, string expected)
    {
        Assert.Equal(expected, Redactor().Redact(input));
        Assert.Equal(expected, Redactor(absolute: true).Redact(input));
    }

    [Fact]
    public void Absolute_paths_are_kept_only_when_opted_in()
    {
        const string text = @"E:\Fotoğraflar\2026\tapu.pdf";
        Assert.Equal(text, Redactor(absolute: true).Redact(text));
        Assert.Equal(@"<source-1>\<path>", Redactor().Redact(text)); // Phase 9 (ADR-068)
    }
}
