namespace ArchiveX.App.Services;

/// <summary>
/// Check #2 (CHECK2-015): fixed English messages of the application layer (exceptions and the file-operation journal's row details) shown
/// in the user's language. The application layer stays language-neutral (its texts are also logged); the UI looks a message up here and
/// falls back to a localized frame around the original text, so a Turkish UI never shows a bare English sentence.
/// </summary>
public static class DomainText
{
    private static readonly Dictionary<string, string> Keys = new(StringComparer.Ordinal)
    {
        ["The plan no longer exists."] = "DomainError_PlanGone",
        ["The plan was already approved or discarded."] = "DomainError_PlanAlreadyApproved",
        ["The file operation no longer exists."] = "DomainError_OperationGone",
        ["The file operation was not approved; nothing was changed."] = "DomainError_OperationNotApproved",
        ["Already in the Recycle Bin when the roll-back ran; restore it from there if needed."] = "DomainError_RecycledBeforeRollBack",
        ["Neither path holds the file that was moved; nothing was changed."] = "DomainError_NeitherPathHolds",
        ["The copy at the destination changed after ArchiveX wrote it; it was not deleted."] = "DomainError_CopyChangedNotDeleted",
        ["The copy at the destination changed after it was verified. The original was not removed."] = "DomainError_CopyChangedOriginalKept",
        ["The copy at the destination was replaced by another file; nothing was deleted."] = "DomainError_CopyReplaced",
        ["The copy did not match the original when read back."] = "DomainError_CopyMismatch",
        ["The file under this name is not the one that was renamed; nothing was changed."] = "DomainError_RenamedFileReplaced",
        ["The original changed after it was copied, so it was kept. The copy at the destination has the earlier content."] = "DomainError_OriginalChangedKept",
        ["The original changed after it was copied, so the verified copy was kept instead of rolled back."] = "DomainError_OriginalChangedCopyKept",
        ["The original was already in the Recycle Bin, so the move was completed instead of rolled back."] = "DomainError_MovedNotRolledBack",
        ["The original was no longer at its old place, so the copy was kept and recorded."] = "DomainError_OriginalGoneCopyRecorded",
        ["The original was no longer at its old place, so the verified copy was kept instead of rolled back."] = "DomainError_OriginalGoneCopyKept",
        ["The original's drive is not connected, so it was not removed. The verified copy is at the destination."] = "DomainError_OriginalOfflineNotRemoved",
        ["The original's drive is not connected, so the verified copy was kept instead of rolled back."] = "DomainError_OriginalOfflineCopyKept",
        ["The vault copy does not match its recorded SHA-256; run vault verification."] = "DomainError_VaultCopyMismatch",
        ["The verified copy disappeared before it was committed and another file now has the destination name."] = "DomainError_CopyVanished",
        ["Windows reported the original as recycled, but it is not in the Recycle Bin: it may have been deleted permanently by a Windows setting. The verified copy at the destination holds its content."] = "DomainError_NotInBinMoved",
        ["Windows reported the duplicate as recycled, but it is not in the Recycle Bin: it may have been deleted permanently by a Windows setting. The copy that was kept holds the same verified content."] = "DomainError_NotInBinDuplicate",
        ["An earlier file from this drive was not found in the Recycle Bin after Windows reported it recycled, so ArchiveX sent no further files from this drive to the Recycle Bin. The original was kept; the verified copy is at the destination."] = "DomainError_BinLatchedMove",
        ["An earlier file from this drive was not found in the Recycle Bin after Windows reported it recycled, so ArchiveX sent no further files from this drive to the Recycle Bin. This copy was not touched."] = "DomainError_BinLatchedDuplicate",
        ["Windows reported the file as recycled, but it is still there."] = "DomainError_RecycledStillThere",
        ["Windows reported the original as recycled, but it is still there."] = "DomainError_OriginalRecycledStillThere",
        ["The catalogued path changed since the plan was made."] = "DomainError_CataloguedPathChanged",
        ["The new path is already catalogued for another entry."] = "DomainError_PathCataloguedElsewhere",
        ["This device's identity must be renewed before metadata can be exported (the data folder appears to have been copied from another installation)."] = "DomainError_ImportIdentityExport",
        ["This device's identity must be renewed before metadata can be imported (the data folder appears to have been copied from another installation)."] = "DomainError_ImportIdentityImport",
        ["Only an import that has not been applied can be changed."] = "DomainError_ImportNotChangeable",
        ["A folder can only be mapped to a folder registered in this library."] = "DomainError_ImportFolderMapping",
        ["The conflicts of an applied or discarded import cannot be changed."] = "DomainError_ImportConflictsLocked",
        ["This import has already been applied or discarded."] = "DomainError_ImportFinished",
        ["Every conflict needs a decision before the import can be applied."] = "DomainError_ImportNeedsDecisions",
        ["An import that is being applied cannot be discarded."] = "DomainError_ImportApplying",
        ["A device name is required."] = "DomainError_DeviceNameRequired",
        ["The package preview is no longer available; inspect the package again."] = "DomainError_PluginPreviewGone",
        ["Only a newer version can replace the installed one."] = "DomainError_PluginNotNewer",
        ["A previous removal of this plugin has not finished."] = "DomainError_PluginRemovalPending",
        ["The export destination must be a full path outside the plugin folders."] = "DomainError_PluginExportDestination",
        ["A plugin export can only be saved as a plain data file (for example .csv, .json or .txt)."] = "DomainError_PluginExportType",
    };

    /// <summary>The message in the UI language: its own translation, or the translation of a frame around it.</summary>
    public static string Localize(string? message, ILocalizer l)
    {
        ArgumentNullException.ThrowIfNull(l);
        if (string.IsNullOrEmpty(message))
        {
            return string.Empty;
        }

        return Keys.TryGetValue(message, out var key) ? l.GetString(key) : l.Format("DomainError_Frame", message);
    }

    /// <summary>An exception's message without the " (Parameter 'x')" suffix of argument exceptions.</summary>
    public static string MessageOf(Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        return ex is ArgumentException { ParamName: { } name } a
            ? a.Message.Replace($" (Parameter '{name}')", string.Empty, StringComparison.Ordinal)
            : ex.Message;
    }

    /// <summary>Every mapped English message (localization tests).</summary>
    public static IReadOnlyCollection<string> Messages => Keys.Keys;

    public static string KeyOf(string message) => Keys[message];
}
