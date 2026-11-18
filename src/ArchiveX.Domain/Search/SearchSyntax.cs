using System.Globalization;
using System.Text;
using ArchiveX.Domain.Library;
using ArchiveX.Domain.Media;

namespace ArchiveX.Domain.Search;

/// <summary>Why a search text could not be parsed. Values are stable (localized by the UI).</summary>
public enum SearchSyntaxErrorCode
{
    TooLong = 0,
    TooComplex = 1,
    UnexpectedEnd = 2,
    UnexpectedToken = 3,
    MissingCloseParenthesis = 4,
    UnknownField = 5,
    MissingValue = 6,
    InvalidValue = 7,
    UnclosedQuote = 8,
}

/// <summary>A parse error: what went wrong, where (0-based character position) and the offending text.</summary>
public sealed record SearchSyntaxError(SearchSyntaxErrorCode Code, int Position, string Token);

/// <summary>Result of <see cref="SearchSyntax.Parse"/>. An empty input parses successfully to a null expression.</summary>
public sealed record SearchParseResult(SearchExpression? Expression, SearchSyntaxError? Error)
{
    public bool Success => Error is null;
}

/// <summary>
/// The advanced search language (docs/SEARCH_DISCOVERY.md). Plain words search everything, like the search box;
/// <c>field:value</c>, <c>field&gt;value</c> … restrict a condition; conditions next to each other must all match (AND);
/// <c>OR</c> between conditions needs one of them; <c>NOT</c> or a leading <c>-</c> excludes; parentheses group. Field
/// names and values are accepted in English and Turkish; keywords must be written in capitals (AND/VE, OR/VEYA,
/// NOT/DEĞİL) so that ordinary lowercase words stay words. The parser produces a structured
/// <see cref="SearchExpression"/>; nothing typed here ever reaches SQL or FTS syntax. Tag, collection and folder names
/// are left unresolved (<see cref="SearchTerm.Id"/> null) for the application layer to look up.
/// </summary>
public static class SearchSyntax
{
    public const int MaxLength = 2000;

    private const long Kib = 1024;

    private static readonly Dictionary<string, FieldSpec> Fields = BuildFields();

    private static readonly Dictionary<string, FileKind> KindValues = new(StringComparer.Ordinal)
    {
        ["image"] = FileKind.Image, ["images"] = FileKind.Image, ["photo"] = FileKind.Image, ["resim"] = FileKind.Image,
        ["gorsel"] = FileKind.Image, ["foto"] = FileKind.Image, ["fotograf"] = FileKind.Image,
        ["video"] = FileKind.Video, ["videos"] = FileKind.Video,
        ["audio"] = FileKind.Audio, ["music"] = FileKind.Audio, ["ses"] = FileKind.Audio, ["muzik"] = FileKind.Audio,
        ["document"] = FileKind.Document, ["documents"] = FileKind.Document, ["doc"] = FileKind.Document,
        ["belge"] = FileKind.Document, ["dokuman"] = FileKind.Document,
        ["archive"] = FileKind.Archive, ["archives"] = FileKind.Archive, ["arsiv"] = FileKind.Archive,
        ["other"] = FileKind.Other, ["diger"] = FileKind.Other,
    };

    private static readonly Dictionary<string, long> StorageValues = new(StringComparer.Ordinal)
    {
        ["managed"] = 1, ["vault"] = 1, ["yonetilen"] = 1, ["kasa"] = 1,
        ["referenced"] = 2, ["reference"] = 2, ["ref"] = 2, ["referans"] = 2,
        ["both"] = 3, ["ikisi"] = 3,
    };

    private static readonly Dictionary<string, long> BooleanValues = new(StringComparer.Ordinal)
    {
        ["yes"] = 1, ["true"] = 1, ["1"] = 1, ["evet"] = 1,
        ["no"] = 0, ["false"] = 0, ["0"] = 0, ["hayir"] = 0,
    };

    private static readonly Dictionary<string, AvailabilityStatus> AvailabilityValues = new(StringComparer.Ordinal)
    {
        ["unknown"] = AvailabilityStatus.Unknown, ["bilinmiyor"] = AvailabilityStatus.Unknown,
        ["available"] = AvailabilityStatus.Available, ["ok"] = AvailabilityStatus.Available,
        ["erisilebilir"] = AvailabilityStatus.Available, ["mevcut"] = AvailabilityStatus.Available,
        ["missing"] = AvailabilityStatus.Missing, ["eksik"] = AvailabilityStatus.Missing, ["kayip"] = AvailabilityStatus.Missing,
        ["offline"] = AvailabilityStatus.Offline, ["cevrimdisi"] = AvailabilityStatus.Offline,
        ["inaccessible"] = AvailabilityStatus.Inaccessible, ["erisilemez"] = AvailabilityStatus.Inaccessible,
        ["deleted"] = AvailabilityStatus.Deleted, ["silindi"] = AvailabilityStatus.Deleted,
    };

    private static readonly Dictionary<string, MediaOrientation> OrientationValues = new(StringComparer.Ordinal)
    {
        ["landscape"] = MediaOrientation.Landscape, ["wide"] = MediaOrientation.Landscape, ["yatay"] = MediaOrientation.Landscape,
        ["portrait"] = MediaOrientation.Portrait, ["tall"] = MediaOrientation.Portrait, ["dikey"] = MediaOrientation.Portrait,
        ["square"] = MediaOrientation.Square, ["kare"] = MediaOrientation.Square,
    };

