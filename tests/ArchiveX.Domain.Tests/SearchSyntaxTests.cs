using ArchiveX.Domain.Library;
using ArchiveX.Domain.Search;

namespace ArchiveX.Domain.Tests;

public class SearchSyntaxTests
{
    // A fixed zone (UTC+3, no daylight saving) keeps date tests independent of the machine.
    private static readonly TimeZoneInfo Istanbul = TimeZoneInfo.CreateCustomTimeZone("Test+3", TimeSpan.FromHours(3), "Test+3", "Test+3");

    private static SearchExpression P(string text)
    {
        var result = SearchSyntax.Parse(text, Istanbul);
        Assert.True(result.Success, $"'{text}' failed: {result.Error}");
        return result.Expression!;
    }

    private static SearchSyntaxError E(string text)
    {
        var result = SearchSyntax.Parse(text, Istanbul);
        Assert.False(result.Success, $"'{text}' unexpectedly parsed as {result.Expression}");
        return result.Error!;
    }

    private static SearchExpression T(SearchField field, string text, SearchComparison c = SearchComparison.Contains) =>
        SearchExpression.Of(new SearchTerm(field, c) { Text = text });

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Empty_input_is_no_expression(string? text)
    {
        var result = SearchSyntax.Parse(text, Istanbul);
        Assert.True(result.Success);
        Assert.Null(result.Expression);
    }

    [Fact]
    public void Plain_words_are_text_terms_that_must_all_match()
    {
        Assert.Equal(SearchExpression.All(T(SearchField.Text, "rapor"), T(SearchField.Text, "2025")), P("rapor 2025"));
        Assert.Equal(T(SearchField.Text, "rapor"), P("rapor"));
    }

    [Fact]
    public void Lowercase_or_and_not_are_ordinary_words()
    {
        Assert.Equal(SearchExpression.All(T(SearchField.Text, "rock"), T(SearchField.Text, "or"), T(SearchField.Text, "roll")), P("rock or roll"));
        Assert.Equal(SearchExpression.All(T(SearchField.Text, "ve"), T(SearchField.Text, "not")), P("ve not"));
    }

    [Fact]
    public void And_binds_tighter_than_or_and_parentheses_group()
    {
        var a = T(SearchField.Text, "a");
        var b = T(SearchField.Text, "b");
        var c = T(SearchField.Text, "c");
        Assert.Equal(SearchExpression.Any(SearchExpression.All(a, b), c), P("a b OR c"));
        Assert.Equal(SearchExpression.Any(SearchExpression.All(a, b), c), P("a AND b OR c"));
        Assert.Equal(SearchExpression.All(a, SearchExpression.Any(b, c)), P("a (b OR c)"));
        Assert.Equal(SearchExpression.All(a, b, c), P("(a b) c"));
        Assert.Equal(SearchExpression.Any(a, b, c), P("a OR (b OR c)"));
    }

    [Fact]
    public void Turkish_keywords_work_in_capitals()
    {
        var a = T(SearchField.Text, "a");
        var b = T(SearchField.Text, "b");
        Assert.Equal(SearchExpression.Any(a, b), P("a VEYA b"));
        Assert.Equal(SearchExpression.All(a, b), P("a VE b"));
        Assert.Equal(SearchExpression.All(a, SearchExpression.Not(b)), P("a DEĞİL b"));
        Assert.Equal(SearchExpression.All(a, SearchExpression.Not(b)), P("a DEGIL b"));
    }

    [Fact]
    public void Not_and_minus_exclude()
    {
        var a = T(SearchField.Text, "a");
        var b = T(SearchField.Text, "b");
        Assert.Equal(SearchExpression.All(a, SearchExpression.Not(b)), P("a -b"));
        Assert.Equal(SearchExpression.All(a, SearchExpression.Not(b)), P("a NOT b"));
        Assert.Equal(SearchExpression.Not(SearchExpression.Any(a, b)), P("-(a OR b)"));
        Assert.Equal(SearchExpression.Not(SearchExpression.Not(a)), P("NOT -a"));
    }

    [Fact]
    public void Quoted_text_keeps_spaces_operators_and_doubled_quotes()
    {
        Assert.Equal(T(SearchField.Text, "rock OR roll"), P("\"rock OR roll\""));
        Assert.Equal(T(SearchField.Name, "yıllık \"rapor\""), P("name:\"yıllık \"\"rapor\"\"\""));
        Assert.Equal(T(SearchField.Text, "-x"), P("\"-x\""));
    }

