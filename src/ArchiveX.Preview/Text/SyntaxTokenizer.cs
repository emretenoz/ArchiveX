using ArchiveX.Application.Preview;

namespace ArchiveX.Preview.Text;

public enum TokenKind
{
    Keyword = 1,
    StringLiteral,
    Comment,
    Number,

    /// <summary>Markup tag names, INI sections, CSS selectors.</summary>
    Tag,

    /// <summary>Attribute names, JSON/YAML keys, variables.</summary>
    Key,

    /// <summary>Markdown headings.</summary>
    Heading,
}

public readonly record struct SyntaxToken(int Start, int Length, TokenKind Kind);

/// <summary>
/// A deliberately small, line-based tokenizer for read-only coloring. It never evaluates anything; unknown input is
/// simply left uncolored. Multi-line constructs (block comments, triple-quoted strings, code fences) are carried
/// between lines through <c>state</c>, so lines can be colored independently once each line's start state is known.
/// </summary>
public static class SyntaxTokenizer
{
    /// <summary>Lines longer than this are not colored (they are shown as plain text).</summary>
    public const int MaxColoredLineLength = 4000;

    private const int StateNormal = 0;
    private const int StateBlockComment = 1;
    private const int StateMarkupComment = 2;
    private const int StateTripleDouble = 3;
    private const int StateTripleSingle = 4;
    private const int StateCodeFence = 5;
    private const int StatePowerShellBlock = 6;

    private sealed record Rules(
        string[] LineComments,
        (string Start, string End)? BlockComment,
        string Quotes,
        HashSet<string> Keywords,
        bool KeysBeforeColon = false,
        char VariablePrefix = '\0',
        bool TripleQuotes = false);

    private static readonly HashSet<string> CSharpKeywords = Words(
        "abstract as async await base bool break byte case catch char checked class const continue decimal default delegate do double else enum event explicit extern false finally fixed float for foreach get goto if implicit in init int interface internal is lock long namespace new null object operator out override params partial private protected public readonly record ref required return sbyte sealed set short sizeof stackalloc static string struct switch this throw true try typeof uint ulong unchecked unsafe ushort using var virtual void volatile when where while with yield " +
        "func fn let mut impl pub use mod match loop package import extends implements final def val");

    private static readonly HashSet<string> JavaScriptKeywords = Words(
        "async await break case catch class const continue debugger default delete do else export extends false finally for from function get if import in instanceof let new null of return set static super switch this throw true try typeof undefined var void while with yield");

    private static readonly HashSet<string> TypeScriptKeywords = Words(
        string.Join(' ', JavaScriptKeywords) + " abstract any as boolean declare enum implements interface keyof namespace never number private protected public readonly string symbol type unknown");

    private static readonly HashSet<string> PythonKeywords = Words(
        "False None True and as assert async await break class continue def del elif else except finally for from global if import in is lambda nonlocal not or pass raise return try while with yield self");

    private static readonly HashSet<string> LiteralKeywords = Words("true false null yes no on off True False Null ~");

    private static readonly HashSet<string> PowerShellKeywords = Words(
        "begin break catch class continue data do dynamicparam else elseif end enum exit filter finally for foreach function if in param process return switch throw trap try until using while");

    private static readonly HashSet<string> ShellKeywords = Words(
        "if then else elif fi case esac for while until do done in function return local export readonly select time echo exit");

    private static readonly HashSet<string> SqlKeywords = new(
        Words("select from where and or not insert into values update set delete create table index view drop alter add join left right inner outer on as group by order having limit offset union all distinct null is in like between case when then else end primary key foreign references default unique check begin commit rollback transaction with exists asc desc integer text real blob"),
        StringComparer.OrdinalIgnoreCase);

