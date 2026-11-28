using ArchiveX.App.Navigation;
using ArchiveX.App.Services;
using ArchiveX.App.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Windows.System;

namespace ArchiveX.App.Views;

public sealed partial class TagsPage : Page
{
    private readonly ILocalizer _localizer;

    public TagsPage()
    {
        ViewModel = App.Services.GetRequiredService<TagsViewModel>();
        _localizer = App.Services.GetRequiredService<ILocalizer>();
        InitializeComponent();
    }

    public TagsViewModel ViewModel { get; }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        await ViewModel.LoadAsync();
    }

    private void OnOpenClick(object sender, RoutedEventArgs e) => OpenSelected();

    private void OnListDoubleTapped(object sender, DoubleTappedRoutedEventArgs e) => OpenSelected();

    private void OnListKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            OpenSelected();
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Delete)
        {
            OnDeleteClick(sender, e);
            e.Handled = true;
        }
    }

    private void OpenSelected()
    {
        if (ViewModel.Selected is { } tag)
        {
            Frame.Navigate(typeof(LibraryPage), LibraryScope.ForTag(tag.Id), Motion.DrillIn());
        }
    }

    private async void OnRefreshInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        await ViewModel.LoadAsync();
    }

    private void OnNewInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        OnNewClick(sender, new RoutedEventArgs());
    }

    private async void OnNewClick(object sender, RoutedEventArgs e)
    {
        var result = await Dialogs.PromptTagAsync(XamlRoot, _localizer, _localizer.GetString("Tags_NewTitle"), _localizer.GetString("Common_Create"));
        if (result is { } r)
        {
            await ViewModel.CreateAsync(r.Name, r.Color);
        }
    }

    private async void OnEditClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Selected is not { } tag)
        {
            return;
        }

        var result = await Dialogs.PromptTagAsync(XamlRoot, _localizer, _localizer.GetString("Tags_EditTitle"), _localizer.GetString("Common_Save"), tag.Name, tag.Color);
        if (result is { } r)
        {
            await ViewModel.UpdateSelectedAsync(r.Name, r.Color);
        }
    }

    private async void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Selected is not { } tag)
        {
            return;
        }

        var index = TagsList.SelectedIndex;
        if (await Dialogs.ConfirmAsync(XamlRoot, _localizer, _localizer.GetString("Tags_DeleteConfirmTitle"),
                _localizer.Format("Tags_DeleteConfirmText", tag.Name), _localizer.GetString("Tags_DeleteButton")))
        {
            await ViewModel.DeleteSelectedAsync();
            Dialogs.FocusAfterRemoval(TagsList, index, NewTagButton); // CHECK2-013: the deleted row had focus
        }
    }
}
