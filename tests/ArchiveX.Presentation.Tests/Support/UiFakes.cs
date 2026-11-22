using System.Globalization;
using System.Xml.Linq;
using ArchiveX.App.Services;
using ArchiveX.Application.Preview;

namespace ArchiveX.Presentation.Tests.Support;

/// <summary>
/// The app's real string resources (<c>src/ArchiveX.App/Strings/{lang}/Resources.resw</c>), read without MRT. A key the code
/// asks for that does not exist throws, so a view model that would show "[Missing_Key]" fails its test.
/// </summary>
public sealed class ResourceFileLocalizer : ILocalizer
{
    private static readonly Dictionary<string, IReadOnlyDictionary<string, string>> Cache = new(StringComparer.Ordinal);
    private readonly IReadOnlyDictionary<string, string> _strings;

    public ResourceFileLocalizer(string language = "en-US")
    {
        Language = language;
        lock (Cache)
        {
            if (!Cache.TryGetValue(language, out var strings))
            {
                strings = XDocument.Load(Path.Combine(Repository.Root, "src", "ArchiveX.App", "Strings", language, "Resources.resw"))
                    .Root!.Elements("data")
                    .ToDictionary(e => e.Attribute("name")!.Value, e => e.Element("value")?.Value ?? string.Empty, StringComparer.Ordinal);
                Cache[language] = strings;
            }

            _strings = strings;
        }
    }

    public string Language { get; }

    /// <summary>Every key requested so far (tests assert on what a view model showed).</summary>
    public List<string> Requested { get; } = [];

    public string GetString(string key)
    {
        // MRT uses "Key/Property" in code for the "Key.Property" entries x:Uid uses.
        var name = key.Replace('/', '.');
        lock (Requested)
        {
            Requested.Add(name);
        }

        return _strings.TryGetValue(name, out var value)
            ? value
            : throw new KeyNotFoundException($"Resource key '{name}' does not exist in {Language}.");
    }

    public string Format(string key, params object[] args) => string.Format(CultureInfo.CurrentCulture, GetString(key), args);

    /// <summary>The formatted text for comparisons in tests.</summary>
    public string Text(string key, params object[] args) => args.Length == 0 ? GetString(key) : Format(key, args);
}

/// <summary>Runs queued work immediately on the calling thread; timers fire only when a test says so.</summary>
public sealed class InlineDispatcher : IUiDispatcher
{
    public List<ManualTimer> Timers { get; } = [];

    public bool IsShutDown { get; set; }

    public int Enqueued { get; private set; }

    public bool TryEnqueue(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (IsShutDown)
        {
            return false;
        }

        Enqueued++;
        action();
        return true;
    }

    public IUiTimer CreateTimer(TimeSpan interval)
    {
        var timer = new ManualTimer(interval);
        Timers.Add(timer);
        return timer;
    }
}

public sealed class ManualTimer(TimeSpan interval) : IUiTimer
{
    public TimeSpan Interval { get; } = interval;

    public bool IsRunning { get; private set; }

    public int Restarts { get; private set; }

    public event EventHandler? Tick;

    public void Restart()
    {
        IsRunning = true;
        Restarts++;
    }

    public void Cancel() => IsRunning = false;

    /// <summary>Simulates the interval elapsing (only when running, like the real timer).</summary>
    public void Elapse()
    {
        if (IsRunning)
        {
            IsRunning = false;
            Tick?.Invoke(this, EventArgs.Empty);
        }
    }
}

/// <summary>A decoded image stand-in that records what it was made from.</summary>
public sealed record FakeImage(string Origin, int Width, int Height);

public sealed class FakeImageFactory : IImageFactory
{
    private int _created;

    public int Created => Volatile.Read(ref _created);

    public Task<object> FromEncodedAsync(ReadOnlyMemory<byte> encoded, int decodePixelWidth)
    {
        Interlocked.Increment(ref _created);
        return Task.FromResult<object>(new FakeImage("encoded", decodePixelWidth, 0));
    }

    public object FromRaster(RasterImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        Interlocked.Increment(ref _created);
        return new FakeImage("raster", image.Width, image.Height);
    }

    public Task<object> AnimatedAsync(ReadOnlyMemory<byte> bytes)
    {
        Interlocked.Increment(ref _created);
        return Task.FromResult<object>(new FakeImage("animated", 0, 0));
    }
}

internal static class Repository
{
    public static string Root { get; } = Find();

    private static string Find()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "ArchiveX.sln")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Repository root (ArchiveX.sln) not found above " + AppContext.BaseDirectory);
    }
}

/// <summary>Phase 18: records announcements a view model asked for (the app speaks them through UI Automation).</summary>
public sealed class RecordingAnnouncer : IAnnouncer
{
    private readonly List<(string Text, AnnouncementKind Kind, string Activity)> _said = [];

    public IReadOnlyList<(string Text, AnnouncementKind Kind, string Activity)> Said
    {
        get
        {
            lock (_said)
            {
                return [.. _said];
            }
        }
    }

    public void Announce(string text, AnnouncementKind kind, string activity)
    {
        lock (_said)
        {
            _said.Add((text, kind, activity));
        }
    }
}
