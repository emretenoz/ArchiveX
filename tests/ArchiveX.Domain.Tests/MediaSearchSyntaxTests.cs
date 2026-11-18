using ArchiveX.Domain.Media;
using ArchiveX.Domain.Search;

namespace ArchiveX.Domain.Tests;

/// <summary>Phase 13 media fields in the search language: English and Turkish names, units, ranges, round trips.</summary>
public class MediaSearchSyntaxTests
{
    private static SearchExpression Parse(string text)
    {
        var result = SearchSyntax.Parse(text, TimeZoneInfo.Utc);
        Assert.True(result.Success, text + ": " + result.Error);
        result.Expression!.Validate();
        return result.Expression;
    }

    private static SearchTerm Single(string text) => Assert.Single(Parse(text).Terms());

    [Theory]
    [InlineData("width>=1920", SearchField.Width, SearchComparison.GreaterOrEqual, 1920)]
    [InlineData("genişlik>1920px", SearchField.Width, SearchComparison.Greater, 1920)]
    [InlineData("yükseklik<=1080", SearchField.Height, SearchComparison.LessOrEqual, 1080)]
    [InlineData("fps:30", SearchField.FrameRate, SearchComparison.Equals, 30)]
    [InlineData("duration>90", SearchField.Duration, SearchComparison.Greater, 90_000)]
    [InlineData("süre<5dk", SearchField.Duration, SearchComparison.Less, 300_000)]
    [InlineData("duration>=1.5h", SearchField.Duration, SearchComparison.GreaterOrEqual, 5_400_000)]
    [InlineData("duration<1:30", SearchField.Duration, SearchComparison.Less, 90_000)]
    [InlineData("duration<=1:02:03", SearchField.Duration, SearchComparison.LessOrEqual, 3_723_000)]
    [InlineData("duration>250ms", SearchField.Duration, SearchComparison.Greater, 250)]
    [InlineData("orientation:portrait", SearchField.Orientation, SearchComparison.Equals, (long)MediaOrientation.Portrait)]
    [InlineData("yön:yatay", SearchField.Orientation, SearchComparison.Equals, (long)MediaOrientation.Landscape)]
    [InlineData("konum:evet", SearchField.Location, SearchComparison.Equals, 1)]
    [InlineData("similar:no", SearchField.VisuallySimilar, SearchComparison.Equals, 0)]
    [InlineData("seri:evet", SearchField.Burst, SearchComparison.Equals, 1)]
    [InlineData("media:damaged", SearchField.MediaState, SearchComparison.Equals, (long)MediaAnalysisState.Damaged)]
    [InlineData("medya:bekliyor", SearchField.MediaState, SearchComparison.Equals, (long)MediaAnalysisState.NotAnalyzed)]
    [InlineData("analiz:desteklenmiyor", SearchField.MediaState, SearchComparison.Equals, (long)MediaAnalysisState.Unsupported)]
    public void Number_and_choice_fields_parse(string text, SearchField field, SearchComparison comparison, long number)
    {
        var term = Single(text);
        Assert.Equal((field, comparison, number), (term.Field, term.Comparison, term.Number!.Value));
    }

    [Theory]
    [InlineData("camera:canon", SearchField.Camera, "canon")]
    [InlineData("kamera:\"EOS R6\"", SearchField.Camera, "EOS R6")]
    [InlineData("sanatçı:\"Barış Manço\"", SearchField.Artist, "Barış Manço")]
    [InlineData("album:Kayıtlar", SearchField.Album, "Kayıtlar")]
    [InlineData("tarz:caz", SearchField.Genre, "caz")]
    [InlineData("codec:h264", SearchField.Codec, "h264")]
    public void Text_fields_parse(string text, SearchField field, string value)
    {
        var term = Single(text);
        Assert.Equal((field, SearchComparison.Contains, value), (term.Field, term.Comparison, term.Text));
    }

