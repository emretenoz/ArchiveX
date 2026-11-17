using ArchiveX.App.Services;
using ArchiveX.App.ViewModels;
using ArchiveX.Application.Settings;
using ArchiveX.Presentation.Tests.Support;

namespace ArchiveX.Presentation.Tests;

/// <summary>Language persistence: a change is saved at once and applies after a restart (MRT resolves at startup).</summary>
public class SettingsViewModelTests
{
    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 300 && !condition(); i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        Assert.True(condition());
    }

    [Fact]
    public async Task Changing_the_language_is_saved_and_asks_for_a_restart()
    {
        using var host = await PresentationHost.CreateAsync();
        host.Get<StartupState>().Language = LanguagePreference.System;
        var vm = host.Get<SettingsViewModel>();
        Assert.False(vm.IsRestartRequired);

        vm.LanguageIndex = (int)LanguagePreference.Turkish;

        Assert.True(vm.IsRestartRequired);
        await WaitUntilAsync(() => host.Get<ISettingsService>().Current.Language == LanguagePreference.Turkish);
    }

    [Fact]
    public async Task Choosing_the_language_in_effect_again_needs_no_restart()
    {
        using var host = await PresentationHost.CreateAsync();
        host.Get<StartupState>().Language = LanguagePreference.English;
        await host.Get<ISettingsService>().UpdateAsync(s => s with { Language = LanguagePreference.English }, TestContext.Current.CancellationToken);
        var vm = host.Get<SettingsViewModel>();

        vm.LanguageIndex = (int)LanguagePreference.Turkish;
        vm.LanguageIndex = (int)LanguagePreference.English;

        Assert.False(vm.IsRestartRequired);
        await WaitUntilAsync(() => host.Get<ISettingsService>().Current.Language == LanguagePreference.English);
    }

    [Fact]
    public async Task A_saved_language_is_shown_when_settings_open_again()
    {
        using var host = await PresentationHost.CreateAsync();
        await host.Get<ISettingsService>().UpdateAsync(s => s with { Language = LanguagePreference.Turkish }, TestContext.Current.CancellationToken);

        var vm = host.Get<SettingsViewModel>();

        Assert.Equal((int)LanguagePreference.Turkish, vm.LanguageIndex);
    }
}