    [Theory]
    [InlineData("name:rapor", SearchField.Name)]
    [InlineData("ad:rapor", SearchField.Name)]
    [InlineData("İsim:rapor", SearchField.Name)]
    [InlineData("path:rapor", SearchField.Path)]
    [InlineData("yol:rapor", SearchField.Path)]
    [InlineData("content:rapor", SearchField.Content)]
    [InlineData("içerik:rapor", SearchField.Content)]
    [InlineData("description:rapor", SearchField.Description)]
    [InlineData("açıklama:rapor", SearchField.Description)]
    [InlineData("text:rapor", SearchField.Text)]
    public void Text_fields_in_english_and_turkish(string text, SearchField field) =>
        Assert.Equal(T(field, "rapor"), P(text));

    [Fact]
    public void Path_values_keep_drive_colons()
    {
        Assert.Equal(T(SearchField.Path, @"C:\Arşiv\2025"), P(@"path:C:\Arşiv\2025"));
        Assert.Equal(T(SearchField.Text, @"C:\x"), P(@"C:\x"));
    }

    [Fact]
    public void Extension_is_lowercased_without_dot()
    {
        Assert.Equal(T(SearchField.Extension, "pdf", SearchComparison.Equals), P("ext:.PDF"));
        Assert.Equal(T(SearchField.Extension, "mp4", SearchComparison.Equals), P("uzantı:mp4"));
        Assert.Equal(SearchSyntaxErrorCode.InvalidValue, E("ext:p.df").Code);
        Assert.Equal(SearchSyntaxErrorCode.InvalidValue, E("ext>pdf").Code);
    }

    [Theory]
    [InlineData("type:image", FileKind.Image)]
    [InlineData("tür:resim", FileKind.Image)]
    [InlineData("type:video", FileKind.Video)]
    [InlineData("type:ses", FileKind.Audio)]
    [InlineData("type:belge", FileKind.Document)]
    [InlineData("kind:archive", FileKind.Archive)]
    [InlineData("type:diğer", FileKind.Other)]
    public void Kinds(string text, FileKind kind) =>
        Assert.Equal(SearchExpression.Of(new SearchTerm(SearchField.Kind, SearchComparison.Equals) { Number = (long)kind }), P(text));

    [Theory]
    [InlineData("size>10MB", SearchComparison.Greater, 10L * 1024 * 1024)]
    [InlineData("size>=1.5KB", SearchComparison.GreaterOrEqual, 1536L)]
    [InlineData("boyut<2,5gb", SearchComparison.Less, 2_684_354_560L)]
    [InlineData("size<=100", SearchComparison.LessOrEqual, 100L)]
    [InlineData("size:0", SearchComparison.Equals, 0L)]
    public void Sizes(string text, SearchComparison c, long bytes) =>
        Assert.Equal(SearchExpression.Of(new SearchTerm(SearchField.Size, c) { Number = bytes }), P(text));

    [Fact]
    public void Size_range_is_inclusive()
    {
        Assert.Equal(SearchExpression.All(
                SearchExpression.Of(new SearchTerm(SearchField.Size, SearchComparison.GreaterOrEqual) { Number = 1024 }),
                SearchExpression.Of(new SearchTerm(SearchField.Size, SearchComparison.LessOrEqual) { Number = 2048 })),
            P("size:1KB..2KB"));
        Assert.Equal(SearchSyntaxErrorCode.InvalidValue, E("size:2KB..1KB").Code);
        Assert.Equal(SearchSyntaxErrorCode.InvalidValue, E("size>huge").Code);
        Assert.Equal(SearchSyntaxErrorCode.InvalidValue, E("size>99999999999TB").Code);
    }

