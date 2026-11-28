using System.Globalization;
using System.Text;

namespace ArchiveX.Application.FileOperations;

// Phase 20 (ADR-151): the rename engine's naming templates. A template is data, not code: literal text plus a closed set of tokens,
// each with at most one validated argument. Nothing in a template is evaluated, looked up by name at run time or passed to a shell.

/// <summary>How the new name's letters are cased (applied to the name, never to the extension; see <see cref="ExtensionCase"/>).</summary>
public enum NameCase
{
    Keep = 0,
    Lower = 1,
    Upper = 2,

    /// <summary>First letter of each word upper case, the rest lower case (in the plan's culture: Turkish "i" becomes "İ").</summary>
    Title = 3,
}

/// <summary>The extension itself is never changed (it decides how Windows opens the file); only its letter case may be.</summary>
public enum ExtensionCase
{
    Keep = 0,
    Lower = 1,
    Upper = 2,
}

/// <summary>The order in which counters are given out (and the order of the preview).</summary>
public enum RenameOrder
{
    /// <summary>By folder, then current file name (ordinal, ignoring case).</summary>
    Name = 0,

    /// <summary>By last-modified time, then name.</summary>
    Modified = 1,

    /// <summary>By capture date from media analysis (files without one last), then name.</summary>
    Taken = 2,
}

/// <summary>What a bulk rename should do. Stored in presets and workflow configurations as plain values (WorkflowConfiguration).</summary>
public sealed record RenameSpec
{
    /// <summary>The new name without extension, for example <c>Trip {taken:yyyy-MM-dd} {n:3}</c>. <c>{name}</c> keeps the current name.</summary>
    public required string Template { get; init; }

    /// <summary>Optional literal text to replace in the result of the template (not a regular expression).</summary>
    public string? Find { get; init; }

    public string Replace { get; init; } = string.Empty;

    public bool MatchCase { get; init; }

    public NameCase Case { get; init; }

    public ExtensionCase ExtensionCase { get; init; }

    public int CounterStart { get; init; } = 1;

    public int CounterStep { get; init; } = 1;

    public RenameOrder Order { get; init; }

    /// <summary>Related files (same folder, same name, another extension: RAW + JPEG, sidecars) get the same new name. On by default.</summary>
    public bool KeepRelatedTogether { get; init; } = true;

    /// <summary>Culture for letter case (for example <c>tr-TR</c>); null or empty for culture-independent casing.</summary>
    public string? CultureName { get; init; }

    public const int MaxFindLength = 255;
    public const int MaxCounter = 1_000_000_000;
}

/// <summary>Why a template cannot be used. Each value has a localized text (FileOp_Template_*).</summary>
public enum TemplateProblem
{
    None = 0,
    Empty,
    TooLong,
    UnclosedBrace,
    StrayBrace,
    UnknownToken,
    BadArgument,
    InvalidCharacter,
    BadCounter,
    BadFind,
}

public sealed class RenameTemplateException : Exception
{
    public RenameTemplateException(TemplateProblem problem, string message)
        : base(message) => Problem = problem;

    public RenameTemplateException()
    {
    }

    public RenameTemplateException(string message)
        : base(message)
    {
    }

    public RenameTemplateException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public TemplateProblem Problem { get; }
}

/// <summary>Everything a template can use about one file. Values that are not known are null (the row is then skipped, never guessed).</summary>
public sealed record RenameInput(string FileName, string FolderName, DateTimeOffset? ModifiedUtc, DateTime? TakenLocal, int? Width, int? Height, long Counter);

/// <summary>A parsed template. Immutable and safe to share.</summary>
public sealed class RenameTemplate
{
    public const int MaxLength = 255;
    public const string DefaultDateFormat = "yyyy-MM-dd";
    private const int MaxFormatLength = 32;
    private const int MaxCounterWidth = 9;

    /// <summary>The token names, for help text and validation. This is the complete list.</summary>
    public static IReadOnlyList<string> Tokens { get; } = ["name", "ext", "n", "modified", "taken", "folder", "width", "height"];

    private readonly IReadOnlyList<Part> _parts;

    private RenameTemplate(string text, IReadOnlyList<Part> parts)
    {
        Text = text;
        _parts = parts;
    }

    public string Text { get; }

    public bool UsesCounter => _parts.Any(p => p.Token == "n");

