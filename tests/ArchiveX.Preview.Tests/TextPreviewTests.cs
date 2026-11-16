using System.Text;
using ArchiveX.Application.Preview;
using ArchiveX.Preview.Tests.Fixtures;
using ArchiveX.Preview.Text;
using ArchiveX.Tests.Support;

namespace ArchiveX.Preview.Tests;

public class TextPreviewTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private static async Task<ITextPreviewSession> OpenAsync(string path, PreviewLimits? limits = null)
    {
        var source = TestSources.For(path);
        var type = await TestSources.TypeOfAsync(source);
        var provider = new TextPreviewProvider(limits ?? PreviewLimits.Default);
        Assert.True(provider.CanHandle(type), $"not text: {type.Format}");
        return (ITextPreviewSession)await provider.OpenAsync(source, type, PreviewOptions.Default, Ct);
    }

    static TextPreviewTests() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static TheoryData<string, byte[], string> Encodings()
    {
        const string text = "Şubat ayı – İstanbul’da ılık bir gün 🌤\nİkinci satır";
        return new TheoryData<string, byte[], string>
        {
            { "utf-8", Encoding.UTF8.GetBytes(text), "utf-8" },
            { "utf-8 BOM", [.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes(text)], "utf-8 (BOM)" },
            { "utf-16 LE BOM", [.. Encoding.Unicode.Preamble, .. Encoding.Unicode.GetBytes(text)], "utf-16 (BOM)" },
            { "utf-16 BE BOM", [.. Encoding.BigEndianUnicode.Preamble, .. Encoding.BigEndianUnicode.GetBytes(text)], "utf-16BE (BOM)" },
            { "utf-16 LE", Encoding.Unicode.GetBytes(text), "utf-16" },
            { "utf-32 LE BOM", [.. Encoding.UTF32.Preamble, .. Encoding.UTF32.GetBytes(text)], "utf-32 (BOM)" },
        };
    }

    [Theory]
    [MemberData(nameof(Encodings))]
    public async Task Decodes_unicode_encodings_exactly(string name, byte[] bytes, string expectedEncoding)
    {
        using var dir = new TestDirectory();
        var path = Synthetic.Write(dir.Combine(name.Replace(' ', '_') + ".txt"), bytes);

        await using var session = await OpenAsync(path);

        Assert.Equal(expectedEncoding, session.EncodingName);
        Assert.False(session.EncodingIsFallback);
        Assert.Equal(["Şubat ayı – İstanbul’da ılık bir gün 🌤", "İkinci satır"], session.Lines.Select(l => l.Text));
        Assert.True(session.IsComplete);
    }

    [Fact]
    public async Task Legacy_text_uses_an_explicit_reported_fallback()
    {
        using var dir = new TestDirectory();
        var path = Synthetic.Write(dir.Combine("legacy.txt"), Encoding.GetEncoding(1254).GetBytes("Şubat ığdır\n"));

        await using var session = await OpenAsync(path);

        Assert.True(session.EncodingIsFallback);
        Assert.EndsWith("(assumed)", session.EncodingName, StringComparison.Ordinal);
        Assert.Single(session.Lines);
    }

    [Fact]
    public async Task Handles_every_line_ending()
    {
        using var dir = new TestDirectory();
        var path = Synthetic.Write(dir.Combine("endings.txt"), Encoding.UTF8.GetBytes("a\r\nb\nc\rd\r\n\r\ne"));

        await using var session = await OpenAsync(path);

        Assert.Equal(["a", "b", "c", "d", "", "e"], session.Lines.Select(l => l.Text));
        Assert.Equal([1, 2, 3, 4, 5, 6], session.Lines.Select(l => l.Number));
    }

    [Fact]
    public async Task Very_long_lines_become_continuation_lines_without_splitting_characters()
    {
        using var dir = new TestDirectory();
        var line = string.Concat(Enumerable.Repeat("x🌤", 300)); // 900 UTF-16 units
        var path = Synthetic.Write(dir.Combine("long.json"), Encoding.UTF8.GetBytes(line + "\nend"));

        await using var session = await OpenAsync(path, PreviewLimits.Default with { TextMaxLineLength = 100 });

        var first = session.Lines.TakeWhile(l => l.Number == 1).ToList();
        Assert.True(first.Count > 1);
        Assert.False(first[0].IsContinuation);
        Assert.All(first.Skip(1), l => Assert.True(l.IsContinuation));
        Assert.Equal(line, string.Concat(first.Select(l => l.Text)));
        Assert.All(first, l => Assert.False(char.IsHighSurrogate(l.Text[^1])));
        Assert.Equal("end", session.Lines[^1].Text);
        Assert.Equal(2, session.Lines[^1].Number);
    }

    [Fact]
    public async Task Large_files_load_in_chunks_up_to_the_memory_limit()
    {
        using var dir = new TestDirectory();
        var path = dir.Combine("big.log");
        var lineBytes = Encoding.UTF8.GetBytes("2026-11-16 09:00:00 INFO ışık log satırı numarası 0000000\n");
        await using (var file = File.Create(path))
        {
            for (var i = 0; i < 64 * 1024 * 1024 / lineBytes.Length; i++)
            {
                file.Write(lineBytes);
            }
        }

        var limits = PreviewLimits.Default with { TextChunkBytes = 512 * 1024, TextMaxBytes = 2 * 1024 * 1024 };
        await using var session = await OpenAsync(path, limits);

        Assert.False(session.IsComplete);
        Assert.InRange(session.BytesLoaded, 512 * 1024 - 1, 512 * 1024);
        var firstChunkLines = session.Lines.Count;
        while (await session.LoadMoreAsync(Ct) > 0)
        {
        }

        Assert.True(session.LimitReached);
        Assert.False(session.IsComplete);
        Assert.Equal(2 * 1024 * 1024, session.BytesLoaded);
        Assert.Equal(64L * 1024 * 1024 / lineBytes.Length * lineBytes.Length, session.TotalBytes);
        Assert.True(session.Lines.Count > firstChunkLines * 3);

        // Only the loaded part is held (64 MiB file, 2 MiB limit): the text in memory is bounded by the bytes read.
        // (Process-wide allocation counters are not used: tests run in parallel.)
        Assert.True(session.Lines.Sum(l => (long)l.Text.Length) <= limits.TextMaxBytes);

        // At the limit the handle is released even though the session is still open.
        Assert.True(PreviewHost.IsUnlocked(path));
    }

    [Fact]
    public async Task Open_session_never_blocks_other_programs_and_releases_the_handle_on_dispose()
    {
        using var dir = new TestDirectory();
        var path = Synthetic.Write(dir.Combine("notes.txt"), Encoding.UTF8.GetBytes(new string('a', 3 * 1024 * 1024)));
        var limits = PreviewLimits.Default with { TextChunkBytes = 1024 * 1024 };

        var session = await OpenAsync(path, limits);
        Assert.False(session.IsComplete);
        Assert.False(PreviewHost.IsUnlocked(path)); // the handle for the next chunk is open...

        // ...but shared: another program can still write the file.
        using (var writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        {
            Assert.True(writer.CanWrite);
        }

        await session.DisposeAsync();
        Assert.True(PreviewHost.IsUnlocked(path));
    }

    [Fact]
    public async Task A_file_changed_between_chunks_is_reported_not_mixed()
    {
        using var dir = new TestDirectory();
        var path = Synthetic.Write(dir.Combine("changing.txt"), Encoding.UTF8.GetBytes(string.Join('\n', Enumerable.Repeat("line", 400_000))));
        await using var session = await OpenAsync(path, PreviewLimits.Default with { TextChunkBytes = 64 * 1024 });

        using (var writer = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
        {
            writer.Write("appended"u8);
        }

        var ex = await Assert.ThrowsAsync<PreviewException>(() => session.LoadMoreAsync(Ct));
        Assert.Equal(PreviewFailure.ChangedDuringRead, ex.Reason);
    }

    [Fact]
    public async Task Empty_files_open_with_no_lines()
    {
        using var dir = new TestDirectory();
        var path = Synthetic.Write(dir.Combine("empty.txt"), []);

        await using var session = await OpenAsync(path);

        Assert.Empty(session.Lines);
        Assert.True(session.IsComplete);
    }

    [Fact]
    public async Task Html_and_markdown_are_shown_as_source_never_rendered()
    {
        using var dir = new TestDirectory();
        const string html = "<html><body><script>alert('x')</script><img src=x onerror=alert(1)></body></html>";
        var path = Synthetic.Write(dir.Combine("page.html"), Encoding.UTF8.GetBytes(html));

        await using var session = await OpenAsync(path);

        Assert.Equal(TextLanguage.Html, session.Language);
        Assert.Equal(html, session.Lines.Single().Text);
    }

    [Fact]
    public async Task Syntax_state_carries_block_comments_across_lines()
    {
        using var dir = new TestDirectory();
        var path = Synthetic.Write(dir.Combine("code.cs"), Encoding.UTF8.GetBytes("int a; /* start\nstill comment\nend */ int b;"));

        await using var session = await OpenAsync(path);

        Assert.Equal(TextLanguage.CSharp, session.Language);
        Assert.Equal(0, session.Lines[0].SyntaxState);
        Assert.NotEqual(0, session.Lines[1].SyntaxState);
        var tokens = new List<SyntaxToken>();
        var state = session.Lines[1].SyntaxState;
        SyntaxTokenizer.Tokenize(session.Lines[1].Text, session.Language, ref state, tokens);
        Assert.Equal(TokenKind.Comment, Assert.Single(tokens).Kind);
    }
}
