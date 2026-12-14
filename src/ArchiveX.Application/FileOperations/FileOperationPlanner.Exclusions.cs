using ArchiveX.Application.Sources;

namespace ArchiveX.Application.FileOperations;

/// <summary>ADR-171: nothing is moved into an excluded folder (it would vanish from the library), and a copy there is not catalogued.</summary>
public sealed partial class FileOperationPlanner
{
    private async Task<bool> IsExcludedAsync(Dictionary<Guid, ExclusionPlan> plans, OperationSourceInfo source, string folder, string vaultRoot,
        CancellationToken cancellationToken)
    {
        if (!plans.TryGetValue(source.Id, out var plan))
        {
            var settings = await _store.GetExclusionSettingsAsync(source.Id, cancellationToken).ConfigureAwait(false);
            plan = ExclusionPlan.Create(source.RootPath, settings, _protection.System, _protection.OwnedRoots(vaultRoot));
            plans[source.Id] = plan;
        }

        return plan.Excludes(folder);
    }
}