    public bool UsesMedia => _parts.Any(p => p.Token is "taken" or "width" or "height");

    private sealed record Part(string? Literal, string? Token, string? Argument);

    /// <summary>Parses and validates <paramref name="template"/>. Throws <see cref="RenameTemplateException"/> naming the problem.</summary>
    public static RenameTemplate Parse(string? template)
    {
        if (string.IsNullOrEmpty(template) || template.Trim().Length == 0)
        {
            throw new RenameTemplateException(TemplateProblem.Empty, "The naming template is empty.");
        }

        if (template.Length > MaxLength)
        {
            throw new RenameTemplateException(TemplateProblem.TooLong, $"The naming template is longer than {MaxLength} characters.");
        }

        var parts = new List<Part>();
        var literal = new StringBuilder();
        for (var i = 0; i < template.Length; i++)
        {
            var c = template[i];
            if (c == '{')
            {
                if (i + 1 < template.Length && template[i + 1] == '{')
                {
                    literal.Append('{');
                    i++;
                    continue;
                }

                var end = template.IndexOf('}', i + 1);
                if (end < 0)
                {
                    throw new RenameTemplateException(TemplateProblem.UnclosedBrace, "A '{' in the naming template has no closing '}'.");
                }

                if (literal.Length > 0)
                {
                    parts.Add(new Part(literal.ToString(), null, null));
                    literal.Clear();
                }

                parts.Add(ParseToken(template[(i + 1)..end]));
                i = end;
                continue;
            }

            if (c == '}')
            {
                if (i + 1 < template.Length && template[i + 1] == '}')
                {
                    literal.Append('}');
                    i++;
                    continue;
                }

                throw new RenameTemplateException(TemplateProblem.StrayBrace, "A '}' in the naming template has no opening '{'.");
            }

            if (!IsAllowedLiteral(c))
            {
                throw new RenameTemplateException(TemplateProblem.InvalidCharacter,
                    "The naming template contains a character that file names cannot contain (\\ / : * ? \" < > | or a control character).");
            }

            literal.Append(c);
        }

        if (literal.Length > 0)
        {
            parts.Add(new Part(literal.ToString(), null, null));
        }

        return new RenameTemplate(template, parts);
    }

    /// <summary>Validates the parts of a spec other than the template (counter, find text). Throws <see cref="RenameTemplateException"/>.</summary>
    public static void ValidateSpec(RenameSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        Parse(spec.Template);
        if (spec.CounterStart is < 0 or > RenameSpec.MaxCounter || spec.CounterStep is < 1 or > 1000)
        {
            throw new RenameTemplateException(TemplateProblem.BadCounter, "The counter must start between 0 and 1,000,000,000 and step by 1 to 1,000.");
        }

        if (spec.Find is { Length: > RenameSpec.MaxFindLength } || spec.Replace.Length > RenameSpec.MaxFindLength
            || (spec.Replace.Length > 0 && spec.Replace.Any(c => !IsAllowedLiteral(c))))
        {
            throw new RenameTemplateException(TemplateProblem.BadFind, "The find or replace text is too long or contains a character file names cannot contain.");
        }

        if (!Enum.IsDefined(spec.Case) || !Enum.IsDefined(spec.ExtensionCase) || !Enum.IsDefined(spec.Order))
        {
            throw new RenameTemplateException(TemplateProblem.BadArgument, "Unknown case or order option.");
        }

        _ = CultureOf(spec); // throws for an unknown culture name
    }

    /// <summary>
    /// The new file name for one file: the template, then find/replace, then letter case, then the original extension (only its case may
    /// change). Returns null when a token has no value for this file (<see cref="Domain.FileOperations.OperationIssue.TokenUnavailable"/>).
    /// The result is not yet checked against file-name rules; the planner does that.
    /// </summary>
    public string? Apply(RenameSpec spec, RenameInput input)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(input);
        var culture = CultureOf(spec);
        var extension = Path.GetExtension(input.FileName);
        var stem = Path.GetFileNameWithoutExtension(input.FileName);
        var result = new StringBuilder();
        foreach (var part in _parts)
        {
            if (part.Literal is { } text)
            {
                result.Append(text);
                continue;
            }

            var value = Evaluate(part, input, stem, extension);
            if (value is null)
            {
                return null;
            }

            result.Append(value);
        }

