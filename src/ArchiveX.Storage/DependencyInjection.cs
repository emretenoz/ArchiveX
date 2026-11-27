using ArchiveX.Application.Integrity;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Recovery;
using ArchiveX.Application.Storage;
using ArchiveX.Storage.Hashing;
using ArchiveX.Storage.Import;
using ArchiveX.Storage.Integrity;
using ArchiveX.Storage.Vault;
using Microsoft.Extensions.DependencyInjection;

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

        // Phase 19: file operations — Windows primitives, the executor and its job (planner and service: Application; store: Infrastructure)
        services.AddSingleton<Application.FileOperations.IFileOperationFileSystem, FileOperations.WindowsFileOperationFileSystem>();
        services.AddSingleton<FileOperations.FileOperationExecutor>();
        services.AddSingleton<IJobHandler, FileOperations.FileOperationJobHandler>();
        return services;
    }
}
