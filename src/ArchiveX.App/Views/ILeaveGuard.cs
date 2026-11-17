namespace ArchiveX.App.Views;

/// <summary>
/// A page whose work in progress would be lost or cancelled by leaving it (Phase 11). The main window asks before navigating
/// away; a page that is not busy answers immediately.
/// </summary>
public interface ILeaveGuard
{
    /// <summary>Null when leaving is harmless; otherwise the confirmation to show (title, text, leave button).</summary>
    (string Title, string Text, string Leave)? LeaveWarning { get; }
}
