using System.Collections.ObjectModel;
using System.Data.Common;
using System.Globalization;
using ArchiveX.App.Services;
using ArchiveX.Application.Activity;
using ArchiveX.Domain.Jobs;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml.Controls;

namespace ArchiveX.App.ViewModels;

/// <summary>Activity: chronological history (newest first), filtered by category and result, loaded in keyset pages.</summary>
public sealed partial class ActivityViewModel : ObservableObject
{
    private const int PageSize = 100;

    private readonly IActivityLog _activity;
    private readonly ILocalizer _l;
    private long? _before;

    public ActivityViewModel(IActivityLog activity, ILocalizer localizer)
    {
        _activity = activity;
        _l = localizer;
        CategoryOptions = [_l.GetString("Activity_AllCategories"), .. Enum.GetValues<ActivityCategory>().Select(c => _l.GetString("ActivityCategory_" + c))];
        ResultOptions = [_l.GetString("Activity_AllResults"), .. Enum.GetValues<ActivityResult>().Select(r => _l.GetString("ActivityResult_" + r))];
    }

    public IReadOnlyList<string> CategoryOptions { get; }

    public IReadOnlyList<string> ResultOptions { get; }

    public ObservableCollection<ActivityRow> Entries { get; } = [];

    /// <summary>0 = all, otherwise category value + 1.</summary>
    [ObservableProperty]
    public partial int CategoryIndex { get; set; }

    [ObservableProperty]
    public partial int ResultIndex { get; set; }

    [ObservableProperty]
    public partial bool HasMore { get; set; }

    [ObservableProperty]
    public partial bool IsEmpty { get; set; }

    [ObservableProperty]
    public partial bool HasMessage { get; set; }

    [ObservableProperty]
    public partial string Message { get; set; } = string.Empty;

    partial void OnCategoryIndexChanged(int value) => _ = LoadAsync();

    partial void OnResultIndexChanged(int value) => _ = LoadAsync();

    public async Task LoadAsync()
    {
        _before = null;
        Entries.Clear();
        await LoadMoreAsync();
        IsEmpty = Entries.Count == 0;
    }

    public async Task LoadMoreAsync()
    {
        try
        {
            var page = await _activity.QueryAsync(new ActivityQuery
            {
                Category = CategoryIndex > 0 ? (ActivityCategory)(CategoryIndex - 1) : null,
                Result = ResultIndex > 0 ? (ActivityResult)(ResultIndex - 1) : null,
                BeforeId = _before,
                Limit = PageSize,
            });
            var culture = CultureInfo.CurrentCulture;
            foreach (var e in page.Entries)
            {
                Entries.Add(new ActivityRow(
                    ReliabilityText.Time(e.OccurredUtc, culture),
                    _l.GetString("ActivityCategory_" + e.Category),
                    _l.GetString("ActivityResult_" + e.Result),
                    e.Result switch
                    {
                        ActivityResult.Succeeded => "",
                        ActivityResult.Warning => "",
                        ActivityResult.Failed => "",
                        ActivityResult.Cancelled => "",
                        _ => "",
                    },
                    ReliabilityText.Activity(e, _l),
                    e.ErrorDetails));
            }

            _before = page.NextBeforeId;
            HasMore = page.NextBeforeId is not null;
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or ArgumentException or IOException)
        {
            Message = ex.Message;
            HasMessage = true;
        }
    }
}