    private static readonly Rules CLike = new(["//"], ("/*", "*/"), "\"'", CSharpKeywords);
    private static readonly Rules JavaScriptRules = new(["//"], ("/*", "*/"), "\"'`", JavaScriptKeywords);
    private static readonly Rules TypeScriptRules = new(["//"], ("/*", "*/"), "\"'`", TypeScriptKeywords);
    private static readonly Rules JsonRules = new(["//"], ("/*", "*/"), "\"", LiteralKeywords, KeysBeforeColon: true);
    private static readonly Rules CssRules = new([], ("/*", "*/"), "\"'", Words("important"), KeysBeforeColon: true);
    private static readonly Rules PythonRules = new(["#"], null, "\"'", PythonKeywords, TripleQuotes: true);
    private static readonly Rules YamlRules = new(["#"], null, "\"'", LiteralKeywords, KeysBeforeColon: true);
    private static readonly Rules PowerShellRules = new(["#"], ("<#", "#>"), "\"'", PowerShellKeywords, VariablePrefix: '$');
    private static readonly Rules ShellRules = new(["#"], null, "\"'", ShellKeywords, VariablePrefix: '$');
    private static readonly Rules SqlRules = new(["--"], ("/*", "*/"), "'", SqlKeywords);
    private static readonly Rules CsvRules = new([], null, "\"", []);

    /// <summary>Tokenizes one line. <paramref name="state"/> is the state at the line start and is updated to its end.</summary>
    public static void Tokenize(string line, TextLanguage language, ref int state, List<SyntaxToken>? tokens)
    {
        ArgumentNullException.ThrowIfNull(line);
        if (line.Length > MaxColoredLineLength)
        {
            tokens = null; // too long to color; still track the state as well as possible
        }

        switch (language)
        {
            case TextLanguage.Plain:
                return;
            case TextLanguage.Xml or TextLanguage.Html:
                Markup(line, ref state, tokens);
                return;
            case TextLanguage.Markdown:
                Markdown(line, ref state, tokens);
                return;
            case TextLanguage.Ini:
                Ini(line, tokens);
                return;
            default:
                Code(line, RulesFor(language), ref state, tokens);
                return;
        }
    }

    private static Rules RulesFor(TextLanguage language) => language switch
    {
        TextLanguage.JavaScript => JavaScriptRules,
        TextLanguage.TypeScript => TypeScriptRules,
        TextLanguage.Json => JsonRules,
        TextLanguage.Css => CssRules,
        TextLanguage.Python => PythonRules,
        TextLanguage.Yaml => YamlRules,
        TextLanguage.PowerShell => PowerShellRules,
        TextLanguage.Shell => ShellRules,
        TextLanguage.Sql => SqlRules,
        TextLanguage.Csv => CsvRules,
        _ => CLike,
    };

