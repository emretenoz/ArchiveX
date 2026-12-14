using ArchiveX.Application.Security;
using ArchiveX.Application.Storage;

namespace ArchiveX.Application.Sources;

/// <summary>Builds the <see cref="ExclusionPlan"/> of a registered folder with ArchiveX's own folders as they are now.</summary>
public sealed class ExclusionPlanFactory(PathProtection protection, IManagedStorageLocation vault)
{
    public async Task<ExclusionPlan> CreateAsync(string root, ExclusionSettings settings, CancellationToken cancellationToken = default)
    {
        var vaultRoot = await vault.GetRootAsync(cancellationToken).ConfigureAwait(false);
        return ExclusionPlan.Create(root, settings, protection.System, protection.OwnedRoots(vaultRoot));
    }
}
