using ArchiveX.App.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Controls;

namespace ArchiveX.App.Views;

public sealed partial class DashboardPage : Page
{
    public DashboardPage()
    {
        // Frame navigation requires parameterless pages, so view models are resolved here.
        ViewModel = App.Services.GetRequiredService<DashboardViewModel>();
        InitializeComponent();
    }

    public DashboardViewModel ViewModel { get; }
}
