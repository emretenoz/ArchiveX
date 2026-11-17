using ArchiveX.App.Navigation;
using ArchiveX.App.ViewModels;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Search;
using ArchiveX.Domain.Search;
using ArchiveX.Presentation.Tests.Support;

namespace ArchiveX.Presentation.Tests.Library;

/// <summary>Phase 12 view-model behaviour: the advanced conditions box, saved searches with conditions, explanations, similar files.</summary>
public class AdvancedSearchViewModelTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<string[]> NamesAsync(LibraryViewModel vm)
    {
        while (vm.Items.HasMoreItems)
        {
            await vm.Items.LoadNextPageAsync();
        }

        return vm.Items.Select(r => r.Name).Order(StringComparer.Ordinal).ToArray();
    }

    [Fact]
    public async Task Conditions_filter_the_list_and_count_as_active_filters()
    {
        using var host = await PresentationHost.CreateAsync();
        await LibraryViewModelTests.AddItemsAsync(host, "fatura-ocak.pdf", "fatura-subat.jpg", "rapor.pdf", "notlar.txt");
        var vm = await LibraryViewModelTests.OpenAsync(host);

        vm.AdvancedText = "(name:fatura OR ext:txt) -type:image";
        await vm.ApplyAdvancedNowAsync();

        Assert.Equal(["fatura-ocak.pdf", "notlar.txt"], await NamesAsync(vm));
        Assert.False(vm.HasAdvancedError);
        Assert.Equal(3, vm.ActiveFilterCount);
        Assert.Equal("(name:fatura OR ext:txt) -type:image", vm.AdvancedSummary);

        vm.ClearAdvanced();
        await vm.ApplyAdvancedNowAsync();
        Assert.Equal(4, (await NamesAsync(vm)).Length);
        Assert.Equal(0, vm.ActiveFilterCount);
    }

    [Fact]
    public async Task A_syntax_error_is_explained_and_the_list_keeps_its_results()
    {
        using var host = await PresentationHost.CreateAsync(language: "tr-TR");
        await LibraryViewModelTests.AddItemsAsync(host, "a.pdf", "b.jpg");
        var vm = await LibraryViewModelTests.OpenAsync(host);
        vm.AdvancedText = "ext:pdf";
        await vm.ApplyAdvancedNowAsync();
        Assert.Equal(["a.pdf"], await NamesAsync(vm));

        vm.AdvancedText = "ext:pdf (name:a";
        await vm.ApplyAdvancedNowAsync();

        Assert.True(vm.HasAdvancedError);
        Assert.Equal(host.Localizer.Format("Search_Error_MissingCloseParenthesis", "9", "("), vm.AdvancedError);
        Assert.Equal(["a.pdf"], await NamesAsync(vm)); // the previous, valid conditions still apply
        Assert.Equal(SearchSyntax.Parse("ext:pdf").Expression, vm.AdvancedExpression);
    }

    [Fact]
    public async Task Unknown_names_are_reported_by_kind()
    {
        using var host = await PresentationHost.CreateAsync();
        var vm = await LibraryViewModelTests.OpenAsync(host);

        vm.AdvancedText = "tag:Yok collection:\"Hiç\"";
        await vm.ApplyAdvancedNowAsync();

        Assert.True(vm.HasAdvancedError);
        Assert.Contains(host.Localizer.Format("Search_Error_NotFound_Tag", "Yok"), vm.AdvancedError, StringComparison.Ordinal);
        Assert.Contains(host.Localizer.Format("Search_Error_NotFound_Collection", "Hiç"), vm.AdvancedError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_saved_search_with_conditions_reopens_with_current_names_and_the_same_results()
    {
        using var host = await PresentationHost.CreateAsync();
        await LibraryViewModelTests.AddItemsAsync(host, "beyanname.pdf", "fis.jpg", "tatil.jpg");
        var tag = await host.Library.Tags.CreateAsync("Vergi", null, Ct);
        var items = (await host.Library.Catalog.QueryItemsAsync(new ItemQuery(), Ct)).Items;
        await host.Library.Tags.AssignAsync(tag.Id, items.Where(i => i.DisplayName != "tatil.jpg").Select(i => i.Id).ToArray(), Ct);
        var vm = await LibraryViewModelTests.OpenAsync(host);
        vm.AdvancedText = "tag:vergi type:image";
        await vm.ApplyAdvancedNowAsync();
        Assert.Equal(["fis.jpg"], await NamesAsync(vm));

        await vm.SaveAsSmartCollectionAsync("Vergi görselleri");
        await host.Library.Tags.RenameAsync(tag.Id, "Vergi 2025", Ct);
        var smart = (await host.Library.Collections.ListAllAsync(Ct)).Single(c => c.IsSmart);
        var reopened = host.Get<LibraryViewModel>();
        await reopened.InitializeAsync(new LibraryScope(LibraryScopeKind.Collection, NavigationKeys.Collections, smart.Id));

        Assert.True(reopened.IsSmartScope);
        Assert.Equal("tag:\"Vergi 2025\" type:image", reopened.AdvancedText);
        Assert.Equal(["fis.jpg"], await NamesAsync(reopened));
        Assert.Equal(0, reopened.ActiveFilterCount); // the saved conditions are the scope, not extra filters

        // Updating the saved search stores the new conditions.
        reopened.AdvancedText = "tag:\"Vergi 2025\"";
        await reopened.ApplyAdvancedNowAsync();
        await reopened.UpdateSmartCollectionAsync();
        var stored = (await host.Library.Collections.GetSmartFilterAsync(smart.Id, Ct))!;
        Assert.Equal(SearchField.Tag, stored.Where!.Term!.Field);

        await host.Library.Tags.DeleteAsync(tag.Id, Ct);
        var afterDelete = host.Get<LibraryViewModel>();
        await afterDelete.InitializeAsync(new LibraryScope(LibraryScopeKind.Collection, NavigationKeys.Collections, smart.Id));
        Assert.Equal("tag:\"" + host.Localizer.Text("Search_Deleted") + "\"", afterDelete.AdvancedText);
        Assert.Empty(await NamesAsync(afterDelete));
    }

    [Fact]
    public async Task Only_the_last_typed_conditions_are_applied()
    {
        using var host = await PresentationHost.CreateAsync();
        await LibraryViewModelTests.AddItemsAsync(host, "a.pdf", "b.txt", "c.jpg");
        var vm = await LibraryViewModelTests.OpenAsync(host);

        vm.AdvancedText = "ext:p";
        vm.AdvancedText = "ext:pd";
        vm.AdvancedText = "ext:txt"; // typed quickly: the earlier delayed applications are superseded
        await vm.ApplyAdvancedNowAsync();
        await Task.Delay(600, Ct); // past the typing delay

        Assert.Equal(["b.txt"], await NamesAsync(vm));
    }

    [Fact]
    public async Task The_selected_result_explains_where_it_matched()
    {
        using var host = await PresentationHost.CreateAsync();
        var tag = await host.Library.Tags.CreateAsync("fatura", null, Ct);
        await LibraryViewModelTests.AddItemsAsync(host, "fatura-ocak.pdf", "belge.pdf");
        var items = (await host.Library.Catalog.QueryItemsAsync(new ItemQuery(), Ct)).Items;
        await host.Library.Tags.AssignAsync(tag.Id, [items.Single(i => i.DisplayName == "belge.pdf").Id], Ct);
        var vm = await LibraryViewModelTests.OpenAsync(host);
        vm.SearchText = "fatura";
        await vm.SearchNowAsync();
        await NamesAsync(vm);

        await vm.SetSelectionAsync([vm.Items.Single(r => r.Name == "belge.pdf")]);
        await WaitUntil(() => vm.HasMatchText);

        Assert.Equal(host.Localizer.Format("Match_In", host.Localizer.Text("Match_Tags")), vm.MatchText);
        Assert.False(vm.HasSnippet);
    }

    [Fact]
    public void Snippets_are_split_at_the_markers_and_neutralized()
    {
        var parts = LibraryViewModel.SplitSnippet("…elektrik " + MatchExplanation.HighlightStart + "faturası" + MatchExplanation.HighlightEnd + " ve" + (char)0x202E + " abone…");
        Assert.Equal(3, parts.Count);
        Assert.Equal(new SnippetPart("faturası", true), parts[1]);
        Assert.False(parts[0].IsMatch);
        Assert.All(parts, p => Assert.False(UntrustedText.HasUnsafeCharacters(p.Text)));
        Assert.Empty(LibraryViewModel.SplitSnippet(null));
    }

    [Fact]
    public async Task Similar_files_are_listed_with_exact_and_approximate_reasons()
    {
        using var host = await PresentationHost.CreateAsync();
        await LibraryViewModelTests.AddItemsAsync(host, "tatil-plani-2025.xlsx", "tatil plani 2024.xlsx", "baska.jpg");
        var vm = await LibraryViewModelTests.OpenAsync(host);
        await NamesAsync(vm);
        await vm.SetSelectionAsync([vm.Items.Single(r => r.Name == "tatil-plani-2025.xlsx")]);

        await vm.FindSimilarAsync();

        Assert.False(vm.IsFindingSimilar);
        var similar = vm.SimilarItems.Single(s => s.Name == "tatil plani 2024.xlsx");
        Assert.Equal(host.Localizer.Text("Similar_SimilarName"), similar.Reason);
        Assert.False(similar.IsExact);
        Assert.Contains(host.Localizer.Text("Similar_SameFolder"), vm.SimilarItems.Select(s => s.Reason));
        Assert.True(vm.HasSimilarResult);

        await vm.SetSelectionAsync([vm.Items.Single(r => r.Name == "baska.jpg")]);
        Assert.Empty(vm.SimilarItems); // a new selection never shows the previous item's results
    }

    [Fact]
    public async Task Content_indexing_settings_show_the_choice_and_leftover_text()
    {
        using var host = await PresentationHost.CreateAsync();
        var vm = host.Get<ContentIndexSettingsViewModel>();
        await vm.LoadAsync();
        Assert.False(vm.IsEnabled);
        Assert.False(vm.HasLeftoverText);
        Assert.Contains(".txt", vm.SupportedTypes, StringComparison.Ordinal);

        vm.IsEnabled = true;
        await WaitUntil(() => host.Get<ContentIndexService>().GetStatusAsync(Ct).Result.Enabled);
        vm.IsEnabled = false;
        await WaitUntil(() => !host.Get<ContentIndexService>().GetStatusAsync(Ct).Result.Enabled);
        await vm.LoadAsync();
        Assert.False(vm.IsEnabled);
        Assert.False(vm.HasError);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException();
            }

            await Task.Delay(20, Ct);
        }
    }
}