    private static void Code(string s, Rules r, ref int state, List<SyntaxToken>? tokens)
    {
        var i = 0;
        var blockState = r.BlockComment?.Start == "<#" ? StatePowerShellBlock : StateBlockComment;

        if (state is StateBlockComment or StatePowerShellBlock && r.BlockComment is { } bc)
        {
            var end = s.IndexOf(bc.End, StringComparison.Ordinal);
            if (end < 0)
            {
                Add(tokens, 0, s.Length, TokenKind.Comment);
                return;
            }

            Add(tokens, 0, end + bc.End.Length, TokenKind.Comment);
            i = end + bc.End.Length;
            state = StateNormal;
        }
        else if (state is StateTripleDouble or StateTripleSingle)
        {
            var quote = state == StateTripleDouble ? "\"\"\"" : "'''";
            var end = s.IndexOf(quote, StringComparison.Ordinal);
            if (end < 0)
            {
                Add(tokens, 0, s.Length, TokenKind.StringLiteral);
                return;
            }

            Add(tokens, 0, end + 3, TokenKind.StringLiteral);
            i = end + 3;
            state = StateNormal;
        }
        else
        {
            state = StateNormal;
        }

        while (i < s.Length)
        {
            var c = s[i];

            if (r.BlockComment is { } block && string.CompareOrdinal(s, i, block.Start, 0, block.Start.Length) == 0)
            {
                var end = s.IndexOf(block.End, i + block.Start.Length, StringComparison.Ordinal);
                if (end < 0)
                {
                    Add(tokens, i, s.Length - i, TokenKind.Comment);
                    state = blockState;
                    return;
                }

                Add(tokens, i, end + block.End.Length - i, TokenKind.Comment);
                i = end + block.End.Length;
                continue;
            }

            if (r.LineComments.Any(lc => string.CompareOrdinal(s, i, lc, 0, lc.Length) == 0))
            {
                Add(tokens, i, s.Length - i, TokenKind.Comment);
                return;
            }

            if (r.TripleQuotes && i + 2 < s.Length && (c == '"' || c == '\'') && s[i + 1] == c && s[i + 2] == c)
            {
                var quote = new string(c, 3);
                var end = s.IndexOf(quote, i + 3, StringComparison.Ordinal);
                if (end < 0)
                {
                    Add(tokens, i, s.Length - i, TokenKind.StringLiteral);
                    state = c == '"' ? StateTripleDouble : StateTripleSingle;
                    return;
                }

                Add(tokens, i, end + 3 - i, TokenKind.StringLiteral);
                i = end + 3;
                continue;
            }

            if (r.Quotes.Contains(c, StringComparison.Ordinal))
            {
                var end = StringEnd(s, i);
                var kind = r.KeysBeforeColon && NextNonSpace(s, end) == ':' ? TokenKind.Key : TokenKind.StringLiteral;
                Add(tokens, i, end - i, kind);
                i = end;
                continue;
            }

            if (char.IsAsciiDigit(c) || (c == '.' && i + 1 < s.Length && char.IsAsciiDigit(s[i + 1]) && (i == 0 || !IsWord(s[i - 1]))))
            {
                if (i > 0 && IsWord(s[i - 1]))
                {
                    i++;
                    continue;
                }

                var end = i;
                while (end < s.Length && (char.IsAsciiLetterOrDigit(s[end]) || s[end] is '.' or '_'))
                {
                    end++;
                }

                Add(tokens, i, end - i, TokenKind.Number);
                i = end;
                continue;
            }

            if (r.VariablePrefix != '\0' && c == r.VariablePrefix && i + 1 < s.Length && (IsWord(s[i + 1]) || s[i + 1] == '{'))
            {
                var end = i + 1;
                while (end < s.Length && (IsWord(s[end]) || s[end] is ':' or '{' or '}'))
                {
                    end++;
                }

                Add(tokens, i, end - i, TokenKind.Key);
                i = end;
                continue;
            }

            if (IsWordStart(c))
            {
                var end = i + 1;
                while (end < s.Length && (IsWord(s[end]) || (r.KeysBeforeColon && s[end] == '-')))
                {
                    end++;
                }

                var word = s[i..end];
                if (r.KeysBeforeColon && NextNonSpace(s, end) == ':' && !r.Keywords.Contains(word))
                {
                    Add(tokens, i, end - i, TokenKind.Key);
                }
                else if (r.Keywords.Contains(word))
                {
                    Add(tokens, i, end - i, TokenKind.Keyword);
                }

                i = end;
                continue;
            }

            i++;
        }
    }

    private static void Markup(string s, ref int state, List<SyntaxToken>? tokens)
    {
        var i = 0;
        if (state == StateMarkupComment)
        {
            var end = s.IndexOf("-->", StringComparison.Ordinal);
            if (end < 0)
            {
                Add(tokens, 0, s.Length, TokenKind.Comment);
                return;
            }

            Add(tokens, 0, end + 3, TokenKind.Comment);
            i = end + 3;
        }

        state = StateNormal;
        while (i < s.Length)
        {
            if (string.CompareOrdinal(s, i, "<!--", 0, 4) == 0)
            {
                var end = s.IndexOf("-->", i + 4, StringComparison.Ordinal);
                if (end < 0)
                {
                    Add(tokens, i, s.Length - i, TokenKind.Comment);
                    state = StateMarkupComment;
                    return;
                }

                Add(tokens, i, end + 3 - i, TokenKind.Comment);
                i = end + 3;
                continue;
            }

            if (s[i] == '<' && i + 1 < s.Length && (char.IsLetter(s[i + 1]) || s[i + 1] is '/' or '?' or '!'))
            {
                var nameStart = i + 1;
                while (nameStart < s.Length && s[nameStart] is '/' or '?' or '!')
                {
                    nameStart++;
                }

                var nameEnd = nameStart;
                while (nameEnd < s.Length && (IsWord(s[nameEnd]) || s[nameEnd] is ':' or '-' or '.'))
                {
                    nameEnd++;
                }

                Add(tokens, i, nameEnd - i, TokenKind.Tag);
                i = nameEnd;

                // Attributes until '>' (tags spanning several lines are colored per line, approximately).
                while (i < s.Length && s[i] != '>')
                {
                    if (s[i] is '"' or '\'')
                    {
                        var end = StringEnd(s, i);
                        Add(tokens, i, end - i, TokenKind.StringLiteral);
                        i = end;
                    }
                    else if (IsWordStart(s[i]))
                    {
                        var end = i;
                        while (end < s.Length && (IsWord(s[end]) || s[end] is ':' or '-' or '.'))
                        {
                            end++;
                        }

                        Add(tokens, i, end - i, TokenKind.Key);
                        i = end;
                    }
                    else
                    {
                        i++;
                    }
                }

                if (i < s.Length)
                {
                    Add(tokens, i, 1, TokenKind.Tag);
                    i++;
                }

                continue;
            }

            i++;
        }
    }

