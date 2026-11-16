using ArchiveX.Application.Preview;
using ArchiveX.Preview.Text;

namespace ArchiveX.Preview.Tests;

public class SyntaxTokenizerTests
{
    private static List<(string Text, TokenKind Kind)> Tokens(string line, TextLanguage language, int state = 0)
    {
        var tokens = new List<SyntaxToken>();
        SyntaxTokenizer.Tokenize(line, language, ref state, tokens);
        return tokens.Select(t => (line.Substring(t.Start, t.Length), t.Kind)).ToList();
    }

    [Fact]
    public void CSharp_keywords_strings_numbers_and_comments()
    {
        var tokens = Tokens("public int x = 42; var s = \"a \\\" b\"; // done", TextLanguage.CSharp);

        Assert.Contains(("public", TokenKind.Keyword), tokens);
        Assert.Contains(("int", TokenKind.Keyword), tokens);
        Assert.Contains(("42", TokenKind.Number), tokens);
        Assert.Contains(("\"a \\\" b\"", TokenKind.StringLiteral), tokens);
        Assert.Contains(("// done", TokenKind.Comment), tokens);
        Assert.DoesNotContain(tokens, t => t.Text == "x");
    }

    [Fact]
    public void Block_comment_state_spans_lines()
    {
        var state = 0;
        SyntaxTokenizer.Tokenize("a /* open", TextLanguage.JavaScript, ref state, null);
        Assert.NotEqual(0, state);

        var tokens = Tokens("still */ return 1", TextLanguage.JavaScript, state);
        Assert.Equal(("still */", TokenKind.Comment), tokens[0]);
        Assert.Contains(("return", TokenKind.Keyword), tokens);
    }

    [Fact]
    public void Json_distinguishes_keys_from_values()
    {
        var tokens = Tokens("{ \"name\": \"ArchiveX\", \"count\": 3, \"ok\": true }", TextLanguage.Json);

        Assert.Contains(("\"name\"", TokenKind.Key), tokens);
        Assert.Contains(("\"ArchiveX\"", TokenKind.StringLiteral), tokens);
        Assert.Contains(("3", TokenKind.Number), tokens);
        Assert.Contains(("true", TokenKind.Keyword), tokens);
    }

    [Fact]
    public void Markup_tags_attributes_and_multiline_comments()
    {
        var tokens = Tokens("<a href=\"x.html\" class='c'>link</a>", TextLanguage.Html);
        Assert.Contains(("<a", TokenKind.Tag), tokens);
        Assert.Contains(("href", TokenKind.Key), tokens);
        Assert.Contains(("\"x.html\"", TokenKind.StringLiteral), tokens);
        Assert.Contains(("</a", TokenKind.Tag), tokens);
        Assert.DoesNotContain(tokens, t => t.Text == "link");

        var state = 0;
        SyntaxTokenizer.Tokenize("<!-- begin", TextLanguage.Xml, ref state, null);
        Assert.Equal(("still -->", TokenKind.Comment), Tokens("still --> <b>", TextLanguage.Xml, state)[0]);
    }

    [Fact]
    public void Python_triple_quoted_strings_span_lines()
    {
        var state = 0;
        SyntaxTokenizer.Tokenize("doc = \"\"\"first", TextLanguage.Python, ref state, null);
        Assert.NotEqual(0, state);
        var tokens = Tokens("last\"\"\" # note", TextLanguage.Python, state);
        Assert.Equal(("last\"\"\"", TokenKind.StringLiteral), tokens[0]);
        Assert.Contains(("# note", TokenKind.Comment), tokens);
    }

    [Fact]
    public void Markdown_headings_quotes_inline_code_and_fences()
    {
        Assert.Equal(TokenKind.Heading, Tokens("## Başlık", TextLanguage.Markdown).Single().Kind);
        Assert.Equal(TokenKind.Comment, Tokens("> alıntı", TextLanguage.Markdown).Single().Kind);
        Assert.Contains(("`code`", TokenKind.StringLiteral), Tokens("use `code` here", TextLanguage.Markdown));

        var state = 0;
        SyntaxTokenizer.Tokenize("```csharp", TextLanguage.Markdown, ref state, null);
        Assert.Equal(TokenKind.StringLiteral, Tokens("# not a heading inside a fence", TextLanguage.Markdown, state).Single().Kind);
    }

    [Fact]
    public void Ini_sections_keys_and_comments()
    {
        Assert.Equal(TokenKind.Tag, Tokens("[core]", TextLanguage.Ini).Single().Kind);
        Assert.Equal(TokenKind.Comment, Tokens("; comment", TextLanguage.Ini).Single().Kind);
        Assert.Equal([("indent_size ", TokenKind.Key), ("4", TokenKind.StringLiteral)], Tokens("indent_size = 4", TextLanguage.Ini));
    }

    [Fact]
    public void Plain_text_and_very_long_lines_are_not_colored()
    {
        Assert.Empty(Tokens("public static void Main", TextLanguage.Plain));
        Assert.Empty(Tokens("var " + new string('x', SyntaxTokenizer.MaxColoredLineLength), TextLanguage.CSharp));
    }

    [Fact]
    public void Unterminated_strings_end_at_the_line_end()
    {
        var tokens = Tokens("x = \"never closed", TextLanguage.CSharp);
        Assert.Equal(("\"never closed", TokenKind.StringLiteral), tokens[^1]);
    }

    [Theory]
    [InlineData("cs", TextLanguage.CSharp)]
    [InlineData("TS", TextLanguage.TypeScript)]
    [InlineData("json", TextLanguage.Json)]
    [InlineData("xaml", TextLanguage.Xml)]
    [InlineData("py", TextLanguage.Python)]
    [InlineData("yml", TextLanguage.Yaml)]
    [InlineData("log", TextLanguage.Plain)]
    [InlineData("unknownext", TextLanguage.Plain)]
    public void Languages_from_extensions(string extension, TextLanguage expected) =>
        Assert.Equal(expected, TextLanguages.FromExtension(extension));
}
