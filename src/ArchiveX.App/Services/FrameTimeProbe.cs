using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace ArchiveX.App.Services;

/// <summary>
/// Phase 11 frame-time harness (opt-in measurement tool, never active in normal use). When <c>ARCHIVEX_FRAME_PROBE</c> names
/// an output file, the first library page shown scrolls its list, then its grid, through the catalog at a fixed speed while
/// every rendered frame is timed (<see cref="CompositionTarget.Rendering"/>); incremental page loads, container recycling and
/// thumbnail requests all happen as in real use. Results (frame interval percentiles, frames over 33 ms, rows loaded) are
/// appended to the file as Markdown table rows. Used with a copy of the 1M synthetic catalog (docs/PERFORMANCE.md).
/// </summary>
internal static class FrameTimeProbe
{
    private static bool _started;

    /// <summary>
    /// Check #2 (CHECK2-030): honoured only together with an isolated data folder (<c>ARCHIVEX_DATA_DIR</c>), as every measurement setup
    /// uses, and only for a fully qualified <c>.md</c> file. A normal installation ignores the variable, so another program cannot make
    /// ArchiveX scroll on its own or append to a file of its choosing (docs/PRIVACY.md, docs/PERFORMANCE.md §14.3).
    /// </summary>
    public static string? OutputPath { get; } = Resolve(Environment.GetEnvironmentVariable("ARCHIVEX_FRAME_PROBE"), Environment.GetEnvironmentVariable("ARCHIVEX_DATA_DIR"));

    internal static string? Resolve(string? probe, string? dataDir) =>
        probe is { Length: > 0 } p && dataDir is { Length: > 0 } && Path.IsPathFullyQualified(p)
            && string.Equals(Path.GetExtension(p), ".md", StringComparison.OrdinalIgnoreCase)
            ? p
            : null;

    public static bool IsEnabled => OutputPath is not null;

    /// <summary>Runs once per process: measures <paramref name="list"/>, switches to the grid, measures <paramref name="grid"/>.</summary>
    public static async Task RunOnceAsync(ListViewBase list, ListViewBase grid, Action<bool> setGrid, Func<int> loadedRows, string label, Func<string, Task<double>>? searchFirstPageMs = null)
    {
        if (!IsEnabled || _started)
        {
            return;
        }

        _started = true;
        await Task.Delay(1500); // let the first page, thumbnails and the count settle
        var rows = new StringBuilder();
        rows.AppendLine();
        rows.AppendLine(CultureInfo.InvariantCulture, $"### Frame times while scrolling ({label}, {DateTime.Now:yyyy-MM-dd HH:mm})");
        rows.AppendLine();
        rows.AppendLine("| View | Frames | Duration s | Distance px | p50 ms | p95 ms | p99 ms | max ms | > 33 ms | > 50 ms | Rows loaded after |");
        rows.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        rows.AppendLine(await MeasureAsync("List", list, loadedRows));
        setGrid(true);
        await Task.Delay(1500);
        rows.AppendLine(await MeasureAsync("Grid", grid, loadedRows));
        setGrid(false);
        if (searchFirstPageMs is not null)
        {
            // Search in the real app (foreground window): time from submitting the text to the first page shown.
            string[] words = ["tatil", "invoice", "beach", "rapor", "concert", "backup", "design"];
            var times = new List<double>();
            await searchFirstPageMs(words[0]); // warm-up
            foreach (var word in words)
            {
                times.Add(await searchFirstPageMs(word));
            }

            await searchFirstPageMs(string.Empty);
            times.Sort();
            rows.AppendLine();
            rows.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Search, first page shown (real app, {times.Count} words): p50 {times[times.Count / 2]:N0} ms, max {times[^1]:N0} ms."));
        }

        File.AppendAllText(OutputPath!, rows.ToString(), Encoding.UTF8);
    }

    private static async Task<string> MeasureAsync(string name, ListViewBase view, Func<int> loadedRows)
    {
        if (FindScrollViewer(view) is not { } scroller)
        {
            return $"| {name} | — | — | — | — | — | — | — | — | — | scroll viewer not found |";
        }

        var intervals = new List<double>(4096);
        var clock = Stopwatch.StartNew();
        TimeSpan? last = null;
        var done = new TaskCompletionSource();
        const int Frames = 900;              // ≈ 15 s at 60 Hz
        var speed = scroller.ViewportHeight * 0.25; // a quarter of the viewport per frame: fast, continuous scrolling
        var distance = 0.0;

        void OnRendering(object? sender, object e)
        {
            var now = ((Microsoft.UI.Xaml.Media.RenderingEventArgs)e).RenderingTime;
            if (last is { } previous && now > previous)
            {
                intervals.Add((now - previous).TotalMilliseconds);
            }

            last = now;
            distance += speed;
            scroller.ChangeView(null, scroller.VerticalOffset + speed, null, disableAnimation: true);
            if (intervals.Count >= Frames)
            {
                CompositionTarget.Rendering -= OnRendering;
                done.TrySetResult();
            }
        }

        scroller.ChangeView(null, 0, null, disableAnimation: true);
        await Task.Delay(500);
        CompositionTarget.Rendering += OnRendering;
        await done.Task;
        clock.Stop();
        scroller.ChangeView(null, 0, null, disableAnimation: true);

        intervals.Sort();
        double P(double q) => intervals[Math.Min(intervals.Count - 1, (int)Math.Ceiling(q * intervals.Count) - 1)];
        var c = CultureInfo.InvariantCulture;
        return string.Create(c,
            $"| {name} | {intervals.Count} | {clock.Elapsed.TotalSeconds:N1} | {distance:N0} | {P(0.50):N1} | {P(0.95):N1} | {P(0.99):N1} | {intervals[^1]:N1} | {intervals.Count(i => i > 33.4)} | {intervals.Count(i => i > 50)} | {loadedRows():N0} |");
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        if (root is ScrollViewer viewer)
        {
            return viewer;
        }

        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            if (FindScrollViewer(VisualTreeHelper.GetChild(root, i)) is { } found)
            {
                return found;
            }
        }

        return null;
    }
}
