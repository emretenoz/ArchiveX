using ArchiveX.App.Services;
using ArchiveX.App.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ArchiveX.App;

public static class PresentationServiceCollectionExtensions
{
    /// <summary>
    /// View models and presentation services. The host adds the UI seams (<see cref="ILocalizer"/>, <see cref="IUiDispatcher"/>,
    /// <see cref="IImageFactory"/>, <see cref="IIncrementalCollectionFactory"/>, <see cref="AppFacts"/>); tests add fakes. The
    /// app and the presentation tests use this same composition.
    /// </summary>
    public static IServiceCollection AddArchiveXPresentation(this IServiceCollection services)
    {
        services.TryAddSingleton<StartupState>();
        services.TryAddSingleton(AppFacts.Unknown);
        services.TryAddSingleton<IIncrementalCollectionFactory, IncrementalCollectionFactory>();
        services.TryAddSingleton<NavigationStateStore>();
        services.TryAddSingleton<IAnnouncer, SilentAnnouncer>(); // Phase 18: the app registers its UI Automation announcer first
        services.AddSingleton<ExternalOpen>();
        services.AddTransient<PreviewViewModel>();
        services.AddTransient<DashboardViewModel>();
        services.AddTransient<SettingsViewModel>();
        services.AddTransient<ContentIndexSettingsViewModel>();
        services.AddTransient<MediaAnalysisSettingsViewModel>();
        services.AddTransient<LibraryViewModel>();
        services.AddTransient<SourcesViewModel>();
        services.AddTransient<CollectionsViewModel>();
        services.AddTransient<TagsViewModel>();
        services.AddTransient<BackgroundTasksViewModel>();
        services.AddTransient<IntegrityViewModel>();
        services.AddTransient<DuplicatesViewModel>();
        services.AddTransient<ActivityViewModel>();
        services.AddTransient<TrashViewModel>();
        services.AddTransient<RecoveryViewModel>();
        services.AddTransient<DiagnosticsViewModel>();
        services.AddTransient<AutomationViewModel>();
        services.AddTransient<DeviceSyncViewModel>();
        services.AddTransient<PluginsViewModel>();
        services.AddTransient<FileOperationLauncher>(); // Phase 19
        services.AddTransient<FileOperationsViewModel>();
        services.AddTransient<RenameDialogViewModel>(); // Phase 20
        services.AddTransient<TransferPresetsViewModel>(); // Phase 20 completion (ADR-167)
        services.AddTransient<WorkflowRunner>(); // Phase 20 completion (ADR-168)
        services.AddTransient<WorkflowsViewModel>();
        services.AddTransient<PowerToolsSettingsViewModel>();
        services.AddTransient<WorkspacesViewModel>(); // Phase 20 completion (ADR-169)
        return services;
    }
}
