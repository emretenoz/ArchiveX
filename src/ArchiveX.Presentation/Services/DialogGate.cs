namespace ArchiveX.App.Services;

/// <summary>
/// One modal dialog at a time per window (audit AUD-008, Phase 11). A WinUI window can show only one <c>ContentDialog</c>: a
/// second <c>ShowAsync</c> throws, and the click handlers that end up showing dialogs are <c>async void</c>, so a double click on
/// "Restore" (whose validation takes a while before its dialog appears) or a shortcut pressed while a dialog was open ended the
/// process. A request that arrives while a dialog is open is answered like "Cancel" without showing anything. UI thread only.
/// </summary>
public sealed class DialogGate
{
    private int _depth;

    /// <summary>The main window's gate (ArchiveX has one window).</summary>
    public static DialogGate Main { get; } = new();

    public bool IsOpen => _depth > 0;

    /// <summary>Requests answered with <c>whenBusy</c> because a dialog was already open (diagnostics and tests).</summary>
    public int Refused { get; private set; }

    /// <summary>Shows a dialog through <paramref name="show"/> unless one is already open.</summary>
    public async Task<T> RunAsync<T>(Func<Task<T>> show, T whenBusy)
    {
        ArgumentNullException.ThrowIfNull(show);
        if (_depth > 0)
        {
            Refused++;
            return whenBusy;
        }

        _depth++;
        try
        {
            return await show();
        }
        finally
        {
            _depth--;
        }
    }
}