        var name = result.ToString();
        if (!string.IsNullOrEmpty(spec.Find))
        {
            name = name.Replace(spec.Find, spec.Replace, spec.MatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
        }

        name = spec.Case switch
        {
            NameCase.Lower => name.ToLower(culture),
            NameCase.Upper => name.ToUpper(culture),
            NameCase.Title => culture.TextInfo.ToTitleCase(name.ToLower(culture)),
            _ => name,
        };
        extension = spec.ExtensionCase switch
        {
            ExtensionCase.Lower => extension.ToLowerInvariant(),
            ExtensionCase.Upper => extension.ToUpperInvariant(),
            _ => extension,
        };
        return name + extension;
    }

    private static string? Evaluate(Part part, RenameInput input, string stem, string extension) => part.Token switch
    {
        "name" => stem,
        "ext" => extension.TrimStart('.'),
        "folder" => input.FolderName,
        "n" => input.Counter.ToString(part.Argument is { } w ? "D" + w : "D", CultureInfo.InvariantCulture),
        "modified" => input.ModifiedUtc is { } m ? m.ToLocalTime().ToString(part.Argument ?? DefaultDateFormat, CultureInfo.InvariantCulture) : null,
        "taken" => input.TakenLocal is { } t ? t.ToString(part.Argument ?? DefaultDateFormat, CultureInfo.InvariantCulture) : null,
        "width" => input.Width?.ToString(CultureInfo.InvariantCulture),
        "height" => input.Height?.ToString(CultureInfo.InvariantCulture),
        _ => throw new InvalidOperationException("Unknown token " + part.Token),
    };

    private static Part ParseToken(string body)
    {
        var colon = body.IndexOf(':', StringComparison.Ordinal);
        var name = (colon < 0 ? body : body[..colon]).Trim().ToLowerInvariant();
        var argument = colon < 0 ? null : body[(colon + 1)..];
        if (!Tokens.Contains(name))
        {
            throw new RenameTemplateException(TemplateProblem.UnknownToken,
                $"'{{{body}}}' is not a naming token. Available: {string.Join(", ", Tokens.Select(t => "{" + t + "}"))}.");
        }

        switch (name)
        {
            case "n":
                if (argument is not null && (!int.TryParse(argument, NumberStyles.None, CultureInfo.InvariantCulture, out var width) || width is < 1 or > MaxCounterWidth))
                {
                    throw new RenameTemplateException(TemplateProblem.BadArgument, "The counter width must be a number from 1 to 9, for example {n:3}.");
                }

                break;
            case "modified" or "taken":
                if (argument is not null && !IsSafeDateFormat(argument))
                {
                    throw new RenameTemplateException(TemplateProblem.BadArgument,
                        "A date format may use only y, M, d, H, h, m, s and the separators - _ . and space, for example {taken:yyyy-MM-dd}.");
                }

                break;
            default:
                if (argument is not null)
                {
                    throw new RenameTemplateException(TemplateProblem.BadArgument, $"The token {{{name}}} takes no argument.");
                }

                break;
        }

        return new Part(null, name, argument);
    }

    /// <summary>Only date and time letters and separators: the formatted value can never contain a path separator or a colon.</summary>
    private static bool IsSafeDateFormat(string format) =>
        format.Length is > 0 and <= MaxFormatLength && format.All(c => c is 'y' or 'M' or 'd' or 'H' or 'h' or 'm' or 's' or '-' or '_' or '.' or ' ')
        && format.Any(c => c is 'y' or 'M' or 'd' or 'H' or 'h' or 'm' or 's');

    private static bool IsAllowedLiteral(char c) =>
        c >= 0x20 && c is not '\\' and not '/' and not ':' and not '*' and not '?' and not '"' and not '<' and not '>' and not '|' && (c < 0x7F || c > 0x9F);

    private static CultureInfo CultureOf(RenameSpec spec)
    {
        if (string.IsNullOrWhiteSpace(spec.CultureName))
        {
            return CultureInfo.InvariantCulture;
        }

        try
        {
            return CultureInfo.GetCultureInfo(spec.CultureName, predefinedOnly: true);
        }
        catch (CultureNotFoundException ex)
        {
            throw new RenameTemplateException(TemplateProblem.BadArgument, "Unknown culture for letter case: " + spec.CultureName + " (" + ex.Message + ")");
        }
    }
}
