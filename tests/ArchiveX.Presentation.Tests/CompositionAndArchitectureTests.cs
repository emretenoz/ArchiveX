using System.Reflection;
using ArchiveX.App;
using ArchiveX.App.ViewModels;
using ArchiveX.Presentation.Tests.Support;

namespace ArchiveX.Presentation.Tests;

/// <summary>The presentation layer is composed like the app and stays free of WinUI (ADR-081).</summary>
public class CompositionAndArchitectureTests
{
    private static readonly Assembly Presentation = typeof(PresentationServiceCollectionExtensions).Assembly;

    [Fact]
    public void Presentation_assembly_references_no_WinUI_or_Windows_App_SDK()
    {
        var forbidden = Presentation.GetReferencedAssemblies()
            .Select(a => a.Name!)
            .Where(n => n.StartsWith("Microsoft.UI", StringComparison.OrdinalIgnoreCase)
                     || n.StartsWith("Microsoft.WinUI", StringComparison.OrdinalIgnoreCase)
                     || n.StartsWith("Microsoft.WindowsAppRuntime", StringComparison.OrdinalIgnoreCase)
                     || n.StartsWith("Microsoft.InteractiveExperiences", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.Empty(forbidden);
    }

    [Fact]
    public void Presentation_assembly_does_not_reference_infrastructure()
    {
        // View models talk to Application contracts; the SQLite implementation stays behind them.
        Assert.DoesNotContain(Presentation.GetReferencedAssemblies(), a => a.Name == "ArchiveX.Infrastructure");
    }

    [Fact]
    public async Task Every_view_model_resolves_from_the_app_composition()
    {
        using var host = await PresentationHost.CreateAsync();
        Type[] viewModels =
        [
            typeof(DashboardViewModel), typeof(LibraryViewModel), typeof(PreviewViewModel), typeof(SourcesViewModel),
            typeof(CollectionsViewModel), typeof(TagsViewModel), typeof(BackgroundTasksViewModel), typeof(IntegrityViewModel),
            typeof(DuplicatesViewModel), typeof(ActivityViewModel), typeof(RecoveryViewModel), typeof(DiagnosticsViewModel),
            typeof(SettingsViewModel),
        ];
        foreach (var type in viewModels)
        {
            Assert.NotNull(host.Library.Get<IServiceProvider>().GetService(type));
        }
    }
}