    private static readonly Dictionary<string, MediaAnalysisState> MediaStateValues = new(StringComparer.Ordinal)
    {
        ["analyzed"] = MediaAnalysisState.Analyzed, ["incelendi"] = MediaAnalysisState.Analyzed, ["analizedildi"] = MediaAnalysisState.Analyzed,
        ["unsupported"] = MediaAnalysisState.Unsupported, ["desteklenmiyor"] = MediaAnalysisState.Unsupported,
        ["damaged"] = MediaAnalysisState.Damaged, ["corrupt"] = MediaAnalysisState.Damaged, ["bozuk"] = MediaAnalysisState.Damaged, ["hasarli"] = MediaAnalysisState.Damaged,
        ["toolarge"] = MediaAnalysisState.TooLarge, ["large"] = MediaAnalysisState.TooLarge, ["buyuk"] = MediaAnalysisState.TooLarge, ["cokbuyuk"] = MediaAnalysisState.TooLarge,
        ["timedout"] = MediaAnalysisState.TimedOut, ["timeout"] = MediaAnalysisState.TimedOut, ["zamanasimi"] = MediaAnalysisState.TimedOut,
        ["pending"] = MediaAnalysisState.NotAnalyzed, ["notanalyzed"] = MediaAnalysisState.NotAnalyzed, ["none"] = MediaAnalysisState.NotAnalyzed,
        ["bekliyor"] = MediaAnalysisState.NotAnalyzed, ["yok"] = MediaAnalysisState.NotAnalyzed,
    };

