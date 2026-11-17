using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Catalog;

namespace ArchiveX.App.Services;

/// <summary>How the library shows its items.</summary>
public enum LibraryViewMode
{
    List = 0,
    Grid = 1,
}

/// <summary>
/// What a library view looked like when it was left: the query (search, filters, sort), the selected item ids and the first
/// visible item. Only the request is kept, never the rows: coming back re-runs the query, so the list is never stale.
/// </summary>
public sealed record LibraryViewState(
    ItemQuery Query,
    bool SortChosenByUser,
    IReadOnlyList<Guid> SelectedIds,
    Guid? AnchorId,
    bool FilterPanelOpen,
    DateTimeOffset SavedUtc);

/// <summary>
/// Per-session memory of view state across page navigation (Phase 11). Pages are not cached by the frame (a cached
/// LibraryPage would serve every section with one instance), so each view model saves its state here when its page is left
/// and takes it back when the same destination is shown again. Entries expire after <see cref="MaxAge"/> and the store keeps
/// at most <see cref="Capacity"/> destinations. In memory only: nothing is persisted.
/// </summary>
public sealed class NavigationStateStore
{
    public const int Capacity = 32;

    private readonly IClock _clock;
    private readonly Dictionary<string, LibraryViewState> _library = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public NavigationStateStore(IClock clock) => _clock = clock;

    /// <summary>State older than this is discarded (the user has moved on; defaults are less surprising).</summary>
    public TimeSpan MaxAge { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>List or grid; shared by every library destination for this session.</summary>
    public LibraryViewMode LibraryViewMode { get; set; }

    public void SaveLibrary(string destination, LibraryViewState state)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(state);
        lock (_gate)
        {
            _library[destination] = state with { SavedUtc = _clock.UtcNow };
            if (_library.Count > Capacity)
            {
                var oldest = _library.MinBy(kv => kv.Value.SavedUtc).Key;
                _library.Remove(oldest);
            }
        }
    }

    /// <summary>The saved state of <paramref name="destination"/>, or null when there is none or it expired.</summary>
    public LibraryViewState? GetLibrary(string destination)
    {
        lock (_gate)
        {
            if (!_library.TryGetValue(destination, out var state))
            {
                return null;
            }

            if (_clock.UtcNow - state.SavedUtc > MaxAge)
            {
                _library.Remove(destination);
                return null;
            }

            return state;
        }
    }

    public void Forget(string destination)
    {
        lock (_gate)
        {
            _library.Remove(destination);
        }
    }
}
