using System.Collections.ObjectModel;
using System.Globalization;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Search;
using ArchiveX.Domain.Search;
using ArchiveX.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;

namespace ArchiveX.App.ViewModels;

/// <summary>One part of a content snippet: plain text or a matched word.</summary>
public sealed record SnippetPart(string Text, bool IsMatch);

/// <summary>A similar file in the details pane, with the reason and whether it is exact or approximate.</summary>
public sealed record SimilarRow(Guid Id, string Name, string Reason, bool IsExact, string Detail);

/// <summary>
/// Phase 12 additions to the library: the advanced conditions box (compound search, ADR-086), result explanations for the
/// selected item ("matched in name / content" with a snippet) and similar-file discovery (ADR-089). Every request carries a
/// generation number so a late answer never replaces a newer one.
/// </summary>
public sealed partial class LibraryViewModel
{
    private static readonly TimeSpan AdvancedDelay = TimeSpan.FromMilliseconds(400);

    private readonly IMatchExplainer _explainer;
    private readonly ISimilarItemsService _similar;
    private readonly ArchiveX.Application.Media.IMediaCatalog _media;
    private SearchExpression? _advanced;
    private CancellationTokenSource? _advancedCts;
    private CancellationTokenSource? _discoveryCts;
    private int _advancedGeneration;
    private bool _showingAdvanced;

    /// <summary>The advanced conditions as typed (search language, docs/SEARCH_DISCOVERY.md).</summary>
    [ObservableProperty]
    public partial string AdvancedText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasAdvancedError { get; set; }

    [ObservableProperty]
    public partial string AdvancedError { get; set; } = string.Empty;

