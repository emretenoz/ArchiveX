using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace ArchiveX.App.Services;

/// <summary>
/// Phase 18 (ADR-138): speaks announcements through UI Automation <c>NotificationEvent</c>s raised on the main window's content, so
/// Narrator (and other screen readers that listen for notifications) read them without focus moving. Rate-limited by
/// <see cref="AnnouncementThrottle"/>. Also announces an <see cref="InfoBar"/> whose message changes while it is already open
/// (WinUI announces an InfoBar only when it opens).
/// </summary>
public sealed class UiaAnnouncer : IAnnouncer
{
    private readonly AnnouncementThrottle _throttle = new();
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<InfoBar, WatchedMarker> _watched = [];
    private readonly ILogger<UiaAnnouncer> _logger;
    private UIElement? _root;
    private DispatcherQueue? _queue;

    public UiaAnnouncer(ILogger<UiaAnnouncer> logger) => _logger = logger;

    public void Attach(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        _root = window.Content;
        _queue = window.DispatcherQueue;
    }

    public void Announce(string text, AnnouncementKind kind, string activity)
    {
        if (_queue is null || string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        if (!_queue.HasThreadAccess)
        {
            _queue.TryEnqueue(() => Announce(text, kind, activity));
            return;
        }

        switch (_throttle.Decide(text, kind, activity, DateTimeOffset.UtcNow, out var delay))
        {
            case AnnouncementDecision.Deliver:
                Raise(text.Trim(), kind, activity);
                break;
            case AnnouncementDecision.Defer:
                var timer = _queue.CreateTimer();
                timer.Interval = delay;
                timer.IsRepeating = false;
                timer.Tick += (t, _) =>
                {
                    t.Stop();
                    if (_throttle.TakePending(activity, DateTimeOffset.UtcNow) is { } pending)
                    {
                        Raise(pending, AnnouncementKind.Status, activity);
                    }
                };
                timer.Start();
                break;
        }
    }

    /// <summary>Announces message changes of every <see cref="InfoBar"/> under <paramref name="page"/> while the bar stays open.</summary>
    public void WatchInfoBars(FrameworkElement page)
    {
        ArgumentNullException.ThrowIfNull(page);
        foreach (var bar in Descendants(page).OfType<InfoBar>())
        {
            if (!_watched.TryAdd(bar, WatchedMarker.Instance))
            {
                continue; // already watched (pages are cached and loaded again)
            }

            bar.RegisterPropertyChangedCallback(InfoBar.MessageProperty, (sender, _) =>
            {
                if (sender is InfoBar { IsOpen: true, Message: { Length: > 0 } message } open)
                {
                    var title = open.Title;
                    var text = string.IsNullOrWhiteSpace(title) ? message : title + ". " + message;
                    Announce(text, open.Severity is InfoBarSeverity.Error or InfoBarSeverity.Warning ? AnnouncementKind.Important : AnnouncementKind.Status, "infobar");
                }
            });
        }
    }

    private void Raise(string text, AnnouncementKind kind, string activity)
    {
        if (_root is null)
        {
            return;
        }

        try
        {
            var peer = FrameworkElementAutomationPeer.FromElement(_root) ?? FrameworkElementAutomationPeer.CreatePeerForElement(_root);
            peer?.RaiseNotificationEvent(
                kind == AnnouncementKind.Important ? AutomationNotificationKind.Other : AutomationNotificationKind.ActionCompleted,
                kind == AnnouncementKind.Important ? AutomationNotificationProcessing.ImportantAll : AutomationNotificationProcessing.MostRecent,
                text,
                "ArchiveX." + activity);

            // Never the text itself: it can contain file names (PRIVACY.md).
            _logger.LogInformation("Accessibility notification raised: {Activity}, {Kind}, {Length} characters", activity, kind, text.Length);
        }
        catch (System.Runtime.InteropServices.COMException ex)
        {
            // An announcement must never break the action that caused it (no UIA client, window closing).
            _logger.LogDebug(ex, "Accessibility notification was not raised");
        }
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            yield return current;
            var count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(current);
            for (var i = 0; i < count; i++)
            {
                stack.Push(Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(current, i));
            }
        }
    }

    private sealed class WatchedMarker
    {
        public static readonly WatchedMarker Instance = new();
    }
}
