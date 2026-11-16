using System.Security.Cryptography;
using ArchiveX.Storage.Hashing;
using ArchiveX.Tests.Support;

namespace ArchiveX.Integration.Tests;

public class Sha256ContentHasherTests
{
    private readonly Sha256ContentHasher _hasher = new();

    [Theory]
    [InlineData("", "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855")]
    [InlineData("abc", "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad")]
    public async Task Known_test_vectors(string input, string expected)
    {
        using var stream = new MemoryStream(System.Text.Encoding.ASCII.GetBytes(input));

        var hash = await _hasher.ComputeAsync(stream, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(expected, hash.Value);
    }

    [Fact]
    public async Task File_spanning_multiple_buffers_matches_reference_and_reports_progress()
    {
        using var dir = new TestDirectory();
        var path = dir.Combine("multi-buffer.bin");
        var data = new byte[(Sha256ContentHasher.BufferSize * 3) + 12345];
        new Random(42).NextBytes(data);
        await File.WriteAllBytesAsync(path, data, TestContext.Current.CancellationToken);

        var reports = new List<long>();
        var progress = new SynchronousProgress(reports.Add);

        var hash = await _hasher.ComputeFileAsync(path, progress, TestContext.Current.CancellationToken);

        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(data)), hash.Value);
        Assert.Equal(data.Length, reports[^1]);
        Assert.True(reports.Count >= 4);
        Assert.Equal(reports.Order(), reports);
    }

    [Fact]
    public async Task Hashing_does_not_modify_the_source_file()
    {
        using var dir = new TestDirectory();
        var path = dir.Combine("source.txt");
        await File.WriteAllTextAsync(path, "original content", TestContext.Current.CancellationToken);
        var before = File.GetLastWriteTimeUtc(path);

        await _hasher.ComputeFileAsync(path, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("original content", await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));
        Assert.Equal(before, File.GetLastWriteTimeUtc(path));
    }

    [Fact]
    public async Task Unicode_file_names_are_supported()
    {
        using var dir = new TestDirectory();
        var path = dir.Combine("Çalışma ğüşiöç 文档 📁.txt");
        await File.WriteAllTextAsync(path, "abc", TestContext.Current.CancellationToken);

        var hash = await _hasher.ComputeFileAsync(path, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", hash.Value);
    }

    [Fact]
    public async Task Cancellation_is_honored()
    {
        using var stream = new MemoryStream(new byte[Sha256ContentHasher.BufferSize * 2]);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _hasher.ComputeAsync(stream, cancellationToken: cts.Token));
    }

    [Fact]
    public async Task Missing_file_throws_FileNotFoundException()
    {
        using var dir = new TestDirectory();

        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            _hasher.ComputeFileAsync(dir.Combine("does-not-exist.bin"), cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task File_open_for_writing_by_another_handle_is_rejected()
    {
        using var dir = new TestDirectory();
        var path = dir.Combine("locked.bin");
        await using var writer = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        writer.WriteByte(1);

        await Assert.ThrowsAsync<IOException>(() =>
            _hasher.ComputeFileAsync(path, cancellationToken: TestContext.Current.CancellationToken));
    }

    /// <summary>Progress&lt;T&gt; posts asynchronously; this invokes inline so assertions are deterministic.</summary>
    private sealed class SynchronousProgress(Action<long> handler) : IProgress<long>
    {
        public void Report(long value) => handler(value);
    }
}