    /// <summary>Parses <paramref name="text"/>; dates are interpreted in <paramref name="zone"/> (default: local time).</summary>
    public static SearchParseResult Parse(string? text, TimeZoneInfo? zone = null)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new SearchParseResult(null, null);
        }

        if (text.Length > MaxLength)
        {
            return Fail(SearchSyntaxErrorCode.TooLong, MaxLength, string.Empty);
        }

        try
        {
            var tokens = Lexer.Tokenize(text);
            var parser = new Parser(tokens, zone ?? TimeZoneInfo.Local);
            var expression = parser.ParseAll();
            if (expression.Depth > SearchExpression.MaxDepth || expression.TermCount > SearchExpression.MaxTerms)
            {
                return Fail(SearchSyntaxErrorCode.TooComplex, 0, string.Empty);
            }

            return new SearchParseResult(expression, null);
        }
        catch (SyntaxException ex)
        {
            return new SearchParseResult(null, ex.Error);
        }
    }

    /// <summary>Canonical text of <paramref name="expression"/> with English field names; parses back to the same expression.</summary>
    public static string Format(SearchExpression expression) => Format(expression, null, null);

    /// <param name="referenceName">Current display name of a Tag/Collection/Source term (null: the name stored in the term).</param>
    public static string Format(SearchExpression expression, Func<SearchTerm, string?>? referenceName, TimeZoneInfo? zone = null)
    {
        ArgumentNullException.ThrowIfNull(expression);
        var sb = new StringBuilder();
        Write(sb, expression, referenceName, zone ?? TimeZoneInfo.Local, parentKind: null);
        return sb.ToString();
    }

    private static void Write(StringBuilder sb, SearchExpression e, Func<SearchTerm, string?>? names, TimeZoneInfo zone, SearchExpressionKind? parentKind)
    {
        switch (e.Kind)
        {
            case SearchExpressionKind.Term:
                WriteTerm(sb, e.Term!, names, zone);
                break;
            case SearchExpressionKind.Not:
                var inner = e.Children[0];
                if (inner.Kind == SearchExpressionKind.Term)
                {
                    sb.Append('-');
                    WriteTerm(sb, inner.Term!, names, zone);
                }
                else
                {
                    sb.Append("NOT (");
                    Write(sb, inner, names, zone, parentKind: null);
                    sb.Append(')');
                }

                break;
            default:
                // AND binds tighter than OR, so only an OR group inside an AND needs parentheses ("a (b OR c)"); an AND
                // inside an OR reads correctly without them ("a b OR c"), and the same kind is flattened.
                var parens = parentKind == SearchExpressionKind.All && e.Kind == SearchExpressionKind.Any;
                if (parens)
                {
                    sb.Append('(');
                }

                for (var i = 0; i < e.Children.Count; i++)
                {
                    if (i > 0)
                    {
                        sb.Append(e.Kind == SearchExpressionKind.Any ? " OR " : " ");
                    }

                    Write(sb, e.Children[i], names, zone, e.Kind);
                }

                if (parens)
                {
                    sb.Append(')');
                }

                break;
        }
    }

    private static void WriteTerm(StringBuilder sb, SearchTerm t, Func<SearchTerm, string?>? names, TimeZoneInfo zone)
    {
        switch (t.Field)
        {
            case SearchField.Text:
                sb.Append(Quote(t.Text ?? string.Empty, bare: true));
                return;
            case SearchField.Name:
                sb.Append("name:").Append(Quote(t.Text!));
                return;
            case SearchField.Path:
                sb.Append("path:").Append(Quote(t.Text!));
                return;
            case SearchField.Content:
                sb.Append("content:").Append(Quote(t.Text!));
                return;
            case SearchField.Description:
                sb.Append("description:").Append(Quote(t.Text!));
                return;
            case SearchField.Extension:
                sb.Append("ext:").Append(t.Text);
                return;
            case SearchField.Kind:
                sb.Append("type:").Append(((FileKind)(t.Number ?? 0)).ToString().ToLowerInvariant());
                return;
            case SearchField.Size:
                sb.Append("size").Append(Operator(t.Comparison)).Append(FormatSize(t.Number ?? 0));
                return;
            case SearchField.Added:
                if (t.Comparison == SearchComparison.WithinDays)
                {
                    sb.Append("added:").Append(t.Number?.ToString(CultureInfo.InvariantCulture)).Append('d');
                    return;
                }

                sb.Append("added").Append(Operator(t.Comparison)).Append(FormatDate(t.Number ?? 0, zone));
                return;
            case SearchField.Tag:
                sb.Append("tag:").Append(Quote(names?.Invoke(t) ?? t.Text ?? "?"));
                return;
            case SearchField.Collection:
                sb.Append(t.IncludeDescendants ? "under:" : "collection:").Append(Quote(names?.Invoke(t) ?? t.Text ?? "?"));
                return;
            case SearchField.Source:
                sb.Append("folder:").Append(Quote(names?.Invoke(t) ?? t.Text ?? "?"));
                return;
            case SearchField.Storage:
                sb.Append("storage:").Append(t.Number switch { 1 => "managed", 2 => "referenced", _ => "both" });
                return;
            case SearchField.Favorite:
                sb.Append("favorite:").Append(t.Number == 1 ? "yes" : "no");
                return;
            case SearchField.Availability:
                sb.Append("availability:").Append(((AvailabilityStatus)(t.Number ?? 0)).ToString().ToLowerInvariant());
                return;
            case SearchField.Width:
                sb.Append("width").Append(Operator(t.Comparison)).Append((t.Number ?? 0).ToString(CultureInfo.InvariantCulture));
                return;
            case SearchField.Height:
                sb.Append("height").Append(Operator(t.Comparison)).Append((t.Number ?? 0).ToString(CultureInfo.InvariantCulture));
                return;
            case SearchField.FrameRate:
                sb.Append("fps").Append(Operator(t.Comparison)).Append((t.Number ?? 0).ToString(CultureInfo.InvariantCulture));
                return;
            case SearchField.Duration:
                sb.Append("duration").Append(Operator(t.Comparison)).Append(FormatDuration(t.Number ?? 0));
                return;
            case SearchField.Taken:
                if (t.Comparison == SearchComparison.WithinDays)
                {
                    sb.Append("taken:").Append(t.Number?.ToString(CultureInfo.InvariantCulture)).Append('d');
                    return;
                }

                // Camera clock values are wall-clock times: formatted without any time-zone conversion.
                sb.Append("taken").Append(Operator(t.Comparison)).Append(FormatDate(t.Number ?? 0, TimeZoneInfo.Utc));
                return;
            case SearchField.Orientation:
                sb.Append("orientation:").Append(((MediaOrientation)(t.Number ?? 0)).ToString().ToLowerInvariant());
                return;
            case SearchField.Camera:
                sb.Append("camera:").Append(Quote(t.Text!));
                return;
            case SearchField.Artist:
                sb.Append("artist:").Append(Quote(t.Text!));
                return;
            case SearchField.Album:
                sb.Append("album:").Append(Quote(t.Text!));
                return;
            case SearchField.Genre:
                sb.Append("genre:").Append(Quote(t.Text!));
                return;
            case SearchField.Codec:
                sb.Append("codec:").Append(Quote(t.Text!));
                return;
            case SearchField.Location:
                sb.Append("location:").Append(t.Number == 1 ? "yes" : "no");
                return;
            case SearchField.VisuallySimilar:
                sb.Append("similar:").Append(t.Number == 1 ? "yes" : "no");
                return;
            case SearchField.Burst:
                sb.Append("burst:").Append(t.Number == 1 ? "yes" : "no");
                return;
            case SearchField.MediaState:
                sb.Append("media:").Append((MediaAnalysisState)(t.Number ?? 0) switch
                {
                    MediaAnalysisState.Analyzed => "analyzed",
                    MediaAnalysisState.Unsupported => "unsupported",
                    MediaAnalysisState.Damaged => "damaged",
                    MediaAnalysisState.TooLarge => "toolarge",
                    MediaAnalysisState.TimedOut => "timedout",
                    _ => "pending",
                });
                return;
            default:
                throw new ArgumentOutOfRangeException(nameof(t), "Unknown field.");
        }
    }

    private static string Operator(SearchComparison c) => c switch
    {
        SearchComparison.Less => "<",
        SearchComparison.LessOrEqual => "<=",
        SearchComparison.Greater => ">",
        SearchComparison.GreaterOrEqual => ">=",
        _ => ":",
    };

    private static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var unit = 0;
        var value = bytes;
        while (unit < units.Length - 1 && value != 0 && value % Kib == 0)
        {
            value /= Kib;
            unit++;
        }

        return value.ToString(CultureInfo.InvariantCulture) + (unit == 0 ? string.Empty : units[unit]);
    }

    /// <summary>Milliseconds as the largest whole unit (h, m, s) that divides them, else as milliseconds.</summary>
    private static string FormatDuration(long ms)
    {
        var c = CultureInfo.InvariantCulture;
        return ms switch
        {
            0 => "0s",
            _ when ms % 3_600_000 == 0 => (ms / 3_600_000).ToString(c) + "h",
            _ when ms % 60_000 == 0 => (ms / 60_000).ToString(c) + "m",
            _ when ms % 1000 == 0 => (ms / 1000).ToString(c) + "s",
            _ => ms.ToString(c) + "ms",
        };
    }

    private static string FormatDate(long unixMs, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTimeOffset.FromUnixTimeMilliseconds(unixMs).UtcDateTime, zone);
        return local.TimeOfDay == TimeSpan.Zero
            ? local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : local.ToString("yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture);
    }

    /// <summary>Quotes a value unless it is a plain word that reads back unchanged.</summary>
    private static string Quote(string value, bool bare = false)
    {
        var plain = value.Length > 0 && value.All(c => !char.IsWhiteSpace(c) && c is not ('"' or '(' or ')'))
            && value[0] != '-' && !(bare && (IsKeyword(value) || value.IndexOfAny([':', '<', '>', '=']) >= 0));
        return plain ? value : "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    internal static string Fold(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            sb.Append(ch switch
            {
                'İ' or 'I' or 'ı' => 'i',
                'Ş' or 'ş' => 's',
                'Ğ' or 'ğ' => 'g',
                'Ü' or 'ü' => 'u',
                'Ö' or 'ö' => 'o',
                'Ç' or 'ç' => 'c',
                _ => char.ToLowerInvariant(ch),
            });
        }

        return sb.ToString();
    }

    private static bool IsKeyword(string word) => KeywordOf(word) is not null;

    private static Keyword? KeywordOf(string word)
    {
        if (word.Length is < 2 or > 5 || !string.Equals(word, word.ToUpperInvariant(), StringComparison.Ordinal))
        {
            return null;
        }

        return Fold(word) switch
        {
            "and" or "ve" => Keyword.And,
            "or" or "veya" => Keyword.Or,
            "not" or "degil" => Keyword.Not,
            _ => null,
        };
    }

    private static SearchParseResult Fail(SearchSyntaxErrorCode code, int position, string token) =>
        new(null, new SearchSyntaxError(code, position, token));

    private static Dictionary<string, FieldSpec> BuildFields()
    {
        var map = new Dictionary<string, FieldSpec>(StringComparer.Ordinal);
        void Add(FieldSpec spec, params string[] aliases)
        {
            foreach (var alias in aliases)
            {
                map.Add(alias, spec);
            }
        }

        Add(new FieldSpec(SearchField.Text), "text", "metin");
        Add(new FieldSpec(SearchField.Name), "name", "ad", "isim", "adi");
        Add(new FieldSpec(SearchField.Extension), "ext", "extension", "uzanti");
        Add(new FieldSpec(SearchField.Kind), "type", "kind", "tur", "tip");
        Add(new FieldSpec(SearchField.Path), "path", "yol");
        Add(new FieldSpec(SearchField.Size), "size", "boyut");
        Add(new FieldSpec(SearchField.Added), "added", "eklenme", "eklendi", "date", "tarih");
        Add(new FieldSpec(SearchField.Tag), "tag", "etiket");
        Add(new FieldSpec(SearchField.Collection), "collection", "koleksiyon", "in");
        Add(new FieldSpec(SearchField.Collection, Descendants: true), "under", "altinda");
        Add(new FieldSpec(SearchField.Source), "folder", "source", "klasor", "kaynak");
        Add(new FieldSpec(SearchField.Storage), "storage", "depo");
        Add(new FieldSpec(SearchField.Favorite), "favorite", "fav", "favori");
        Add(new FieldSpec(SearchField.Availability), "availability", "status", "erisim", "durum");
        Add(new FieldSpec(SearchField.Content), "content", "icerik");
        Add(new FieldSpec(SearchField.Description), "description", "desc", "aciklama");

        // Phase 13 media fields (Turkish aliases are folded: ç→c, ğ→g, ı/İ→i, ö→o, ş→s, ü→u).
        Add(new FieldSpec(SearchField.Width), "width", "genislik");
        Add(new FieldSpec(SearchField.Height), "height", "yukseklik");
        Add(new FieldSpec(SearchField.Duration), "duration", "length", "sure");
        Add(new FieldSpec(SearchField.Orientation), "orientation", "yon", "yonlendirme");
        Add(new FieldSpec(SearchField.Taken), "taken", "captured", "cekilme", "cekim");
        Add(new FieldSpec(SearchField.Camera), "camera", "kamera", "makine");
        Add(new FieldSpec(SearchField.Artist), "artist", "sanatci");
        Add(new FieldSpec(SearchField.Album), "album");
        Add(new FieldSpec(SearchField.Genre), "genre", "tarz");
        Add(new FieldSpec(SearchField.Codec), "codec", "kodek");
        Add(new FieldSpec(SearchField.FrameRate), "fps", "framerate", "karehizi");
        Add(new FieldSpec(SearchField.Location), "location", "gps", "konum");
        Add(new FieldSpec(SearchField.MediaState), "media", "medya", "analysis", "analiz");
        Add(new FieldSpec(SearchField.VisuallySimilar), "similar", "benzer");
        Add(new FieldSpec(SearchField.Burst), "burst", "seri");
        return map;
    }

    private sealed record FieldSpec(SearchField Field, bool Descendants = false);

    private enum Keyword
    {
        And,
        Or,
        Not,
    }

    private enum TokenKind
    {
        Word,
        Field,
        Open,
        Close,
        Minus,
        Keyword,
    }

    private sealed record Token(TokenKind Kind, int Position, string Text)
    {
        public bool Quoted { get; init; }

        public string? FieldName { get; init; }

        public string Operator { get; init; } = string.Empty;

        public Keyword? Keyword { get; init; }
    }

    private sealed class SyntaxException(SearchSyntaxError error) : Exception(error.Code.ToString())
    {
        public SearchSyntaxError Error { get; } = error;
    }

    private static SyntaxException Error(SearchSyntaxErrorCode code, int position, string token) =>
        new(new SearchSyntaxError(code, position, token.Length > 64 ? token[..64] : token));

    private static class Lexer
    {
        public static List<Token> Tokenize(string s)
        {
            var tokens = new List<Token>();
            var i = 0;
            while (i < s.Length)
            {
                var ch = s[i];
                if (char.IsWhiteSpace(ch))
                {
                    i++;
                    continue;
                }

                if (ch == '(')
                {
                    tokens.Add(new Token(TokenKind.Open, i, "("));
                    i++;
                    continue;
                }

                if (ch == ')')
                {
                    tokens.Add(new Token(TokenKind.Close, i, ")"));
                    i++;
                    continue;
                }

                if (ch == '-' && i + 1 < s.Length && !char.IsWhiteSpace(s[i + 1]) && s[i + 1] != ')')
                {
                    tokens.Add(new Token(TokenKind.Minus, i, "-"));
                    i++;
                    continue;
                }

                if (ch == '"')
                {
                    var start = i;
                    var value = ReadQuoted(s, ref i);
                    tokens.Add(new Token(TokenKind.Word, start, value) { Quoted = true });
                    continue;
                }

                var runStart = i;
                while (i < s.Length && !char.IsWhiteSpace(s[i]) && s[i] is not ('(' or ')' or '"'))
                {
                    i++;
                }

                var run = s[runStart..i];
                var field = SplitField(run);
                if (field is { } f)
                {
                    var value = f.Value;
                    var quoted = false;
                    if (value.Length == 0 && i < s.Length && s[i] == '"')
                    {
                        value = ReadQuoted(s, ref i);
                        quoted = true;
                    }

                    tokens.Add(new Token(TokenKind.Field, runStart, value) { FieldName = f.Name, Operator = f.Op, Quoted = quoted });
                    continue;
                }

                if (KeywordOf(run) is { } keyword)
                {
                    tokens.Add(new Token(TokenKind.Keyword, runStart, run) { Keyword = keyword });
                    continue;
                }

                tokens.Add(new Token(TokenKind.Word, runStart, run));
            }

            return tokens;
        }

        private static string ReadQuoted(string s, ref int i)
        {
            var start = i;
            i++; // opening quote
            var sb = new StringBuilder();
            while (true)
            {
                if (i >= s.Length)
                {
                    throw Error(SearchSyntaxErrorCode.UnclosedQuote, start, s[start..]);
                }

                if (s[i] == '"')
                {
                    if (i + 1 < s.Length && s[i + 1] == '"')
                    {
                        sb.Append('"');
                        i += 2;
                        continue;
                    }

                    i++;
                    return sb.ToString();
                }

                sb.Append(s[i]);
                i++;
            }
        }

        /// <summary>"name:value", "size>=10MB" … for known field names; null for anything else (a plain word).</summary>
        private static (string Name, string Op, string Value)? SplitField(string run)
        {
            var op = run.IndexOfAny([':', '<', '>', '=']);
            if (op <= 0)
            {
                return null;
            }

            var name = run[..op];
            var opLength = op + 1 < run.Length && run[op] is '<' or '>' && run[op + 1] == '=' ? 2 : 1;
            var opText = run.Substring(op, opLength);
            if (!Fields.ContainsKey(Fold(name)))
            {
                // A letters-only prefix before ':' that is no field name is most likely a typo ("tga:x"); a single letter
                // (a drive, "C:\…") or anything with digits or punctuation stays a word.
                if (opText == ":" && name.Length >= 2 && name.Length <= 15 && name.All(char.IsLetter))
                {
                    throw Error(SearchSyntaxErrorCode.UnknownField, 0, name);
                }

                return null;
            }

            return (Fold(name), opText, run[(op + opLength)..]);
        }
    }

    private sealed class Parser(List<Token> tokens, TimeZoneInfo zone)
    {
        private int _index;

        public SearchExpression ParseAll()
        {
            if (tokens.Count == 0)
            {
                throw Error(SearchSyntaxErrorCode.UnexpectedEnd, 0, string.Empty);
            }

            var e = ParseOr();
            if (_index < tokens.Count)
            {
                var t = tokens[_index];
                throw Error(SearchSyntaxErrorCode.UnexpectedToken, t.Position, t.Text);
            }

            return e;
        }

        private Token? Peek => _index < tokens.Count ? tokens[_index] : null;

        private SearchExpression ParseOr()
        {
            var items = new List<SearchExpression> { ParseAnd() };
            while (Peek is { Kind: TokenKind.Keyword, Keyword: Keyword.Or })
            {
                _index++;
                items.Add(ParseAnd());
            }

            return Combine(SearchExpressionKind.Any, items);
        }

        private SearchExpression ParseAnd()
        {
            var items = new List<SearchExpression> { ParseUnary() };
            while (Peek is { } t && t.Kind != TokenKind.Close && !(t.Kind == TokenKind.Keyword && t.Keyword == Keyword.Or))
            {
                if (t is { Kind: TokenKind.Keyword, Keyword: Keyword.And })
                {
                    _index++;
                }

                items.Add(ParseUnary());
            }

            return Combine(SearchExpressionKind.All, items);
        }

        private SearchExpression ParseUnary()
        {
            if (Peek is { Kind: TokenKind.Minus } or { Kind: TokenKind.Keyword, Keyword: Keyword.Not })
            {
                _index++;
                return SearchExpression.Not(ParseUnary());
            }

            return ParsePrimary();
        }

        private SearchExpression ParsePrimary()
        {
            if (Peek is not { } t)
            {
                var end = tokens.Count == 0 ? 0 : tokens[^1].Position + tokens[^1].Text.Length;
                throw Error(SearchSyntaxErrorCode.UnexpectedEnd, end, string.Empty);
            }

            _index++;
            switch (t.Kind)
            {
                case TokenKind.Open:
                    var inner = ParseOr();
                    if (Peek is not { Kind: TokenKind.Close })
                    {
                        throw Error(SearchSyntaxErrorCode.MissingCloseParenthesis, t.Position, "(");
                    }

                    _index++;
                    return inner;
                case TokenKind.Word:
                    return TextTerm(SearchField.Text, t.Text, t);
                case TokenKind.Field:
                    return FieldTerm(t);
                default:
                    throw Error(SearchSyntaxErrorCode.UnexpectedToken, t.Position, t.Text);
            }
        }

        private static SearchExpression Combine(SearchExpressionKind kind, List<SearchExpression> items)
        {
            if (items.Count == 1)
            {
                return items[0];
            }

            // Flatten (a b) c → a b c so the canonical text reads back to the same tree.
            var flat = items.SelectMany(i => i.Kind == kind ? i.Children : [i]).ToArray();
            return kind == SearchExpressionKind.All ? SearchExpression.All(flat) : SearchExpression.Any(flat);
        }

        private static SearchExpression TextTerm(SearchField field, string value, Token t)
        {
            var text = value.Trim();
            if (text.Length == 0)
            {
                throw Error(SearchSyntaxErrorCode.MissingValue, t.Position, t.Text);
            }

            if (text.Length > SearchExpression.MaxTextLength)
            {
                throw Error(SearchSyntaxErrorCode.InvalidValue, t.Position, text);
            }

            return SearchExpression.Of(new SearchTerm(field, SearchComparison.Contains) { Text = text });
        }

        private SearchExpression FieldTerm(Token t)
        {
            var spec = Fields[t.FieldName!];
            var value = t.Text;
            if (value.Trim().Length == 0)
            {
                throw Error(SearchSyntaxErrorCode.MissingValue, t.Position, t.FieldName!);
            }

            var colon = t.Operator is ":" or "=";
            var folded = Fold(value.Trim());
            switch (spec.Field)
            {
                case SearchField.Text or SearchField.Name or SearchField.Path or SearchField.Content or SearchField.Description
                    or SearchField.Camera or SearchField.Artist or SearchField.Album or SearchField.Genre or SearchField.Codec:
                    RequireColon(t, colon);
                    return TextTerm(spec.Field, value, t);
                case SearchField.Width or SearchField.Height or SearchField.FrameRate:
                    return NumberTerm(spec.Field, t, value.Trim(), ParseCount);
                case SearchField.Duration:
                    return NumberTerm(SearchField.Duration, t, value.Trim(), ParseDuration);
                case SearchField.Taken:
                    return TakenTerm(t, value.Trim());
                case SearchField.Orientation:
                    RequireColon(t, colon);
                    return Lookup(OrientationValues, folded, t, o => new SearchTerm(SearchField.Orientation, SearchComparison.Equals) { Number = (long)o });
                case SearchField.Location or SearchField.VisuallySimilar or SearchField.Burst:
                    RequireColon(t, colon);
                    return Lookup(BooleanValues, folded, t, n => new SearchTerm(spec.Field, SearchComparison.Equals) { Number = n });
                case SearchField.MediaState:
                    RequireColon(t, colon);
                    return Lookup(MediaStateValues, folded.Replace(" ", string.Empty, StringComparison.Ordinal).Replace("-", string.Empty, StringComparison.Ordinal), t,
                        st => new SearchTerm(SearchField.MediaState, SearchComparison.Equals) { Number = (long)st });
                case SearchField.Extension:
                    RequireColon(t, colon);
                    var ext = folded.TrimStart('.');
                    if (ext.Length is 0 or > 32 || !ext.All(char.IsAsciiLetterOrDigit))
                    {
                        throw Error(SearchSyntaxErrorCode.InvalidValue, t.Position, value);
                    }

                    return SearchExpression.Of(new SearchTerm(SearchField.Extension, SearchComparison.Equals) { Text = ext });
                case SearchField.Kind:
                    RequireColon(t, colon);
                    return Lookup(KindValues, folded, t, k => new SearchTerm(SearchField.Kind, SearchComparison.Equals) { Number = (long)k });
                case SearchField.Storage:
                    RequireColon(t, colon);
                    return Lookup(StorageValues, folded, t, n => new SearchTerm(SearchField.Storage, SearchComparison.Equals) { Number = n });
                case SearchField.Favorite:
                    RequireColon(t, colon);
                    return Lookup(BooleanValues, folded, t, n => new SearchTerm(SearchField.Favorite, SearchComparison.Equals) { Number = n });
                case SearchField.Availability:
                    RequireColon(t, colon);
                    return Lookup(AvailabilityValues, folded, t, a => new SearchTerm(SearchField.Availability, SearchComparison.Equals) { Number = (long)a });
                case SearchField.Tag or SearchField.Collection or SearchField.Source:
                    RequireColon(t, colon);
                    var name = value.Trim();
                    if (name.Length > SearchExpression.MaxTextLength)
                    {
                        throw Error(SearchSyntaxErrorCode.InvalidValue, t.Position, name);
                    }

                    return SearchExpression.Of(new SearchTerm(spec.Field, SearchComparison.Equals) { Text = name, IncludeDescendants = spec.Descendants });
                case SearchField.Size:
                    return SizeTerm(t, value.Trim());
                case SearchField.Added:
                    return AddedTerm(t, value.Trim());
                default:
                    throw Error(SearchSyntaxErrorCode.UnknownField, t.Position, t.FieldName!);
            }
        }

        private static void RequireColon(Token t, bool colon)
        {
            if (!colon)
            {
                throw Error(SearchSyntaxErrorCode.InvalidValue, t.Position, t.FieldName + t.Operator);
            }
        }

        private static SearchExpression Lookup<T>(Dictionary<string, T> values, string key, Token t, Func<T, SearchTerm> make) =>
            values.TryGetValue(key, out var v) ? SearchExpression.Of(make(v)) : throw Error(SearchSyntaxErrorCode.InvalidValue, t.Position, t.Text);

        private static SearchExpression SizeTerm(Token t, string value)
        {
            var range = value.IndexOf("..", StringComparison.Ordinal);
            if (range >= 0)
            {
                if (t.Operator is not (":" or "="))
                {
                    throw Error(SearchSyntaxErrorCode.InvalidValue, t.Position, value);
                }

                var low = ParseSize(value[..range], t);
                var high = ParseSize(value[(range + 2)..], t);
                if (low > high)
                {
                    throw Error(SearchSyntaxErrorCode.InvalidValue, t.Position, value);
                }

                return SearchExpression.All(
                    SearchExpression.Of(new SearchTerm(SearchField.Size, SearchComparison.GreaterOrEqual) { Number = low }),
                    SearchExpression.Of(new SearchTerm(SearchField.Size, SearchComparison.LessOrEqual) { Number = high }));
            }

            var bytes = ParseSize(value, t);
            return SearchExpression.Of(new SearchTerm(SearchField.Size, ComparisonOf(t.Operator)) { Number = bytes });
        }

        /// <summary>A number condition ("width>=1920", "duration:1m..5m"); a range is inclusive at both ends.</summary>
        private static SearchExpression NumberTerm(SearchField field, Token t, string value, Func<string, Token, long> parse)
        {
            var range = value.IndexOf("..", StringComparison.Ordinal);
            if (range >= 0)
            {
                if (t.Operator is not (":" or "="))
                {
                    throw Error(SearchSyntaxErrorCode.InvalidValue, t.Position, value);
                }

                var low = parse(value[..range], t);
                var high = parse(value[(range + 2)..], t);
                if (low > high)
                {
                    throw Error(SearchSyntaxErrorCode.InvalidValue, t.Position, value);
                }

                return SearchExpression.All(
                    SearchExpression.Of(new SearchTerm(field, SearchComparison.GreaterOrEqual) { Number = low }),
                    SearchExpression.Of(new SearchTerm(field, SearchComparison.LessOrEqual) { Number = high }));
            }

            return SearchExpression.Of(new SearchTerm(field, ComparisonOf(t.Operator)) { Number = parse(value, t) });
        }

        /// <summary>A whole number of pixels or frames ("1920", "1920px").</summary>
        private static long ParseCount(string text, Token t)
        {
            var s = Fold(text.Trim());
            if (s.EndsWith("px", StringComparison.Ordinal))
            {
                s = s[..^2];
            }

            return long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n <= SearchExpression.MaxMediaNumber
                ? n
                : throw Error(SearchSyntaxErrorCode.InvalidValue, t.Position, text);
        }

        /// <summary>
        /// A playing time: "90" or "90s" (seconds), "500ms", "5m"/"5dk" (minutes), "2h"/"2sa" (hours), decimals allowed
        /// ("1.5h"), or a clock form "m:ss" / "h:mm:ss".
        /// </summary>
        private static long ParseDuration(string text, Token t)
        {
            var s = Fold(text.Trim()).Replace(',', '.');
            if (s.Contains(':', StringComparison.Ordinal))
            {
                var parts = s.Split(':');
                if (parts.Length is < 2 or > 3 || parts.Any(p => p.Length == 0 || !p.All(char.IsAsciiDigit)) || parts[1..].Any(p => p.Length != 2 || int.Parse(p, CultureInfo.InvariantCulture) > 59))
                {
                    throw Error(SearchSyntaxErrorCode.InvalidValue, t.Position, text);
                }

                long total = 0;
                foreach (var p in parts)
                {
                    total = checked(total * 60 + long.Parse(p, CultureInfo.InvariantCulture));
                }

                return Clamp(total * 1000, text, t);
            }

            var digits = 0;
            while (digits < s.Length && (char.IsAsciiDigit(s[digits]) || s[digits] == '.'))
            {
                digits++;
            }

            var unit = s[digits..].Trim();
            decimal multiplier = unit switch
            {
                "" or "s" or "sec" or "sn" => 1000m,
                "ms" => 1m,
                "m" or "min" or "dk" => 60_000m,
                "h" or "hr" or "sa" or "saat" => 3_600_000m,
                _ => -1m,
            };
            if (digits == 0 || multiplier < 0
                || !decimal.TryParse(s[..digits], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number)
                || number * multiplier > SearchExpression.MaxMediaNumber)
            {
                throw Error(SearchSyntaxErrorCode.InvalidValue, t.Position, text);
            }

            return (long)decimal.Round(number * multiplier);
        }

        private static long Clamp(long ms, string text, Token t) =>
            ms <= SearchExpression.MaxMediaNumber ? ms : throw Error(SearchSyntaxErrorCode.InvalidValue, t.Position, text);

        /// <summary>Like "added", but the dates are camera clock times: parsed as wall-clock values without a time zone.</summary>
        private static SearchExpression TakenTerm(Token t, string value)
        {
            var colon = t.Operator is ":" or "=";
            var folded = Fold(value);
            if (folded.Length >= 2 && folded[^1] is 'd' or 'g' && long.TryParse(folded[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out var days))
            {
                if (!colon || days is < 1 or > 36_500)
                {
                    throw Error(SearchSyntaxErrorCode.InvalidValue, t.Position, value);
                }

                return SearchExpression.Of(new SearchTerm(SearchField.Taken, SearchComparison.WithinDays) { Number = days });
            }

            var wallClock = new Parser([], TimeZoneInfo.Utc);
            SearchExpression Taken(SearchComparison c, long ms) => SearchExpression.Of(new SearchTerm(SearchField.Taken, c) { Number = ms });
            var range = value.IndexOf("..", StringComparison.Ordinal);
            if (range >= 0)
            {
                if (!colon)
                {
                    throw Error(SearchSyntaxErrorCode.InvalidValue, t.Position, value);
                }

                var (from, _) = wallClock.ParseDate(value[..range], t);
                var (_, to) = wallClock.ParseDate(value[(range + 2)..], t);
                if (from >= to)
                {
                    throw Error(SearchSyntaxErrorCode.InvalidValue, t.Position, value);
                }

                return SearchExpression.All(Taken(SearchComparison.GreaterOrEqual, from), Taken(SearchComparison.Less, to));
            }

            var (start, end) = wallClock.ParseDate(value, t);
            return t.Operator switch
            {
                ">" => Taken(SearchComparison.GreaterOrEqual, end),
                ">=" => Taken(SearchComparison.GreaterOrEqual, start),
                "<" => Taken(SearchComparison.Less, start),
                "<=" => Taken(SearchComparison.Less, end),
                _ => SearchExpression.All(Taken(SearchComparison.GreaterOrEqual, start), Taken(SearchComparison.Less, end)),
            };
        }

        private static SearchComparison ComparisonOf(string op) => op switch
        {
            "<" => SearchComparison.Less,
            "<=" => SearchComparison.LessOrEqual,
            ">" => SearchComparison.Greater,
            ">=" => SearchComparison.GreaterOrEqual,
            _ => SearchComparison.Equals,
        };

        private static long ParseSize(string text, Token t)
        {
            var s = text.Trim().ToUpperInvariant();
            var digits = 0;
            while (digits < s.Length && (char.IsAsciiDigit(s[digits]) || s[digits] is '.' or ','))
            {
                digits++;
            }

            var unit = s[digits..].Trim();
            long multiplier = unit switch
            {
                "" or "B" => 1,
                "K" or "KB" or "KIB" => Kib,
                "M" or "MB" or "MIB" => Kib * Kib,
                "G" or "GB" or "GIB" => Kib * Kib * Kib,
                "T" or "TB" or "TIB" => Kib * Kib * Kib * Kib,
                _ => -1,
            };
            if (digits == 0 || multiplier < 0
                || !decimal.TryParse(s[..digits].Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number))
            {
                throw Error(SearchSyntaxErrorCode.InvalidValue, t.Position, text);
            }

            var bytes = number * multiplier;
            if (bytes > long.MaxValue / 2)
            {
                throw Error(SearchSyntaxErrorCode.InvalidValue, t.Position, text);
            }

            return (long)decimal.Round(bytes);
        }

        private SearchExpression AddedTerm(Token t, string value)
        {
            var colon = t.Operator is ":" or "=";
            var folded = Fold(value);
            if (folded.Length >= 2 && folded[^1] is 'd' or 'g' && long.TryParse(folded[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out var days))
            {
                if (!colon || days is < 1 or > 36_500)
                {
                    throw Error(SearchSyntaxErrorCode.InvalidValue, t.Position, value);
                }

                return SearchExpression.Of(new SearchTerm(SearchField.Added, SearchComparison.WithinDays) { Number = days });
            }

            var range = value.IndexOf("..", StringComparison.Ordinal);
            if (range >= 0)
            {
                if (!colon)
                {
                    throw Error(SearchSyntaxErrorCode.InvalidValue, t.Position, value);
                }

                var (from, _) = ParseDate(value[..range], t);
                var (_, to) = ParseDate(value[(range + 2)..], t);
                if (from >= to)
                {
                    throw Error(SearchSyntaxErrorCode.InvalidValue, t.Position, value);
                }

                return Between(from, to);
            }

            var (start, end) = ParseDate(value, t);
            return t.Operator switch
            {
                ">" => Added(SearchComparison.GreaterOrEqual, end),
                ">=" => Added(SearchComparison.GreaterOrEqual, start),
                "<" => Added(SearchComparison.Less, start),
                "<=" => Added(SearchComparison.Less, end),
                _ => Between(start, end),
            };
        }

        private static SearchExpression Between(long from, long to) =>
            SearchExpression.All(Added(SearchComparison.GreaterOrEqual, from), Added(SearchComparison.Less, to));

        private static SearchExpression Added(SearchComparison c, long ms) =>
            SearchExpression.Of(new SearchTerm(SearchField.Added, c) { Number = ms });

        /// <summary>A date (yyyy, yyyy-MM, yyyy-MM-dd or yyyy-MM-ddTHH:mm, local time) as [start, end) in Unix milliseconds.</summary>
        private (long Start, long End) ParseDate(string text, Token t)
        {
            var s = text.Trim();
            string[] formats = ["yyyy", "yyyy-MM", "yyyy-MM-dd", "yyyy-MM-dd'T'HH:mm"];
            for (var f = 0; f < formats.Length; f++)
            {
                if (DateTime.TryParseExact(s, formats[f], CultureInfo.InvariantCulture, DateTimeStyles.None, out var local) && local.Year is >= 1900 and <= 9000)
                {
                    var next = f switch
                    {
                        0 => local.AddYears(1),
                        1 => local.AddMonths(1),
                        2 => local.AddDays(1),
                        _ => local.AddMinutes(1),
                    };
                    return (ToUtc(local), ToUtc(next));
                }
            }

            throw Error(SearchSyntaxErrorCode.InvalidValue, t.Position, text);
        }

        private long ToUtc(DateTime local)
        {
            var unspecified = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
            while (zone.IsInvalidTime(unspecified))
            {
                unspecified = unspecified.AddMinutes(30); // a daylight-saving gap at midnight: the first valid local time
            }

            return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(unspecified, zone), TimeSpan.Zero).ToUnixTimeMilliseconds();
        }
    }
}
