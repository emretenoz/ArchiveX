using System.Collections.ObjectModel;
using System.Data.Common;
using ArchiveX.App.Services;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Integrity;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Organization;
using ArchiveX.Domain.Jobs;
using ArchiveX.Domain.Library;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;

namespace ArchiveX.App.ViewModels;

/// <summary>
/// Duplicates: groups of byte-identical files (SHA-256), with where each copy is stored. Non-destructive actions: collect the items into
/// a collection, copy the paths. Phase 19: marked extra copies can be sent to the Windows Recycle Bin through a reviewed and approved
/// file-operation plan (both copies re-hashed first, the last copy never removed); nothing is deleted permanently from here.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "The event pump is disposed by the page (Detach) when it is navigated away from.")]
public sealed partial class DuplicatesViewModel : ObservableObject
{
    private const int PageSize = 50;

    private readonly IDuplicateCatalog _duplicates;
    private readonly IJobScheduler _scheduler;
    private readonly IJobStore _jobs;
    private readonly ICollectionService _collections;
    private readonly ILocalizer _l;
    private readonly ILogger<DuplicatesViewModel> _logger;
    private readonly JobEventPump _pump;
    private readonly FileOperationLauncher _operations;
    private readonly IBackgroundHashingSettings _hashing;
    private DuplicateCursor? _cursor;
    private bool _loadingHashing;

    public DuplicatesViewModel(IDuplicateCatalog duplicates, IJobScheduler scheduler, IJobStore jobs, ICollectionService collections, IUiDispatcher dispatcher, ILocalizer localizer,
        ILogger<DuplicatesViewModel> logger, FileOperationLauncher operations, IBackgroundHashingSettings hashing)
    {
        _operations = operations;
        _hashing = hashing;
        _duplicates = duplicates;
        _scheduler = scheduler;
        _jobs = jobs;
        _collections = collections;
        _l = localizer;
        _logger = logger;
        _pump = new JobEventPump(scheduler, dispatcher, OnLive, LoadAsync);
    }

    public ObservableCollection<DuplicateGroupRow> Groups { get; } = [];

    [ObservableProperty]
    public partial string SummaryText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string PendingText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasMore { get; set; }

    [ObservableProperty]
    public partial bool IsEmpty { get; set; }

    [ObservableProperty]
    public partial bool IsNeverAnalyzed { get; set; }

    [ObservableProperty]
    public partial JobRow? Analysis { get; set; }

    [ObservableProperty]
    public partial bool IsAnalyzing { get; set; }

    [ObservableProperty]
    public partial bool HasMessage { get; set; }

    [ObservableProperty]
    public partial string Message { get; set; } = string.Empty;

    [ObservableProperty]
    public partial NoticeSeverity MessageSeverity { get; set; }

    /// <summary>Phase 19: hash duplicate candidates in the background (opt-in library setting, at most daily, maintenance priority).</summary>
    [ObservableProperty]
    public partial bool BackgroundHashing { get; set; }

    public FileOperationLauncher Operations => _operations;

