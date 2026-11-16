using System.Text;

namespace ArchiveX.Domain.Search;

/// <summary>
/// Normalization applied to both indexed text and queries.
/// SQLite's unicode61 tokenizer folds case and removes diacritics (ş→s, ü→u, ç→c, ö→o, ğ→g),
/// but treats Turkish dotless/dotted I as separate letters. Folding ı/İ here makes
/// "islak" find "ıslak" and "istanbul" find "İstanbul".
/// </summary>
public static class SearchText
{
    public static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            sb.Append(ch switch
            {
                'ı' => 'i',
                'İ' => 'I',
                _ => char.IsControl(ch) ? ' ' : ch,
            });
        }

        return sb.ToString();
    }
}