    [Fact]
    public void Dates_are_local_days_months_and_years()
    {
        // 2025-03-14 00:00 at UTC+3 is 2025-03-13 21:00 UTC.
        var start = new DateTimeOffset(2025, 3, 13, 21, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var end = new DateTimeOffset(2025, 3, 14, 21, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        Assert.Equal(Between(start, end), P("added:2025-03-14"));
        Assert.Equal(Added(SearchComparison.GreaterOrEqual, end), P("added>2025-03-14"));
        Assert.Equal(Added(SearchComparison.GreaterOrEqual, start), P("added>=2025-03-14"));
        Assert.Equal(Added(SearchComparison.Less, start), P("added<2025-03-14"));
        Assert.Equal(Added(SearchComparison.Less, end), P("eklenme<=2025-03-14"));

        var year = new DateTimeOffset(2024, 12, 31, 21, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var nextYear = new DateTimeOffset(2025, 12, 31, 21, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        Assert.Equal(Between(year, nextYear), P("added:2025"));
        var feb = new DateTimeOffset(2025, 1, 31, 21, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var mar = new DateTimeOffset(2025, 2, 28, 21, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        Assert.Equal(Between(feb, mar), P("added:2025-02"));
        Assert.Equal(Between(year, mar), P("added:2025-01..2025-02"));
    }

    [Fact]
    public void Relative_days_stay_relative()
    {
        Assert.Equal(SearchExpression.Of(new SearchTerm(SearchField.Added, SearchComparison.WithinDays) { Number = 30 }), P("added:30d"));
        Assert.Equal(SearchExpression.Of(new SearchTerm(SearchField.Added, SearchComparison.WithinDays) { Number = 7 }), P("tarih:7g"));
        Assert.Equal(SearchSyntaxErrorCode.InvalidValue, E("added>30d").Code);
        Assert.Equal(SearchSyntaxErrorCode.InvalidValue, E("added:0d").Code);
        Assert.Equal(SearchSyntaxErrorCode.InvalidValue, E("added:2025-13-01").Code);
        Assert.Equal(SearchSyntaxErrorCode.InvalidValue, E("added:yesterday").Code);
    }

    [Fact]
    public void Storage_favorite_and_availability_values()
    {
        Assert.Equal(Num(SearchField.Storage, 1), P("storage:managed"));
        Assert.Equal(Num(SearchField.Storage, 2), P("depo:referans"));
        Assert.Equal(Num(SearchField.Storage, 3), P("storage:both"));
        Assert.Equal(Num(SearchField.Favorite, 1), P("favorite:yes"));
        Assert.Equal(Num(SearchField.Favorite, 0), P("favori:hayır"));
        Assert.Equal(Num(SearchField.Availability, (long)AvailabilityStatus.Missing), P("availability:missing"));
        Assert.Equal(Num(SearchField.Availability, (long)AvailabilityStatus.Offline), P("durum:çevrimdışı"));
        Assert.Equal(SearchSyntaxErrorCode.InvalidValue, E("favorite:maybe").Code);
    }

    [Fact]
    public void References_are_left_unresolved_by_name()
    {
        var tag = P("tag:\"Vergi 2025\"").Term!;
        Assert.Equal(SearchField.Tag, tag.Field);
        Assert.Equal("Vergi 2025", tag.Text);
        Assert.Null(tag.Id);
        var under = P("under:Tatil").Term!;
        Assert.True(under.IncludeDescendants);
        Assert.Equal(SearchField.Collection, under.Field);
        Assert.False(P("koleksiyon:Tatil").Term!.IncludeDescendants);
        Assert.Equal(SearchField.Source, P("klasör:Fotoğraflar").Term!.Field);
    }

    [Theory]
    [InlineData("a OR", SearchSyntaxErrorCode.UnexpectedEnd)]
    [InlineData("OR a", SearchSyntaxErrorCode.UnexpectedToken)]
    [InlineData("(a b", SearchSyntaxErrorCode.MissingCloseParenthesis)]
    [InlineData("a b)", SearchSyntaxErrorCode.UnexpectedToken)]
    [InlineData("()", SearchSyntaxErrorCode.UnexpectedToken)]
    [InlineData("tga:x", SearchSyntaxErrorCode.UnknownField)]
    [InlineData("name:", SearchSyntaxErrorCode.MissingValue)]
    [InlineData("name:\"\"", SearchSyntaxErrorCode.MissingValue)]
    [InlineData("\"open", SearchSyntaxErrorCode.UnclosedQuote)]
    [InlineData("NOT", SearchSyntaxErrorCode.UnexpectedEnd)]
    [InlineData("name>x", SearchSyntaxErrorCode.InvalidValue)]
    public void Malformed_input_reports_a_code_and_never_throws(string text, SearchSyntaxErrorCode code) =>
        Assert.Equal(code, E(text).Code);

    [Fact]
    public void Error_position_points_at_the_problem()
    {
        var error = E("rapor (fatura");
        Assert.Equal(6, error.Position);
        Assert.Equal(SearchSyntaxErrorCode.UnexpectedToken, E("a b ) c").Code);
        Assert.Equal(4, E("a b ) c").Position);
    }

    [Fact]
    public void Limits_on_length_terms_and_depth()
    {
        Assert.Equal(SearchSyntaxErrorCode.TooLong, E(new string('a', SearchSyntax.MaxLength + 1)).Code);
        Assert.Equal(SearchSyntaxErrorCode.TooComplex, E(string.Join(' ', Enumerable.Range(0, SearchExpression.MaxTerms + 1).Select(i => "w" + i))).Code);
        Assert.True(SearchSyntax.Parse(string.Join(' ', Enumerable.Range(0, SearchExpression.MaxTerms).Select(i => "w" + i)), Istanbul).Success);
        var deep = new string('(', 9) + "a" + new string(')', 9);
        Assert.True(SearchSyntax.Parse(deep, Istanbul).Success); // redundant parentheses do not nest the tree
        var nested = "a (b OR (c (d OR (e (f OR (g (h OR (i (j OR k)))))))))";
        Assert.Equal(SearchSyntaxErrorCode.TooComplex, E(nested).Code);
        Assert.Equal(SearchSyntaxErrorCode.InvalidValue, E("name:" + new string('x', SearchExpression.MaxTextLength + 1)).Code);
    }

    [Fact]
    public void Hostile_input_is_parsed_as_plain_values()
    {
        // SQL and FTS syntax are just text; the catalog binds values as parameters (tested in Infrastructure).
        Assert.Equal(T(SearchField.Name, "'; DROP TABLE LibraryItems; --"), P("name:\"'; DROP TABLE LibraryItems; --\""));
        Assert.Equal(T(SearchField.Text, "NEAR(a"), P("\"NEAR(a\""));
        Assert.Equal(SearchExpression.All(T(SearchField.Text, "x*"), T(SearchField.Text, "^y")), P("x* ^y"));
    }

    [Theory]
    [InlineData("rapor")]
    [InlineData("rapor 2025 -taslak")]
    [InlineData("name:\"yıllık rapor\" (ext:pdf OR ext:docx) size>1MB")]
    [InlineData("a b OR c (d OR -e)")]
    [InlineData("NOT (a OR b) type:image favorite:yes storage:referenced")]
    [InlineData("added:2025-03-14 added<2026 added:30d")]
    [InlineData("tag:Vergi under:\"Aile Fotoğrafları\" folder:D content:fatura description:not")]
    [InlineData("availability:offline size:1KB..2GB path:C:\\Arşiv")]
    [InlineData("\"OR\" \"a:b\" \"(x)\"")]
    public void Format_reads_back_to_the_same_expression(string text)
    {
        var parsed = P(text);
        var formatted = SearchSyntax.Format(parsed, null, Istanbul);
        Assert.Equal(parsed, P(formatted));
    }

    [Fact]
    public void Format_uses_canonical_english_names_and_units()
    {
        Assert.Equal("name:rapor ext:pdf size>=10MB type:image", SearchSyntax.Format(P("ad:rapor uzantı:PDF boyut>=10240KB tür:resim"), null, Istanbul));
        Assert.Equal("a (b OR c) -d", SearchSyntax.Format(P("a (b VEYA c) DEĞİL d"), null, Istanbul));
        Assert.Equal("added>=2025-03-14 added<2025-03-15", SearchSyntax.Format(P("added:2025-03-14"), null, Istanbul));
        Assert.Equal("tag:\"Renamed tag\"", SearchSyntax.Format(P("tag:Old"), _ => "Renamed tag", Istanbul));
    }

    [Fact]
    public void Validation_rejects_mismatched_terms()
    {
        Assert.Throws<ArgumentException>(() => SearchExpression.Of(new SearchTerm(SearchField.Size, SearchComparison.Contains) { Number = 1 }).Validate());
        Assert.Throws<ArgumentException>(() => SearchExpression.Of(new SearchTerm(SearchField.Tag, SearchComparison.Equals) { Text = "x" }).Validate());
        Assert.Throws<ArgumentException>(() => SearchExpression.Of(new SearchTerm(SearchField.Name, SearchComparison.Contains) { Text = " " }).Validate());
        Assert.Throws<ArgumentException>(() => SearchExpression.Of(new SearchTerm(SearchField.Kind, SearchComparison.Equals) { Number = 99 }).Validate());
        Assert.Throws<ArgumentException>(() => SearchExpression.Of(new SearchTerm(SearchField.Tag, SearchComparison.Equals) { Id = Guid.NewGuid(), IncludeDescendants = true }).Validate());
        Assert.Throws<ArgumentException>(() => SearchExpression.All().Validate());
        SearchExpression.Of(new SearchTerm(SearchField.Tag, SearchComparison.Equals) { Id = Guid.NewGuid(), Text = "x" }).Validate();
    }

    [Fact]
    public void Field_comparison_and_kind_values_are_stable()
    {
        Assert.Equal(Enumerable.Range(0, 30), Enum.GetValues<SearchField>().Select(v => (int)v)); // Phase 13 appended 15-29
        Assert.Equal(Enumerable.Range(0, 7), Enum.GetValues<SearchComparison>().Select(v => (int)v));
        Assert.Equal(Enumerable.Range(0, 4), Enum.GetValues<SearchExpressionKind>().Select(v => (int)v));
        Assert.Equal(13, (int)SearchField.Content);
        Assert.Equal(19, (int)SearchField.Taken);
        Assert.Equal(29, (int)SearchField.Burst);
        Assert.Equal(6, (int)SearchComparison.WithinDays);
    }

    private static SearchExpression Num(SearchField f, long n) => SearchExpression.Of(new SearchTerm(f, SearchComparison.Equals) { Number = n });

    private static SearchExpression Added(SearchComparison c, long ms) => SearchExpression.Of(new SearchTerm(SearchField.Added, c) { Number = ms });

    private static SearchExpression Between(long from, long to) =>
        SearchExpression.All(Added(SearchComparison.GreaterOrEqual, from), Added(SearchComparison.Less, to));
}