    /// <summary>The conditions in effect (canonical form), shown under the box when they differ from what was typed.</summary>
    [ObservableProperty]
    public partial string AdvancedSummary { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasAdvanced { get; set; }

    /// <summary>"Matched in: name, content" for the selected item while searching.</summary>
    [ObservableProperty]
    public partial string MatchText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasMatchText { get; set; }

    public ObservableCollection<SnippetPart> Snippet { get; } = [];

    [ObservableProperty]
    public partial bool HasSnippet { get; set; }

    public ObservableCollection<SimilarRow> SimilarItems { get; } = [];

    [ObservableProperty]
    public partial bool IsFindingSimilar { get; set; }

    [ObservableProperty]
    public partial bool HasSimilarResult { get; set; }

    [ObservableProperty]
    public partial string SimilarStatus { get; set; } = string.Empty;

    /// <summary>The conditions currently applied (tests and the page).</summary>
    public SearchExpression? AdvancedExpression => _advanced;

    partial void OnAdvancedTextChanged(string value)
    {
        if (_applying || _showingAdvanced)
        {
            return;
        }

        _ = ApplyAdvancedAsync(value, delay: true);
    }

    /// <summary>Applies the conditions immediately (Enter in the box).</summary>
    public Task ApplyAdvancedNowAsync() => ApplyAdvancedAsync(AdvancedText, delay: false);

    public void ClearAdvanced()
    {
        AdvancedText = string.Empty; // triggers the (delayed) apply; apply now as well
        _ = ApplyAdvancedAsync(string.Empty, delay: false);
    }

    /// <summary>
    /// Parses and resolves the typed conditions. A syntax error or an unknown tag/collection/folder name is shown under the box
    /// and the list keeps its previous results; nothing is queried with a half-typed expression.
    /// </summary>
    private async Task ApplyAdvancedAsync(string text, bool delay)
    {
        var generation = ++_advancedGeneration;
        _advancedCts?.Cancel();
        _advancedCts?.Dispose();
        var cts = new CancellationTokenSource();
        _advancedCts = cts;
        try
        {
            if (delay)
            {
                await Task.Delay(AdvancedDelay, cts.Token);
            }

            var parsed = SearchSyntax.Parse(text);
            if (!parsed.Success)
            {
                ShowAdvancedError(SyntaxErrorText(parsed.Error!));
                return;
            }

            var resolved = await SearchReferenceResolver.ResolveAsync(parsed.Expression, _tags, _collections, _sources, cts.Token);
            if (generation != _advancedGeneration)
            {
                return;
            }

            if (!resolved.Success)
            {
                ShowAdvancedError(string.Join(" ", resolved.Problems.Select(ReferenceErrorText)));
                return;
            }

            HasAdvancedError = false;
            AdvancedError = string.Empty;
            if (Equals(resolved.Expression, _advanced))
            {
                return;
            }

            _advanced = resolved.Expression;
            HasAdvanced = _advanced is not null;
            AdvancedSummary = _advanced is null ? string.Empty : SearchSyntax.Format(_advanced);
            UpdateDerivedState();
            await RefreshAsync();
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // superseded by newer typing
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            if (generation == _advancedGeneration)
            {
                ShowAdvancedError(ErrorText.Describe(ex, _l));
            }
        }
    }

    private void ShowAdvancedError(string message)
    {
        HasAdvancedError = true;
        AdvancedError = message;
    }

    /// <summary>Shows the conditions of a query (a saved search, a restored view) in the box, with current names.</summary>
    private void ShowAdvanced(SearchExpression? expression)
    {
        _advanced = expression;
        HasAdvanced = expression is not null;
        HasAdvancedError = false;
        AdvancedError = string.Empty;
        var text = expression is null ? string.Empty : SearchSyntax.Format(expression, ReferenceName);
        AdvancedSummary = text;
        _showingAdvanced = true;
        try
        {
            AdvancedText = text;
        }
        finally
        {
            _showingAdvanced = false;
        }
    }

    private string? ReferenceName(SearchTerm term) => term.Field switch
    {
        SearchField.Tag => AllTags.FirstOrDefault(t => t.Id == term.Id)?.Name ?? _l.GetString("Search_Deleted"),
        SearchField.Source => SourceOptions.FirstOrDefault(s => s.Id == term.Id)?.Label ?? _l.GetString("Search_Deleted"),
        _ => _collectionNames.TryGetValue(term.Id ?? Guid.Empty, out var name) ? name : _l.GetString("Search_Deleted"),
    };

    private Dictionary<Guid, string> _collectionNames = [];


    private string SyntaxErrorText(SearchSyntaxError error) =>
        _l.Format("Search_Error_" + error.Code, (error.Position + 1).ToString(CultureInfo.CurrentCulture), UntrustedText.ForDisplay(error.Token, 40));

    private string ReferenceErrorText(UnresolvedReference problem) =>
        _l.Format((problem.Problem == ReferenceProblem.Ambiguous ? "Search_Error_Ambiguous_" : "Search_Error_NotFound_") + problem.Field,
            UntrustedText.ForDisplay(problem.Name, 60));

    // ------------------------------------------------------------------ explanations

    /// <summary>The search text whose matches are explained: the search box plus the text and content conditions.</summary>
    private string ExplainText()
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            parts.Add(SearchText.Trim());
        }

        if (_advanced is not null)
        {
            parts.AddRange(_advanced.Terms().Where(t => t.Field is SearchField.Text or SearchField.Content).Select(t => t.Text!));
        }

