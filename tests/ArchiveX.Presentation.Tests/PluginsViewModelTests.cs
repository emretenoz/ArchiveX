using ArchiveX.App.Services;
using ArchiveX.App.ViewModels;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Plugins;
using ArchiveX.Domain.Jobs;
using ArchiveX.Plugin;
using ArchiveX.Presentation.Tests.Support;
using ArchiveX.Tests.Support;

namespace ArchiveX.Presentation.Tests;

/// <summary>
/// Phase 17 Plugins page view model on a real library, the real plugin stack and the real restricted host, with the real .resw strings in
/// both languages (the localizer throws for a missing key): installation is a previewed, separate step; enabling uses the permission
/// choices (required ones fixed); a run produces visible labels; disable and removal are reflected; a refused package is explained.
/// </summary>
[Collection("Plugins page")]
public class PluginsViewModelTests
{
    private const string Classifier = "samples.metadata-classifier";

    private static string Package => Path.Combine(AppContext.BaseDirectory, "plugins", "ArchiveX.Sample.MetadataClassifier.axplugin");

    [Theory]
    [InlineData("en-US")]
    [InlineData("tr-TR")]
    public async Task Install_enable_run_disable_and_remove_through_the_page(string language)
    {
        using var host = await PresentationHost.CreateAsync(null, language);
        try
        {
            await host.Get<JobScheduler>().StartAsync(TestContext.Current.CancellationToken);
            for (var i = 0; i < 3; i++)
            {
                await host.Library.AddReferencedAsync($"photo{i}.jpg");
            }

            using var vm = host.Get<PluginsViewModel>();
            await vm.LoadAsync();
            Assert.False(vm.HasPlugins);
            Assert.Equal(host.Localizer.GetString("Plugins_ScopeAll"), vm.ScopeOptions[0].Label);

            // Inspect: nothing installed yet, the preview says what it is and that it stays disabled.
            await vm.PreviewPackageAsync(Package);
            Assert.True(vm.CanApprovePreview);
            Assert.Contains(host.Localizer.GetString("Plugins_PreviewInstallNote"), vm.PreviewLines);
            Assert.Contains(host.Localizer.GetString("Plugins_DetailUnsigned"), vm.PreviewLines);
            Assert.Empty(await host.Get<PluginService>().ListAsync(TestContext.Current.CancellationToken));
            await vm.ApprovePreviewAsync();
            var row = Assert.Single(vm.Plugins);
            Assert.Equal(PluginStatus.Disabled, row.Status);
            Assert.True(row.CanEnable);
            Assert.False(row.CanClassify);

            // Permissions: required ones are checked and cannot be unticked; the optional one starts unchecked.
            vm.SelectedPlugin = row;
            Assert.True(await vm.PreparePermissionChoicesAsync());
            Assert.All(vm.PermissionChoices.Where(c => c.Required), c => Assert.True(c.IsChecked && !c.CanToggle));
            var tags = Assert.Single(vm.PermissionChoices, c => c.Permission == PluginPermissions.ReadTags);
            Assert.False(tags.IsChecked);
            Assert.Equal(host.Localizer.GetString("Plugins_Perm_catalog_tags_read_Text"), tags.Description);
            await vm.ApplyPermissionChoicesAsync();
            row = Assert.Single(vm.Plugins);
            Assert.Equal(PluginStatus.Enabled, row.Status);
            Assert.True(row.CanClassify);
            Assert.False(row.CanExport);
            Assert.Equal(host.Localizer.Format("Plugins_Enabled", row.Title), vm.Message);

            // Run: a background job; the label summary appears in the details.
            vm.SelectedPlugin = row;
            await vm.ClassifyAsync();
            var jobs = host.Get<IJobStore>();
            await JobTestKit.WaitUntilAsync(async () => (await jobs.ListAsync(new JobListQuery(), TestContext.Current.CancellationToken))
                .Any(j => j.Kind == JobKind.PluginClassification && j.State == JobState.Completed));
            await JobTestKit.WaitUntilAsync(() => Task.FromResult(vm.HasLabels));
            Assert.Contains(host.Localizer.Format("Plugins_LabelsItems", 3.ToString("N0", System.Globalization.CultureInfo.CurrentCulture)), vm.LabelLines);

            // Disable, then remove with its data.
            await vm.DisableAsync();
            Assert.Equal(PluginStatus.Disabled, Assert.Single(vm.Plugins).Status);
            vm.SelectedPlugin = vm.Plugins[0];
            await vm.RemoveAsync(removeData: true);
            Assert.False(vm.HasPlugins);
            Assert.Equal(NoticeSeverity.Success, vm.MessageSeverity);
        }
        finally
        {
            await host.Get<JobScheduler>().StopAsync(TestContext.Current.CancellationToken);
            await host.Get<IPluginSandbox>().ReleaseAsync(Classifier, TestContext.Current.CancellationToken);
        }
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("tr-TR")]
    public async Task A_refused_package_is_explained_and_nothing_is_installed(string language)
    {
        using var host = await PresentationHost.CreateAsync(null, language);
        using var vm = host.Get<PluginsViewModel>();
        await vm.LoadAsync();
        var bad = host.Library.Directory.Combine("not-a-plugin.axplugin");
        await File.WriteAllTextAsync(bad, "plain text", TestContext.Current.CancellationToken);
        await vm.PreviewPackageAsync(bad);
        Assert.False(vm.CanApprovePreview);
        Assert.Equal(host.Localizer.GetString("Plugins_PreviewRefusedTitle"), vm.PreviewTitle);
        Assert.Contains(host.Localizer.GetString("Plugins_Package_NotAZip"), vm.PreviewLines);
        await vm.ApprovePreviewAsync();
        vm.DiscardPreview();
        await vm.RefreshAsync();
        Assert.False(vm.HasPlugins);
    }
}

[CollectionDefinition("Plugins page", DisableParallelization = true)]
public sealed class PluginsPageGroup
{
}
