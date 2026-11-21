using System.Globalization;
using System.Text.Json;
using ArchiveX.Plugin;

namespace ArchiveX.Sample.MetadataClassifier;

/// <summary>
/// Deterministic rules over the metadata ArchiveX sends (no file is ever opened; the plugin could not open one anyway):
/// <list type="bullet">
/// <item><c>kind:&lt;kind&gt;</c> — ArchiveX's own category (image, video, audio, document, archive, other).</item>
/// <item><c>size:small</c> (&lt; 1 MiB), <c>size:medium</c> (&lt; 100 MiB), <c>size:large</c>.</item>
/// <item><c>year:&lt;yyyy&gt;</c> — year of the recorded modification time (UTC).</item>
/// <item><c>favorite</c> — the user's favorite flag.</item>
/// <item><c>tagged</c> / <c>untagged</c> — only when the user granted the optional tag permission.</item>
/// </list>
/// It keeps a small state file in its data folder (number of runs), to show how plugin data is stored and removed.
/// </summary>
public sealed class ClassifierPlugin : IArchiveXPlugin, IMetadataClassifier
{
    private const long OneMiB = 1024 * 1024;
    private bool _tags;
    private string? _stateFile;

    public async ValueTask InitializeAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        _tags = context.GrantedPermissions.Contains(PluginPermissions.ReadTags);
        _stateFile = Path.Combine(context.DataDirectory, "classifier-state.json");
        var state = await ReadStateAsync(cancellationToken).ConfigureAwait(false);
        await File.WriteAllTextAsync(_stateFile, JsonSerializer.Serialize(state with { Sessions = state.Sessions + 1 }), cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<IReadOnlyList<ItemLabels>> ClassifyAsync(IReadOnlyList<CatalogItem> items, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(items);
        var result = new List<ItemLabels>(items.Count);
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            result.Add(new ItemLabels(item.Id, Classify(item, _tags)));
        }

        return ValueTask.FromResult<IReadOnlyList<ItemLabels>>(result);
    }

    /// <summary>The rules, as a pure function (unit-tested without a host).</summary>
    public static IReadOnlyList<string> Classify(CatalogItem item, bool useTags)
    {
        ArgumentNullException.ThrowIfNull(item);
        var labels = new List<string>(5)
        {
            "kind:" + item.Kind,
            item.SizeBytes < OneMiB ? "size:small" : item.SizeBytes < 100 * OneMiB ? "size:medium" : "size:large",
            "year:" + item.ModifiedUtc.UtcDateTime.Year.ToString(CultureInfo.InvariantCulture),
        };
        if (item.IsFavorite)
        {
            labels.Add("favorite");
        }

        if (useTags && item.Tags is { } tags)
        {
            labels.Add(tags.Count > 0 ? "tagged" : "untagged");
        }

        return labels;
    }

    private async Task<State> ReadStateAsync(CancellationToken ct)
    {
        try
        {
            return File.Exists(_stateFile) ? JsonSerializer.Deserialize<State>(await File.ReadAllTextAsync(_stateFile!, ct).ConfigureAwait(false)) ?? new State(0) : new State(0);
        }
        catch (JsonException)
        {
            return new State(0); // a damaged state file only resets the counter
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed record State(int Sessions);
}
