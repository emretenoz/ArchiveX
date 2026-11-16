using ArchiveX.Application.Preview;

namespace ArchiveX.Preview.Text;

/// <summary>Maps extensions of text files to the dialect used for read-only syntax coloring.</summary>
public static class TextLanguages
{
    private static readonly Dictionary<string, TextLanguage> ByExtension = new(StringComparer.Ordinal)
    {
        ["cs"] = TextLanguage.CSharp,
        ["csx"] = TextLanguage.CSharp,
        ["java"] = TextLanguage.CSharp,
        ["c"] = TextLanguage.CSharp,
        ["h"] = TextLanguage.CSharp,
        ["cpp"] = TextLanguage.CSharp,
        ["hpp"] = TextLanguage.CSharp,
        ["go"] = TextLanguage.CSharp,
        ["rs"] = TextLanguage.CSharp,
        ["kt"] = TextLanguage.CSharp,
        ["swift"] = TextLanguage.CSharp,
        ["js"] = TextLanguage.JavaScript,
        ["mjs"] = TextLanguage.JavaScript,
        ["cjs"] = TextLanguage.JavaScript,
        ["jsx"] = TextLanguage.JavaScript,
        ["ts"] = TextLanguage.TypeScript,
        ["tsx"] = TextLanguage.TypeScript,
        ["mts"] = TextLanguage.TypeScript,
        ["json"] = TextLanguage.Json,
        ["jsonc"] = TextLanguage.Json,
        ["geojson"] = TextLanguage.Json,
        ["xml"] = TextLanguage.Xml,
        ["xaml"] = TextLanguage.Xml,
        ["csproj"] = TextLanguage.Xml,
        ["props"] = TextLanguage.Xml,
        ["targets"] = TextLanguage.Xml,
        ["config"] = TextLanguage.Xml,
        ["resx"] = TextLanguage.Xml,
        ["resw"] = TextLanguage.Xml,
        ["svg"] = TextLanguage.Xml,
        ["plist"] = TextLanguage.Xml,
        ["manifest"] = TextLanguage.Xml,
        ["html"] = TextLanguage.Html,
        ["htm"] = TextLanguage.Html,
        ["xhtml"] = TextLanguage.Html,
        ["css"] = TextLanguage.Css,
        ["scss"] = TextLanguage.Css,
        ["less"] = TextLanguage.Css,
        ["py"] = TextLanguage.Python,
        ["pyw"] = TextLanguage.Python,
        ["md"] = TextLanguage.Markdown,
        ["markdown"] = TextLanguage.Markdown,
        ["ini"] = TextLanguage.Ini,
        ["cfg"] = TextLanguage.Ini,
        ["conf"] = TextLanguage.Ini,
        ["toml"] = TextLanguage.Ini,
        ["properties"] = TextLanguage.Ini,
        ["env"] = TextLanguage.Ini,
        ["editorconfig"] = TextLanguage.Ini,
        ["gitconfig"] = TextLanguage.Ini,
        ["yml"] = TextLanguage.Yaml,
        ["yaml"] = TextLanguage.Yaml,
        ["ps1"] = TextLanguage.PowerShell,
        ["psm1"] = TextLanguage.PowerShell,
        ["psd1"] = TextLanguage.PowerShell,
        ["sh"] = TextLanguage.Shell,
        ["bash"] = TextLanguage.Shell,
        ["zsh"] = TextLanguage.Shell,
        ["sql"] = TextLanguage.Sql,
        ["csv"] = TextLanguage.Csv,
        ["tsv"] = TextLanguage.Csv,
    };

    private static readonly HashSet<string> PlainTextExtensions = new(StringComparer.Ordinal)
    {
        "txt", "text", "log", "nfo", "srt", "vtt", "bat", "cmd", "gitignore", "gitattributes", "dockerfile",
        "makefile", "rb", "php", "lua", "r", "vb", "fs", "gradle", "diff", "patch", "rtf", "tex", "bib",
    };

    public static TextLanguage FromExtension(string? extension) =>
        extension is not null && ByExtension.TryGetValue(extension.ToLowerInvariant(), out var language) ? language : TextLanguage.Plain;

    /// <summary>True for extensions ArchiveX treats as text (content must still decode as text).</summary>
    public static bool IsTextExtension(string? extension) =>
        extension is not null && (ByExtension.ContainsKey(extension.ToLowerInvariant()) || PlainTextExtensions.Contains(extension.ToLowerInvariant()));
}