        return string.Join(' ', parts);
    }

    private async Task ExplainSelectedAsync(Guid id)
    {
        var text = ExplainText();
        if (text.Length == 0)
        {
            return;
        }

        try
        {
            var explanations = await _explainer.ExplainAsync(text, [id]);
            if (SelectedId != id)
            {
                return; // the selection moved on
            }

            if (!explanations.TryGetValue(id, out var explanation))
            {
                return;
            }

            var fields = Enum.GetValues<MatchFields>().Where(f => f != MatchFields.None && explanation.Fields.HasFlag(f))
                .Select(f => _l.GetString("Match_" + f));
            MatchText = _l.Format("Match_In", string.Join(", ", fields));
            HasMatchText = true;
            Replace(Snippet, SplitSnippet(explanation.Snippet));
            HasSnippet = Snippet.Count > 0;
        }
        catch (Exception ex) when (IsExpected(ex) || ex is OperationCanceledException)
        {
            _logger.LogDebug(ex, "Explaining a search result failed");
        }
    }

    /// <summary>Splits a snippet at the highlight markers; the text is neutralized for display (it comes from a document).</summary>
    public static IReadOnlyList<SnippetPart> SplitSnippet(string? snippet)
    {
        if (string.IsNullOrEmpty(snippet))
        {
            return [];
        }

        var parts = new List<SnippetPart>();
        var match = false;
        var start = 0;
        for (var i = 0; i <= snippet.Length; i++)
        {
            if (i == snippet.Length || snippet[i] is MatchExplanation.HighlightStart or MatchExplanation.HighlightEnd)
            {
                if (i > start)
                {
                    parts.Add(new SnippetPart(UntrustedText.ForDisplay(snippet[start..i], 400), match));
                }

                if (i < snippet.Length)
                {
                    match = snippet[i] == MatchExplanation.HighlightStart;
                }

                start = i + 1;
            }
        }

        return parts;
    }

    // ------------------------------------------------------------------ similar files

    /// <summary>Finds files similar to the single selected item (bounded, cancellable; replaces any earlier search).</summary>
    public async Task FindSimilarAsync()
    {
        if (SelectedId is not { } id || !HasSingleSelection)
        {
            return;
        }

        _discoveryCts?.Cancel();
        _discoveryCts?.Dispose();
        var cts = new CancellationTokenSource();
        _discoveryCts = cts;
        IsFindingSimilar = true;
        SimilarItems.Clear();
        HasSimilarResult = false;
        SimilarStatus = _l.GetString("Similar_Searching");
        try
        {
            var found = await _similar.FindAsync(id, cts.Token);
            if (cts.IsCancellationRequested || SelectedId != id)
            {
                return;
            }

            foreach (var s in found)
            {
                SimilarItems.Add(new SimilarRow(s.Item.Id, UntrustedText.ForDisplay(s.Item.DisplayName), _l.GetString("Similar_" + s.Kind), s.IsExact,
                    s.IsExact ? _l.GetString("Similar_ExactNote")
                    : s.Kind == SimilarityKind.SameFolder ? _l.GetString("Similar_RelatedNote")
                    : s.Kind == SimilarityKind.SameBurst ? _l.GetString("Similar_BurstNote")
                    : s.Kind == SimilarityKind.VisuallySimilar ? _l.Format("Similar_VisualNote", (s.Score * 100).ToString("0", CultureInfo.CurrentCulture))
                    : _l.Format("Similar_ApproximateNote", (s.Score * 100).ToString("0", CultureInfo.CurrentCulture))));
            }

            HasSimilarResult = true;
            SimilarStatus = found.Count == 0 ? _l.GetString("Similar_None") : _l.Format("Similar_Count", found.Count.ToString(CultureInfo.CurrentCulture));
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // superseded or cancelled
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            if (!cts.IsCancellationRequested)
            {
                SimilarStatus = ErrorText.Describe(ex, _l);
                HasSimilarResult = true;
            }
        }
        finally
        {
            if (_discoveryCts == cts)
            {
                IsFindingSimilar = false;
            }
        }
    }

    public void CancelFindSimilar()
    {
        _discoveryCts?.Cancel();
        IsFindingSimilar = false;
        SimilarStatus = _l.GetString("Similar_Cancelled");
        HasSimilarResult = true;
    }

    private void ClearDiscovery()
    {
        _discoveryCts?.Cancel();
        IsFindingSimilar = false;
        SimilarItems.Clear();
        HasSimilarResult = false;
        SimilarStatus = string.Empty;
        MatchText = string.Empty;
        HasMatchText = false;
        Snippet.Clear();
        HasSnippet = false;
    }
}