    async partial void OnBackgroundHashingChanged(bool value)
    {
        if (_loadingHashing)
        {
            return;
        }

        try
        {
            await _hashing.SetEnabledAsync(value);
            Show(NoticeSeverity.Informational, _l.GetString(value ? "Duplicates_BackgroundOn" : "Duplicates_BackgroundOff"));
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or IOException)
        {
            Show(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
        }
    }

    /// <summary>Plans sending the marked copies of <paramref name="group"/> to the Recycle Bin (nothing changes until approved).</summary>
    public async Task<PlanAttempt> PlanCleanUpAsync(DuplicateGroupRow group)
    {
        ArgumentNullException.ThrowIfNull(group);
        var marked = group.Copies.Where(c => c.IsMarked && c.ItemId is not null && c.LocationId is not null)
            .Select(c => new ArchiveX.Application.FileOperations.OperationTarget(c.ItemId!.Value, c.LocationId)).ToList();
        if (marked.Count == 0)
        {
            return new PlanAttempt(null, _l.GetString("Duplicates_NothingMarked"));
        }

        return await _operations.PlanRecycleAsync(marked);
    }

    /// <summary>Shows the result of approving (or not) a clean-up plan, and refreshes the groups.</summary>
    public async Task ReportAsync(bool started, string message)
    {
        Show(started ? NoticeSeverity.Success : NoticeSeverity.Error, message);
        await LoadAsync();
    }

    public void Attach() => _pump.Attach();

    public void Detach() => _pump.Dispose();

    public async Task LoadAsync()
    {
        try
        {
            _loadingHashing = true;
            try
            {
                BackgroundHashing = await _hashing.IsEnabledAsync();
            }
            finally
            {
                _loadingHashing = false;
            }

            var summary = await _duplicates.GetSummaryAsync();
            IsNeverAnalyzed = summary.LastAnalysisUtc is null;
            SummaryText = IsNeverAnalyzed
                ? _l.GetString("Duplicates_NeverAnalyzed")
                : _l.Format("Duplicates_Summary", ReliabilityText.N(summary.Groups), ReliabilityText.N(summary.ExtraCopies),
                    ReliabilityText.Bytes(summary.ExtraBytes), ReliabilityText.Time(summary.LastAnalysisUtc!.Value, System.Globalization.CultureInfo.CurrentCulture));
            PendingText = summary.CandidatesNeedingHash > 0
                ? _l.Format("Duplicates_Pending", ReliabilityText.N(summary.CandidatesNeedingHash))
                : summary.BlobsSharedByItems > 0 ? _l.Format("Duplicates_SharedBlobs", ReliabilityText.N(summary.BlobsSharedByItems)) : string.Empty;

            _cursor = null;
            Groups.Clear();
            await LoadMoreAsync();
            IsEmpty = Groups.Count == 0 && !IsNeverAnalyzed;

            var active = await _jobs.ListAsync(new JobListQuery { States = [JobState.Running, JobState.Pending, JobState.Paused], Kind = JobKind.DuplicateAnalysis, Limit = 1 });
            Analysis = active.Count == 0 ? null : new JobRow(active[0], _scheduler.GetTraits(JobKind.DuplicateAnalysis), _scheduler.GetLiveProgress(active[0].Id), _l);
            IsAnalyzing = Analysis is not null;
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or IOException)
        {
            Show(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
        }
    }

    public async Task LoadMoreAsync()
    {
        var page = await _duplicates.GetGroupsAsync(_cursor, PageSize);
        foreach (var group in page)
        {
            Groups.Add(ToRow(group));
        }

        _cursor = page.Count == 0 ? _cursor : new DuplicateCursor(page[^1].ExtraBytes, page[^1].Hash.Value);
        HasMore = page.Count == PageSize;
    }

    public async Task AnalyzeAsync()
    {
        try
        {
            await _scheduler.EnqueueAsync(JobRequests.AnalyzeDuplicates());
            await LoadAsync();
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or IOException)
        {
            Show(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
        }
    }

    /// <summary>Creates a manual collection holding every item of the group (no file is copied, moved or deleted).</summary>
    public async Task CollectAsync(DuplicateGroupRow group, string name)
    {
        try
        {
            var collection = await _collections.CreateAsync(name);
            var added = await _collections.AddItemsAsync(collection.Id, group.ItemIds);
            Show(NoticeSeverity.Success, _l.Format("Duplicates_Collected", ReliabilityText.N(added), collection.Name));
        }
        catch (Exception ex) when (ex is CatalogException or DbException or ArgumentException or InvalidOperationException or IOException)
        {
            _logger.LogWarning(ex, "Creating a collection from a duplicate group failed");
            Show(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
        }
    }

    /// <summary>CHECK2-037/017: longer than any path ArchiveX accepts, so a real path is neutralised (bidi, control characters) but never shortened.</summary>
    private const int MaxPathDisplay = 33_000;

    private DuplicateGroupRow ToRow(DuplicateGroup g)
    {
        var copies = g.Copies.Select(c => c.Kind == StorageKind.Managed
            ? new DuplicateCopyRow(_l.GetString("Duplicates_Managed"),
                _l.Format("Duplicates_ManagedLocation", string.Join(", ", c.Items.Select(i => i.DisplayName))),
                _l.GetString("Availability_" + c.Availability), "", null)
            : new DuplicateCopyRow(_l.GetString("Duplicates_Referenced"), Domain.Search.UntrustedText.ForDisplay(c.Path, MaxPathDisplay),
                _l.GetString("Availability_" + c.Availability), "", c.Path, c.Items.Count == 1 ? c.Items[0].ItemId : null, c.LocationId,
                canMark: c.LocationId is not null && c.Items.Count == 1 && c.Availability == AvailabilityStatus.Available,
                markName: _l.Format("Duplicates_MarkCopyName", Domain.Search.UntrustedText.ForDisplay(c.Path, MaxPathDisplay)))).ToArray();
        var header = _l.Format("Duplicates_GroupHeader", ReliabilityText.N(g.PhysicalCopies), ReliabilityText.Bytes(g.SizeBytes), ReliabilityText.Bytes(g.ExtraBytes));
        return new DuplicateGroupRow(header, g.Hash.Value, copies,
            g.Copies.SelectMany(c => c.Items.Select(i => i.ItemId)).Distinct().ToArray(),
            string.Join(Environment.NewLine, copies.Where(c => c.Path is not null).Select(c => c.Path)));
    }

    private void OnLive(JobChangedEventArgs e)
    {
        if (Analysis is { } row && row.Id == e.Job.Id)
        {
            row.UpdateProgress(e.LiveProgress);
        }
    }

    private void Show(NoticeSeverity severity, string message)
    {
        MessageSeverity = severity;
        Message = message;
        HasMessage = true;
    }
}
