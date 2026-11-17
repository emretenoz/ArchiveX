using ArchiveX.Domain.Organization;

namespace ArchiveX.App.ViewModels;

/// <summary>Builds the collection hierarchy from the flat list the service returns.</summary>
public static class CollectionTree
{
    public sealed record Entry(LibraryCollection Collection, int Depth);

    /// <summary>Depth-first, children after their parent, siblings in the given (name) order. Orphans become roots.</summary>
    public static IReadOnlyList<Entry> Flatten(IReadOnlyList<LibraryCollection> collections)
    {
        ArgumentNullException.ThrowIfNull(collections);
        var ids = collections.Select(c => c.Id).ToHashSet();
        var byParent = collections.ToLookup(c => c.ParentId is { } p && ids.Contains(p) ? p : (Guid?)null);
        var result = new List<Entry>(collections.Count);
        var visited = new HashSet<Guid>();

        void Visit(Guid? parent, int depth)
        {
            foreach (var child in byParent[parent])
            {
                if (visited.Add(child.Id))
                {
                    result.Add(new Entry(child, depth));
                    Visit(child.Id, depth + 1);
                }
            }
        }

        Visit(null, 0);
        return result;
    }

    /// <summary>The collection and all of its descendants (a collection cannot move into any of them).</summary>
    public static HashSet<Guid> SelfAndDescendants(IReadOnlyList<LibraryCollection> collections, Guid id)
    {
        ArgumentNullException.ThrowIfNull(collections);
        var byParent = collections.Where(c => c.ParentId is not null).ToLookup(c => c.ParentId!.Value);
        var result = new HashSet<Guid> { id };
        var queue = new Queue<Guid>([id]);
        while (queue.Count > 0)
        {
            foreach (var child in byParent[queue.Dequeue()])
            {
                if (result.Add(child.Id))
                {
                    queue.Enqueue(child.Id);
                }
            }
        }

        return result;
    }
}
