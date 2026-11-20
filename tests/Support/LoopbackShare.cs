namespace ArchiveX.Tests.Support;

/// <summary>
/// Phase 15: reaches a disposable test folder through the loopback administrative share (<c>\\localhost\C$\…</c>), so network-share
/// code paths (SMB redirector, UNC paths, network storage class) run against synthetic data on this PC only. No share is created,
/// mapped or authenticated; when the account cannot use the administrative share the tests that need it are skipped.
/// </summary>
public static class LoopbackShare
{
    public const string SkipReason =
        "The loopback administrative share (\\\\localhost\\C$) is not reachable for this account (no admin share access, or the Server service is off).";

    /// <summary>The UNC form of a local folder through <c>\\localhost\X$</c>, or null when it cannot be reached.</summary>
    public static string? ToUnc(string localPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localPath);
        var full = Path.GetFullPath(localPath);
        if (full.Length < 3 || full[1] != ':' || full[2] != '\\')
        {
            return null;
        }

        var unc = $@"\\localhost\{char.ToUpperInvariant(full[0])}${full[2..]}";
        try
        {
            return Directory.Exists(unc) ? unc : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
