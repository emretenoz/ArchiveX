using ArchiveX.Domain.Search;

namespace ArchiveX.App.Services;

/// <summary>
/// Check #2 (CHECK2-027): the spoken name of a button inside a list row names the row too ("Resume: Move of 3 files to D:\Archive"),
/// so a screen reader user can tell the Resume buttons of two interrupted tasks apart. The row text is untrusted (file and folder names)
/// and is neutralised for display (bidi controls, control characters, length).
/// </summary>
public static class RowActionNames
{
    public const int MaxContextLength = 160;

    public static string For(ILocalizer l, string actionKey, string? rowText)
    {
        ArgumentNullException.ThrowIfNull(l);
        return ForText(l, l.GetString(actionKey), rowText);
    }

    public static string ForText(ILocalizer l, string? action, string? rowText)
    {
        ArgumentNullException.ThrowIfNull(l);
        var context = UntrustedText.ForDisplay(rowText?.Trim(), MaxContextLength);
        var verb = UntrustedText.ForDisplay(action, MaxContextLength);
        return context.Length == 0 ? verb : l.Format("RowAction_Format", verb, context);
    }
}