    [Fact]
    public void Ranges_become_inclusive_pairs()
    {
        var e = Parse("width:1000..2000 duration:1m..2m");
        Assert.Equal(
            [(SearchField.Width, SearchComparison.GreaterOrEqual, 1000L), (SearchField.Width, SearchComparison.LessOrEqual, 2000L),
             (SearchField.Duration, SearchComparison.GreaterOrEqual, 60_000L), (SearchField.Duration, SearchComparison.LessOrEqual, 120_000L)],
            e.Terms().Select(t => (t.Field, t.Comparison, t.Number!.Value)));
    }

    [Fact]
    public void Capture_dates_are_wall_clock_values_in_every_time_zone()
    {
        var tokyo = TimeZoneInfo.CreateCustomTimeZone("t", TimeSpan.FromHours(9), "t", "t");
        var a = SearchSyntax.Parse("taken:2024-05-01", tokyo).Expression!;
        var b = SearchSyntax.Parse("taken:2024-05-01", TimeZoneInfo.Utc).Expression!;
        Assert.Equal(a, b); // camera clocks have no zone: the user's zone never shifts them
        var from = new DateTimeOffset(2024, 5, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        Assert.Equal([from, from + 86_400_000], a.Terms().Select(t => t.Number!.Value));
        Assert.Equal(SearchComparison.WithinDays, Single("çekim:30g").Comparison);
    }

    [Theory]
    [InlineData("width>=1920 height<1080 fps:60")]
    [InlineData("duration>=90s duration<2h orientation:square")]
    [InlineData("taken>=2024-05-01 taken<2024-06-01T10:30 taken:7d")]
    [InlineData("camera:\"Model Ü\" artist:x album:\"a b\" genre:jazz codec:hevc")]
    [InlineData("location:yes -similar:yes burst:no media:pending OR media:toolarge")]
    [InlineData("duration:250ms")]
    public void Canonical_text_parses_back_to_the_same_expression(string text)
    {
        var e = Parse(text);
        var formatted = SearchSyntax.Format(e, null, TimeZoneInfo.Utc);
        Assert.Equal(e, Parse(formatted));
    }

    [Theory]
    [InlineData("width:abc")]
    [InlineData("width>-5")]
    [InlineData("duration:5x")]
    [InlineData("duration:1:75")]
    [InlineData("orientation:diagonal")]
    [InlineData("orientation>landscape")]
    [InlineData("location:maybe")]
    [InlineData("media:excellent")]
    [InlineData("taken:yesterday")]
    [InlineData("width:5..2")]
    [InlineData("duration:99999999999h")]
    public void Invalid_media_values_are_reported(string text)
    {
        var result = SearchSyntax.Parse(text);
        Assert.False(result.Success);
        Assert.Equal(SearchSyntaxErrorCode.InvalidValue, result.Error!.Code);
    }

    [Fact]
    public void Validation_rejects_impossible_media_terms()
    {
        Assert.Throws<ArgumentException>(() => SearchExpression.ValidateTerm(new SearchTerm(SearchField.Width, SearchComparison.Contains) { Number = 1 }));
        Assert.Throws<ArgumentException>(() => SearchExpression.ValidateTerm(new SearchTerm(SearchField.Orientation, SearchComparison.Equals) { Number = 7 }));
        Assert.Throws<ArgumentException>(() => SearchExpression.ValidateTerm(new SearchTerm(SearchField.MediaState, SearchComparison.Equals) { Number = 6 }));
        Assert.Throws<ArgumentException>(() => SearchExpression.ValidateTerm(new SearchTerm(SearchField.Camera, SearchComparison.Contains)));
        Assert.Throws<ArgumentException>(() => SearchExpression.ValidateTerm(new SearchTerm(SearchField.Duration, SearchComparison.Less) { Number = SearchExpression.MaxMediaNumber + 1 }));
    }

    [Fact]
    public void Media_enum_values_are_stable()
    {
        Assert.Equal([0, 1, 2, 3, 4, 9], Enum.GetValues<MediaAnalysisState>().Select(v => (int)v));
        Assert.Equal([1, 2, 3], Enum.GetValues<MediaOrientation>().Select(v => (int)v));
        Assert.Equal([1, 2, 3], Enum.GetValues<MediaCategory>().Select(v => (int)v));
    }
}
