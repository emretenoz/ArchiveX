using ArchiveX.App.Navigation;
using ArchiveX.App.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace ArchiveX.App.Views;

/// <summary>Displays a section that is planned but not yet implemented. It never simulates functionality.</summary>
public sealed partial class PlaceholderPage : Page
{
    private readonly ILocalizer _localizer;

    public PlaceholderPage()
    {
        _localizer = App.Services.GetRequiredService<ILocalizer>();
        InitializeComponent();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is not string key || !NavigationCatalog.TryGet(key, out var section))
        {
            return;
        }

        TitleText.Text = _localizer.GetString($"Nav_{key}/Content");
        DescriptionText.Text = _localizer.GetString($"Section_{key}_Description");
        PhaseText.Text = section.PlannedPhase is int phase
            ? _localizer.Format("Section_PlannedPhase", phase)
            : string.Empty;
    }
}
