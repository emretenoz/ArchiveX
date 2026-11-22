namespace ArchiveX.App.Services;

/// <summary>How urgent a screen-reader announcement is (Phase 18, ADR-138).</summary>
public enum AnnouncementKind
{
    /// <summary>A status change ("12 results", "Import finished"). A newer status of the same activity replaces an unread one.</summary>
    Status = 0,

    /// <summary>Something the user must not miss (an error, a decision that is waiting). Never coalesced away.</summary>
    Important = 1,
}

/// <summary>
/// Speaks a short text through the platform's accessibility notification (UI Automation <c>NotificationEvent</c> in the app). It does
/// not move focus and shows nothing; the same information is always visible on screen as well.
/// </summary>
public interface IAnnouncer
{
    /// <param name="activity">Groups related announcements ("search", "import"); a status replaces an older one of the same activity.</param>
    void Announce(string text, AnnouncementKind kind, string activity);
}

/// <summary>An announcer that says nothing (tools, tests that do not care).</summary>
public sealed class SilentAnnouncer : IAnnouncer
{
    public void Announce(string text, AnnouncementKind kind, string activity)
    {
    }
}

/// <summary>What <see cref="AnnouncementThrottle"/> decided for one request.</summary>
public enum AnnouncementDecision
{
    Deliver,
    Suppress,
    Defer,
}

/// <summary>
/// Keeps announcements from flooding a screen reader (ADR-138): the same text within <see cref="RepeatWindow"/> is dropped, and status
/// announcements of one activity are spoken at most once per <see cref="MinimumInterval"/> — a burst is deferred and only the newest
/// text of the burst is spoken when the interval ends. Important announcements are delivered at once (identical repeats still
/// dropped). Not thread-safe: the app calls it on the UI thread.
/// </summary>
public sealed class AnnouncementThrottle
{
    public static readonly TimeSpan RepeatWindow = TimeSpan.FromSeconds(3);

    public static readonly TimeSpan MinimumInterval = TimeSpan.FromSeconds(1.5);

    private readonly Dictionary<string, (string Text, DateTimeOffset At)> _lastByActivity = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _pending = new(StringComparer.Ordinal);
    private (string Text, DateTimeOffset At)? _lastAny;

    /// <summary>Decides for a request at <paramref name="now"/>. On <see cref="AnnouncementDecision.Defer"/> call
    /// <see cref="TakePending"/> after <paramref name="delay"/>.</summary>
    public AnnouncementDecision Decide(string text, AnnouncementKind kind, string activity, DateTimeOffset now, out TimeSpan delay)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(activity);
        delay = TimeSpan.Zero;
        text = text.Trim();
        if (text.Length == 0)
        {
            return AnnouncementDecision.Suppress;
        }

        if (_lastAny is { } any && any.Text == text && now - any.At < RepeatWindow)
        {
            return AnnouncementDecision.Suppress;
        }

        if (kind == AnnouncementKind.Status && _lastByActivity.TryGetValue(activity, out var last) && now - last.At < MinimumInterval)
        {
            var hadPending = _pending.ContainsKey(activity);
            _pending[activity] = text;
            delay = MinimumInterval - (now - last.At);
            return hadPending ? AnnouncementDecision.Suppress : AnnouncementDecision.Defer; // one timer per burst
        }

        Record(text, activity, now);
        return AnnouncementDecision.Deliver;
    }

    /// <summary>The newest deferred text of <paramref name="activity"/> (null when none or when it repeats the last spoken text).</summary>
    public string? TakePending(string activity, DateTimeOffset now)
    {
        if (!_pending.Remove(activity, out var text))
        {
            return null;
        }

        if (_lastAny is { } any && any.Text == text && now - any.At < RepeatWindow)
        {
            return null;
        }

        Record(text, activity, now);
        return text;
    }

    private void Record(string text, string activity, DateTimeOffset now)
    {
        _lastByActivity[activity] = (text, now);
        _lastAny = (text, now);
    }
}
