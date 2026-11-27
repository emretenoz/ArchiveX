using ArchiveX.Application.Integrity;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Recovery;
using ArchiveX.Application.Storage;
using ArchiveX.Storage.Hashing;
using ArchiveX.Storage.Import;
using ArchiveX.Storage.Integrity;
using ArchiveX.Storage.Vault;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ArchiveX.Storage;

public static class DependencyInjection
{
    public static IServiceCollection AddArchiveXStorage(this IServiceCollection services)
    {
        services.AddSingleton<IContentHasher, Sha256ContentHasher>();
        services.AddSingleton<BlobGate>();
        services.AddSingleton<ManagedImporter>();
        services.AddSingleton<IManagedImporter>(sp => sp.GetRequiredService<ManagedImporter>());
        services.AddSingleton<IImportRecovery, ImportRecovery>();

        // Reliability: verification, duplicate hashing, import batches, staging cleanup.
        services.AddSingleton<ManagedBlobVerifier>();
        services.AddSingleton<IJobHandler, BlobVerificationJobHandler>();
        services.AddSingleton<IJobHandler, DuplicateAnalysisJobHandler>();
        services.AddSingleton<IJobHandler, ImportBatchJobHandler>();
        services.AddSingleton<IJobHandler, BlobRestoreJobHandler>();
        services.AddSingleton<ITemporaryArtifactSource, StagingArtifactSource>();

        // Phase 19: file operations — the planner and service (Application types) are registered here with the Windows primitives they
        // need, so a composition without this layer has no way to change files; the store comes from Infrastructure.
        services.TryAddSingleton(new Application.FileOperations.FileOperationOptions());
        services.AddSingleton<Application.FileOperations.FileOperationPlanner>();
        services.AddSingleton<Application.FileOperations.FileOperationService>();
        services.AddSingleton<Application.FileOperations.IFileOperationService>(sp => sp.GetRequiredService<Application.FileOperations.FileOperationService>());
        services.AddSingleton<Application.FileOperations.FileComparisonService>();
        services.AddSingleton<Application.FileOperations.IFileOperationFileSystem, FileOperations.WindowsFileOperationFileSystem>();
        services.AddSingleton<FileOperations.FileOperationExecutor>();
        services.AddSingleton<IJobHandler, FileOperations.FileOperationJobHandler>();
        return services;
    }
}