    private static void Markdown(string s, ref int state, List<SyntaxToken>? tokens)
    {
        var trimmed = s.TrimStart();
        if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
        {
            Add(tokens, 0, s.Length, TokenKind.Keyword);
            state = state == StateCodeFence ? StateNormal : StateCodeFence;
            return;
        }

        if (state == StateCodeFence)
        {
            Add(tokens, 0, s.Length, TokenKind.StringLiteral);
            return;
        }

        state = StateNormal;
        if (trimmed.StartsWith('#'))
        {
            Add(tokens, 0, s.Length, TokenKind.Heading);
            return;
        }

        if (trimmed.StartsWith('>'))
        {
            Add(tokens, 0, s.Length, TokenKind.Comment);
            return;
        }

        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == '`')
            {
                var end = s.IndexOf('`', i + 1);
                if (end < 0)
                {
                    return;
                }

                Add(tokens, i, end + 1 - i, TokenKind.StringLiteral);
                i = end;
            }
        }
    }

    private static void Ini(string s, List<SyntaxToken>? tokens)
    {
        var start = 0;
        while (start < s.Length && char.IsWhiteSpace(s[start]))
        {
            start++;
        }

        if (start >= s.Length)
        {
            return;
        }

        if (s[start] is ';' or '#')
        {
            Add(tokens, start, s.Length - start, TokenKind.Comment);
            return;
        }

        if (s[start] == '[')
        {
            Add(tokens, start, s.Length - start, TokenKind.Tag);
            return;
        }

        var eq = s.IndexOfAny(['=', ':'], start);
        if (eq > start)
        {
            Add(tokens, start, eq - start, TokenKind.Key);
            var value = eq + 1;
            while (value < s.Length && char.IsWhiteSpace(s[value]))
            {
                value++;
            }

            if (value < s.Length)
            {
                Add(tokens, value, s.Length - value, TokenKind.StringLiteral);
            }
        }
    }

    private static int StringEnd(string s, int start)
    {
        var quote = s[start];
        for (var i = start + 1; i < s.Length; i++)
        {
            if (s[i] == '\\')
            {
                i++;
                continue;
            }

            if (s[i] == quote)
            {
                return i + 1;
            }
        }

        return s.Length; // unterminated: color to the end of the line
    }

    private static char NextNonSpace(string s, int index)
    {
        while (index < s.Length && s[index] is ' ' or '\t')
        {
            index++;
        }

        return index < s.Length ? s[index] : '\0';
    }

    private static bool IsWordStart(char c) => char.IsLetter(c) || c is '_' or '@' or '#';

    private static bool IsWord(char c) => char.IsLetterOrDigit(c) || c == '_';

    private static void Add(List<SyntaxToken>? tokens, int start, int length, TokenKind kind)
    {
        if (tokens is not null && length > 0)
        {
            tokens.Add(new SyntaxToken(start, length, kind));
        }
    }

    private static HashSet<string> Words(string words) =>
        new(words.Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
}
