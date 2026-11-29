using System.Collections.ObjectModel;
using System.Globalization;
using ArchiveX.App.Services;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Organization;
using ArchiveX.Application.Sync;
using ArchiveX.Domain.Library;
using ArchiveX.Domain.Search;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;

namespace ArchiveX.App.ViewModels;

public sealed record SyncScopeOption(string Key, string Label, Guid? CollectionId = null, Guid? TagId = null, bool Favorites = false);

public sealed record SyncConflictRow(long Seq, string Title, string FieldText, string KindText, string LocalText, string IncomingText, bool CanMerge, string ResolutionText)
{
    /// <summary>RA-03: a value is longer than the row shows; the full (neutralised) values are in <see cref="FullLocalText"/> / <see cref="FullIncomingText"/>.</summary>
    public bool IsShortened { get; init; }

    public string FullLocalText { get; init; } = LocalText;

    public string FullIncomingText { get; init; } = IncomingText;

    /// <summary>
    /// Phase 18: what a screen reader says for the row — which value is on this device, which is in the package, and the decision.
    /// It was "{title}, {field}: {local} / {incoming}", which did not say which side was which (a sighted user sees the labels).
    /// </summary>
    public string AccessibleName { get; init; } = Title + ", " + FieldText;
}

/// <summary>CHECK2-007: one change an import makes without a conflict — record, field, what it does, current and incoming value.</summary>
public sealed record SyncChangeRow(long Seq, string Title, string FieldText, string KindText, string LocalText, string IncomingText)
{
    /// <summary>RA-03: a value is longer than the row shows; the full (neutralised) values are in <see cref="FullLocalText"/> / <see cref="FullIncomingText"/>.</summary>
    public bool IsShortened { get; init; }

    public string FullLocalText { get; init; } = LocalText;

    public string FullIncomingText { get; init; } = IncomingText;

    public string AccessibleName { get; init; } = Title + ", " + FieldText;
}

public sealed record SyncImportRow(Guid Id, string Title, string StateText, bool CanResume);

public sealed record SyncPairedRow(Guid DeviceId, string Label, string Pin, string PairedText);

/// <summary>A package in the LAN inbox. <see cref="FromDevice"/>: the paired device the authenticated session received it from (SR-04).</summary>
public sealed record SyncInboxRow(Guid PackageId, string Path, Guid FromDevice, string Title, string Detail);

public sealed record SyncTransferRow(Guid Id, string Title, string StateText, bool CanResume, bool CanDiscard, bool Outgoing);

/// <summary>A foreign folder of the package under review and the local folder it is mapped to (only registered folders are offered).</summary>
public sealed partial class SyncSourceMapRow : ObservableObject
{
    public SyncSourceMapRow(Guid foreignId, string title, IReadOnlyList<OptionRow> options, Guid? selected)
    {
        ForeignId = foreignId;
        Title = title;
        Options = options;
        Selected = options.FirstOrDefault(o => o.Id == selected) ?? options[0];
    }

    public Guid ForeignId { get; }

    public string Title { get; }

    public IReadOnlyList<OptionRow> Options { get; }

    [ObservableProperty]
    public partial OptionRow Selected { get; set; }
}

/// <summary>
/// Devices &amp; sync page (Phase 16). Four separate workflows, never mixed: export metadata to a file, import metadata from a file (review
/// → resolve every conflict → apply), LAN (off by default: pairing, sending a metadata package to a paired device, receiving), and
/// physical file transfer (plan → preview → approve → send; the receiving user approves separately). Every database, file and network
/// call runs off the UI thread through the Application services.
/// </summary>
public sealed partial class DeviceSyncViewModel : ObservableObject, IDisposable
{
    public const int ConflictPageSize = 100;

    /// <summary>
    /// RA-03: characters of a value shown in a row (every user field fits: names, descriptions and tags are at most 10,000); a longer
    /// value (extracted text of a new item) is marked as shortened and shown whole under "Full values".
    /// </summary>
    public const int RowValueLength = 12_000;
    public const int MaxTransferItems = 10_000;

    private readonly IDeviceIdentityStore _identity;
    private readonly MetadataExportService _export;
    private readonly MetadataImportService _import;
    private readonly ILanSyncService _lan;
    private readonly ITransferPlanner _planner;
    private readonly ILibraryCatalog _catalog;
    private readonly ITagService _tags;
    private readonly ICollectionService _collections;
    private readonly ILocalizer _l;
    private readonly IUiDispatcher _dispatcher;
    private readonly ILogger<DeviceSyncViewModel> _logger;
    private CancellationTokenSource? _operation;
    private long _conflictAfter;
    private bool _subscribed;
    private TransferPlan? _plan;

    public DeviceSyncViewModel(IDeviceIdentityStore identity, MetadataExportService export, MetadataImportService import, ILanSyncService lan, ITransferPlanner planner,
        ILibraryCatalog catalog, ITagService tags, ICollectionService collections, ILocalizer localizer, IUiDispatcher dispatcher, ILogger<DeviceSyncViewModel> logger)
    {
        _identity = identity;
        _export = export;
        _import = import;
        _lan = lan;
        _planner = planner;
        _catalog = catalog;
        _tags = tags;
        _collections = collections;
        _l = localizer;
        _dispatcher = dispatcher;
        _logger = logger;
    }

    /// <summary>Raised (on the UI thread) when a pairing code must be shown and confirmed.</summary>
    public event EventHandler<PairingPrompt>? PairingPromptRequested;

    /// <summary>Raised (on the UI thread) when another device offers files: the page shows the preview and asks for approval.</summary>
    public event EventHandler<IncomingTransferRequest>? IncomingTransferRequested;

    public ObservableCollection<SyncScopeOption> ScopeOptions { get; } = [];

    public ObservableCollection<string> ExportPreviewLines { get; } = [];

    public ObservableCollection<string> ReviewLines { get; } = [];

    public ObservableCollection<SyncSourceMapRow> SourceMappings { get; } = [];

    public ObservableCollection<SyncConflictRow> Conflicts { get; } = [];

    public ObservableCollection<OptionRow> ConflictKindOptions { get; } = [];

    /// <summary>CHECK2-007: the changes the shown review makes without a conflict (paged).</summary>
    public ObservableCollection<SyncChangeRow> Changes { get; } = [];

    public ObservableCollection<OptionRow> ChangeFieldOptions { get; } = [];

    public ObservableCollection<SyncImportRow> Imports { get; } = [];

    public ObservableCollection<SyncPairedRow> PairedDevices { get; } = [];

    public ObservableCollection<SyncInboxRow> Inbox { get; } = [];

    public ObservableCollection<string> TransferPreviewLines { get; } = [];

    public ObservableCollection<SyncTransferRow> Transfers { get; } = [];

    // ------------------------------------------------------------------ this device
    [ObservableProperty]
    public partial string DeviceLabel { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string DeviceIdText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string KeyPinText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IdentityUsable { get; set; }

    [ObservableProperty]
    public partial bool IdentityBlocked { get; set; }

    [ObservableProperty]
    public partial string IdentityStatusText { get; set; } = string.Empty;

    // ------------------------------------------------------------------ export
    [ObservableProperty]
    public partial SyncScopeOption? SelectedScope { get; set; }

    [ObservableProperty]
    public partial bool IncludeDescriptions { get; set; } = true;

    [ObservableProperty]
    public partial bool IncludeFavorites { get; set; } = true;

    [ObservableProperty]
    public partial bool IncludeTags { get; set; } = true;

    [ObservableProperty]
    public partial bool IncludeCollections { get; set; } = true;

    [ObservableProperty]
    public partial bool IncludeSmartCollections { get; set; } = true;

    [ObservableProperty]
    public partial bool IncludeLocations { get; set; } = true;

    [ObservableProperty]
    public partial bool IncludeFolderPaths { get; set; }

    [ObservableProperty]
    public partial bool IncludeMedia { get; set; }

    [ObservableProperty]
    public partial bool IncludeMediaLocation { get; set; }

    [ObservableProperty]
    public partial bool IncludeContentText { get; set; }

    [ObservableProperty]
    public partial bool IncludeTombstones { get; set; } = true;

    [ObservableProperty]
    public partial bool ExcludeUnavailable { get; set; }

    [ObservableProperty]
    public partial string ExcludeExtensionsText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasExportPreview { get; set; }

    // ------------------------------------------------------------------ import review
    [ObservableProperty]
    public partial Guid? ReviewId { get; set; }

    [ObservableProperty]
    public partial bool HasReview { get; set; }

    [ObservableProperty]
    public partial string ReviewTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool CreateUnmatched { get; set; } = true;

    [ObservableProperty]
    public partial bool MatchByContent { get; set; } = true;

    [ObservableProperty]
    public partial bool ApplyDeletions { get; set; }

    [ObservableProperty]
    public partial OptionRow? SelectedConflictKind { get; set; }

    [ObservableProperty]
    public partial SyncConflictRow? SelectedConflict { get; set; }

    [ObservableProperty]
    public partial bool HasConflicts { get; set; }

    [ObservableProperty]
    public partial bool HasMoreConflicts { get; set; }

    [ObservableProperty]
    public partial string ConflictSummary { get; set; } = string.Empty;

    [ObservableProperty]
    public partial OptionRow? SelectedChangeField { get; set; }

    [ObservableProperty]
    public partial bool HasChanges { get; set; }

    [ObservableProperty]
    public partial bool HasMoreChanges { get; set; }

    [ObservableProperty]
    public partial string ChangeSummary { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool CanApply { get; set; }

    [ObservableProperty]
    public partial bool HasSourceMappings { get; set; }

    // ------------------------------------------------------------------ LAN
    [ObservableProperty]
    public partial bool LanEnabled { get; set; }

    [ObservableProperty]
    public partial string LanStateText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsReceiving { get; set; }

    [ObservableProperty]
    public partial bool CanStartReceiving { get; set; }

    [ObservableProperty]
    public partial bool AllowPairing { get; set; }

    [ObservableProperty]
    public partial bool LoopbackOnly { get; set; }

    [ObservableProperty]
    public partial double ReceiveMinutes { get; set; } = 10;

    [ObservableProperty]
    public partial string SessionText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string RemoteAddress { get; set; } = string.Empty;

    [ObservableProperty]
    public partial SyncPairedRow? SelectedPeer { get; set; }

    [ObservableProperty]
    public partial bool HasPeerSelection { get; set; }

    [ObservableProperty]
    public partial bool HasNoPeers { get; set; } = true;

    [ObservableProperty]
    public partial SyncInboxRow? SelectedInbox { get; set; }

    [ObservableProperty]
    public partial bool HasInboxSelection { get; set; }

    [ObservableProperty]
    public partial string ReceiveProgressText { get; set; } = string.Empty;

    // ------------------------------------------------------------------ transfers
    [ObservableProperty]
    public partial SyncScopeOption? SelectedTransferScope { get; set; }

    [ObservableProperty]
    public partial bool HasTransferPlan { get; set; }

    [ObservableProperty]
    public partial bool CanSendPlan { get; set; }

    [ObservableProperty]
    public partial SyncTransferRow? SelectedTransfer { get; set; }

    [ObservableProperty]
    public partial bool CanResumeTransfer { get; set; }

    [ObservableProperty]
    public partial bool CanDiscardTransfer { get; set; }

    // ------------------------------------------------------------------ shared
    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial bool IsIdle { get; set; } = true;

    [ObservableProperty]
    public partial string ProgressText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasMessage { get; set; }

    [ObservableProperty]
    public partial string Message { get; set; } = string.Empty;

    [ObservableProperty]
    public partial NoticeSeverity MessageSeverity { get; set; }

    partial void OnIsBusyChanged(bool value)
    {
        IsIdle = !value;
        UpdateCommands();
    }

    partial void OnSelectedPeerChanged(SyncPairedRow? value)
    {
        HasPeerSelection = value is not null;
        UpdateCommands();
    }

    partial void OnSelectedInboxChanged(SyncInboxRow? value) => HasInboxSelection = value is not null;

    partial void OnSelectedTransferChanged(SyncTransferRow? value) => UpdateCommands();

    partial void OnIncludeMediaChanged(bool value)
    {
        if (!value)
        {
            IncludeMediaLocation = false;
        }
    }

    partial void OnIncludeLocationsChanged(bool value)
    {
        if (!value)
        {
            IncludeFolderPaths = false;
        }
    }

    partial void OnSelectedChangeFieldChanged(OptionRow? value)
    {
        if (ReviewId is not null && !_showingReview)
        {
            _ = ReloadChangesAsync();
        }
    }

    partial void OnSelectedConflictKindChanged(OptionRow? value)
    {
        if (ReviewId is not null)
        {
            _ = ReloadConflictsAsync();
        }
    }

    private void UpdateCommands()
    {
        CanStartReceiving = LanEnabled && IdentityUsable && !IsBusy;
        CanSendPlan = HasTransferPlan && _plan is { Files.Count: > 0 } && SelectedPeer is not null && !IsBusy;
        CanResumeTransfer = SelectedTransfer is { CanResume: true } && !IsBusy && (SelectedTransfer.Outgoing ? SelectedPeer is not null : true);
        CanDiscardTransfer = SelectedTransfer is { CanDiscard: true } && !IsBusy;
        CanApply = ReviewId is not null && !IsBusy && _canApplyReview;
    }

    private bool _canApplyReview;
    private long _reviewRevision;
    private long _changeAfter;
    private long _totalChanges;
    private readonly HashSet<long> _shown = [];
    private long _shownBefore;
    private bool _showingReview;

    // ================================================================== loading
    public async Task LoadAsync()
    {
        if (!_subscribed)
        {
            _subscribed = true;
            _lan.StateChanged += OnLanChanged;
            _lan.PairingRequested += OnPairingRequested;
            _lan.TransferRequested += OnTransferRequested;
            _lan.ReceiveProgress += OnReceiveProgress;
        }

        try
        {
            await Task.Run(LoadIdentity);
            await LoadScopesAsync();
            await LoadImportsAsync();
            await RefreshLanAsync();
            await LoadTransfersAsync();
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            Show(NoticeSeverity.Error, _l.Format("Library_LoadFailed", ErrorText.Describe(ex, _l)));
        }
    }

    private void LoadIdentity()
    {
        var identity = _identity.GetIdentity();
        var pin = identity.IsUsable ? FormatPin(_lan.LocalKeyPin) : string.Empty;
        _dispatcher.TryEnqueue(() =>
        {
            DeviceLabel = identity.Label;
            DeviceIdText = identity.ShortId;
            KeyPinText = pin;
            IdentityUsable = identity.IsUsable;
            IdentityBlocked = !identity.IsUsable;
            IdentityStatusText = _l.GetString(identity.Status switch
            {
                DeviceIdentityStatus.Valid => "Sync_IdentityValid",
                DeviceIdentityStatus.CopiedFromAnotherInstallation => "Sync_IdentityCopied",
                _ => "Sync_IdentityDamaged",
            });
            UpdateCommands();
        });
    }

    private static string FormatPin(string pin) => string.Join(' ', Enumerable.Range(0, 4).Select(i => pin.Substring(i * 4, 4).ToUpperInvariant()));

    private async Task LoadScopesAsync()
    {
        var collections = await _collections.ListAllAsync();
        var tags = await _tags.ListAsync();
        ScopeOptions.Clear();
        ScopeOptions.Add(new SyncScopeOption("all", _l.GetString("Sync_ScopeAll")));
        ScopeOptions.Add(new SyncScopeOption("favorites", _l.GetString("Sync_ScopeFavorites"), Favorites: true));
        foreach (var c in collections.Where(c => !c.IsSmart))
        {
            ScopeOptions.Add(new SyncScopeOption("c:" + c.Id.ToString("D"), _l.Format("Sync_ScopeCollection", c.Name), CollectionId: c.Id));
        }

        foreach (var t in tags)
        {
            ScopeOptions.Add(new SyncScopeOption("t:" + t.Id.ToString("D"), _l.Format("Sync_ScopeTag", t.Name), TagId: t.Id));
        }

        SelectedScope ??= ScopeOptions[0];
        SelectedTransferScope ??= ScopeOptions.Count > 1 ? ScopeOptions[1] : ScopeOptions[0];
    }

    // ================================================================== this device
    public async Task SaveLabelAsync()
    {
        try
        {
            var label = DeviceIdentity.NormalizeLabel(DeviceLabel);
            await Task.Run(() => _identity.SetLabel(label));
            DeviceLabel = label;
            Show(NoticeSeverity.Success, _l.GetString("Sync_LabelSaved"));
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            Show(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
        }
    }

    /// <summary>Creates a new device identity (the page asks for confirmation first). Pairings and the LAN key are discarded.</summary>
    public async Task ResetIdentityAsync()
    {
        try
        {
            await Task.Run(() => _identity.Reset());
            await Task.Run(LoadIdentity);
            await RefreshLanAsync();
            Show(NoticeSeverity.Success, _l.GetString("Sync_IdentityRenewed"));
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            Show(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
        }
    }

    // ================================================================== export
    public ExportRequest BuildExportRequest()
    {
        var c = PortableCategories.None;
        c |= IncludeDescriptions ? PortableCategories.Descriptions : 0;
        c |= IncludeFavorites ? PortableCategories.Favorites : 0;
        c |= IncludeTags ? PortableCategories.Tags : 0;
        c |= IncludeCollections ? PortableCategories.Collections : 0;
        c |= IncludeSmartCollections ? PortableCategories.SmartCollections : 0;
        c |= IncludeLocations ? PortableCategories.Locations : 0;
        c |= IncludeLocations && IncludeFolderPaths ? PortableCategories.FolderPaths : 0;
        c |= IncludeMedia ? PortableCategories.Media : 0;
        c |= IncludeMedia && IncludeMediaLocation ? PortableCategories.MediaLocation : 0;
        c |= IncludeContentText ? PortableCategories.ContentText : 0;
        c |= IncludeTombstones ? PortableCategories.Tombstones : 0;
        return new ExportRequest
        {
            Filter = Filter(SelectedScope),
            Categories = c,
            ExcludeUnavailable = ExcludeUnavailable,
            ExcludeExtensions = ExcludeExtensionsText.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(e => e.TrimStart('.').ToLowerInvariant()).Where(e => e.Length is > 0 and <= 20).Distinct().ToList(),
        };
    }

    private static ItemQuery? Filter(SyncScopeOption? scope) => scope switch
    {
        { CollectionId: { } c } => new ItemQuery { CollectionId = c, IncludeSubcollections = true },
        { TagId: { } t } => new ItemQuery { TagId = t },
        { Favorites: true } => new ItemQuery { FavoritesOnly = true },
        _ => null,
    };

    public async Task PreviewExportAsync()
    {
        await RunAsync(async ct =>
        {
            var preview = await _export.PreviewAsync(BuildExportRequest(), ct);
            ExportPreviewLines.Clear();
            ExportPreviewLines.Add(_l.Format("Sync_PreviewItems", N(preview.Items)));
            if (preview.ExcludedItems > 0)
            {
                ExportPreviewLines.Add(_l.Format("Sync_PreviewExcluded", N(preview.ExcludedItems)));
            }

            ExportPreviewLines.Add(_l.Format("Sync_PreviewDefinitions", N(preview.Tags), N(preview.Collections), N(preview.Sources)));
            if (preview.Tombstones > 0)
            {
                ExportPreviewLines.Add(_l.Format("Sync_PreviewTombstones", N(preview.Tombstones)));
            }

            if (preview.ItemsWithContentText > 0)
            {
                ExportPreviewLines.Add(_l.Format("Sync_PreviewContentText", N(preview.ItemsWithContentText)));
            }

            if (preview.ItemsWithMediaLocation > 0)
            {
                ExportPreviewLines.Add(_l.Format("Sync_PreviewGps", N(preview.ItemsWithMediaLocation)));
            }

            if (preview.Categories.HasFlag(PortableCategories.FolderPaths))
            {
                ExportPreviewLines.Add(_l.GetString("Sync_PreviewFolderPaths"));
            }

            foreach (var note in preview.Notes)
            {
                ExportPreviewLines.Add(_l.GetString(note == "smart-dependencies" ? "Sync_PreviewSmartDependencies" : "Sync_PreviewAncestors"));
            }

            ExportPreviewLines.Add(_l.GetString("Sync_PreviewNoFiles"));
            HasExportPreview = true;
        });
    }

    public string SuggestedExportName => $"ArchiveX {DeviceLabel} {DateTime.Now.ToString("yyyy-MM-dd HHmm", CultureInfo.InvariantCulture)}";

    public async Task ExportAsync(string path)
    {
        await RunAsync(async ct =>
        {
            var progress = new Progress<SyncProgress>(p => ProgressText = DescribeProgress(p));
            var result = await _export.ExportAsync(BuildExportRequest(), path, overwrite: true, progress, ct);
            Show(NoticeSeverity.Success, _l.Format("Sync_ExportDone", N(result.Manifest.Counts.Items), Bytes(result.FileBytes), Path.GetFileName(result.Path)));
        });
    }

    // ================================================================== import
    public async Task OpenPackageAsync(string path)
    {
        await RunAsync(async ct =>
        {
            var progress = new Progress<SyncProgress>(p => ProgressText = DescribeProgress(p));
            var review = await _import.OpenAsync(path, progress, ct);
            await ShowReviewAsync(review);
            await LoadImportsAsync();
        });
    }

    /// <summary>
    /// SR-04: opens a package of the LAN inbox. The receive path accepted it only from the authenticated paired device that wrote it;
    /// while that device is still paired, the package may use the agreements with it. Otherwise (the pairing was revoked) it is opened
    /// like a file.
    /// </summary>
    public async Task OpenReceivedPackageAsync(SyncInboxRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        await RunAsync(async ct =>
        {
            var progress = new Progress<SyncProgress>(p => ProgressText = DescribeProgress(p));
            var paired = await Task.Run(() => _lan.PairedDevices.Any(p => p.DeviceId == row.FromDevice), ct);
            var review = paired
                ? await _import.OpenReceivedAsync(row.Path, row.FromDevice, progress, ct)
                : await _import.OpenAsync(row.Path, progress, ct);
            await ShowReviewAsync(review);
            await LoadImportsAsync();
        });
    }

    public async Task ResumeImportAsync(Guid importId)
    {
        await RunAsync(async ct => await ShowReviewAsync(await _import.GetReviewAsync(importId, ct)));
    }

    private async Task ShowReviewAsync(ImportReview review)
    {
        ReviewId = review.Import.Id;
        HasReview = true;
        ReviewTitle = _l.Format("Sync_ReviewTitle", UntrustedText.ForReview(review.Manifest.OriginLabel, 400), review.Manifest.CreatedUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture),
            N(review.Manifest.Counts.Items));
        CreateUnmatched = review.Options.CreateUnmatched;
        MatchByContent = review.Options.MatchByContent;
        ApplyDeletions = review.Options.ApplyDeletions;
        var c = review.Counters;
        ReviewLines.Clear();
        if (!review.PeerAuthenticated)
        {
            ReviewLines.Add(_l.GetString("Sync_ReviewFromFile")); // SR-04
        }

        if (review.Manifest.Partial)
        {
            ReviewLines.Add(_l.GetString("Sync_ReviewPartial"));
        }

        if (review.IsNewerMinorVersion)
        {
            ReviewLines.Add(_l.GetString("Sync_ReviewNewerMinor"));
        }

        ReviewLines.Add(_l.Format("Sync_ReviewMatched", N(c.ItemsMatched), N(c.ItemsMatchedByLocation), N(c.ItemsMatchedByContent)));
        ReviewLines.Add(_l.Format("Sync_ReviewChanges", N(c.ItemsUpdated), N(c.ItemsSame), N(c.ItemsStale)));
        ReviewLines.Add(_l.Format("Sync_ReviewNew", N(c.ItemsCreated), N(c.TagsNew), N(c.CollectionsNew)));
        if (c.ItemsCreated > 0)
        {
            ReviewLines.Add(_l.GetString("Sync_ReviewMetadataOnly"));
        }

        ReviewLines.Add(_l.Format("Sync_ReviewFields", N(c.FieldsTakenIncoming), N(c.FieldsKeptLocal), N(c.FieldsMerged)));
        if (c.DeletionsOffered > 0)
        {
            ReviewLines.Add(_l.Format(review.Options.ApplyDeletions ? "Sync_ReviewDeletionsApplied" : "Sync_ReviewDeletionsOffered", N(c.DeletionsOffered)));
        }

        if (c.Invalid > 0)
        {
            ReviewLines.Add(_l.Format("Sync_ReviewInvalid", N(c.Invalid)));
        }

        SourceMappings.Clear();
        var options = new List<OptionRow> { new(null, _l.GetString("Sync_NotMapped")) };
        options.AddRange(review.LocalSources.Select(s => new OptionRow(s.Id, s.Name + " — " + s.RootPath)));
        foreach (var s in review.Sources)
        {
            var title = UntrustedText.ForReview(s.Source.RootPath is { } root ? $"{s.Source.Name} ({root})" : s.Source.Name, 1000);
            SourceMappings.Add(new SyncSourceMapRow(s.Source.Id, _l.Format("Sync_ForeignFolder", title, N(s.Items)), options, s.MappedTo));
        }

        HasSourceMappings = SourceMappings.Count > 0;
        ConflictKindOptions.Clear();
        ConflictKindOptions.Add(new OptionRow(null, _l.GetString("Sync_KindAll")));
        foreach (var kind in review.ConflictCounts.Keys.Order())
        {
            ConflictKindOptions.Add(new OptionRow(new Guid((int)kind, 0, 0, new byte[8]), KindText(kind)));
        }

        SelectedConflictKind = ConflictKindOptions[0];
        _canApplyReview = review.CanApply;
        _reviewRevision = review.Revision;
        var total = review.ConflictCounts.Values.Sum(v => v.Total);
        ConflictSummary = total == 0 ? _l.GetString("Sync_NoConflicts") : _l.Format("Sync_ConflictSummary", N(total), N(review.UnresolvedConflicts));

        // CHECK2-007: every change without a conflict, field by field, with the current and the incoming value.
        _showingReview = true;
        try
        {
            ChangeFieldOptions.Clear();
            ChangeFieldOptions.Add(new OptionRow(null, _l.GetString("Sync_FieldAll")));
            foreach (var field in review.ChangeCounts.Keys.Order())
            {
                ChangeFieldOptions.Add(new OptionRow(new Guid((int)field, 0, 0, new byte[8]), ChangeFieldText(field) + " (" + N(review.ChangeCounts[field]) + ")"));
            }

            SelectedChangeField = ChangeFieldOptions[0];
        }
        finally
        {
            _showingReview = false;
        }

        _totalChanges = review.TotalChanges;
        _shown.Clear();
        _shownBefore = review.ShownChanges;
        UpdateChangeSummary();
        await ReloadConflictsAsync();
        await ReloadChangesAsync();
        UpdateCommands();
    }

    /// <summary>RA-03: says how many listed changes are not on screen yet (Apply leaves those alone).</summary>
    private void UpdateChangeSummary()
    {
        var shown = Math.Max(_shown.Count, _shownBefore);
        ChangeSummary = _totalChanges == 0 ? _l.GetString("Sync_NoChanges")
            : shown >= _totalChanges ? _l.Format("Sync_ChangeSummaryTotal", N(_totalChanges))
            : _l.Format("Sync_ChangeSummaryNotShown", N(_totalChanges), N(_totalChanges - shown));
    }

    private ConflictField? SelectedField => SelectedChangeField?.Id is { } id ? (ConflictField)id.ToByteArray()[0] : null;

    private async Task ReloadChangesAsync()
    {
        _changeAfter = 0;
        Changes.Clear();
        await LoadMoreChangesAsync();
    }

    public async Task LoadMoreChangesAsync()
    {
        if (ReviewId is not { } id)
        {
            return;
        }

        try
        {
            var page = await _import.GetChangesAsync(id, SelectedField, _changeAfter, ConflictPageSize);
            foreach (var c in page)
            {
                Changes.Add(ToRow(c));
            }

            // RA-03: these rows are on screen now; a reviewed apply makes only changes that were.
            await _import.MarkChangesShownAsync(id, _reviewRevision, page.Select(c => c.Seq).ToList());
            foreach (var c in page)
            {
                _shown.Add(c.Seq);
            }

            UpdateChangeSummary();

            if (page.Count > 0)
            {
                _changeAfter = page[^1].Seq;
            }

            HasMoreChanges = page.Count == ConflictPageSize;
            HasChanges = Changes.Count > 0;
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            Show(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
        }
    }

    private string ChangeFieldText(ConflictField field) =>
        field == ConflictField.Existence ? _l.GetString("Sync_ChangeFieldRecord") : _l.GetString("Sync_Field" + field);

    private SyncChangeRow ToRow(SyncChange c)
    {
        string Value(string? text) => c.Field == ConflictField.Favorite
            ? _l.GetString(text == "1" ? "Sync_FavoriteYes" : "Sync_FavoriteNo")
            : text is null ? _l.GetString(c.Field is ConflictField.Existence or ConflictField.Details ? "Sync_ValueNone" : "Sync_ValueEmpty")
            : text.Length == 0 ? _l.GetString("Sync_ValueEmpty") : FieldLines(c.Field, text);
        var title = UntrustedText.ForReview(c.Label ?? c.RecordKey, 400);
        var field = ChangeFieldText(c.Field);
        var kind = _l.GetString("Sync_Change" + c.Kind);
        var local = Neutral(c.Kind == SyncChangeKind.Create ? _l.GetString("Sync_ValueNone") : Value(c.LocalText));
        var incoming = Neutral(c.Kind == SyncChangeKind.Delete ? _l.GetString("Sync_ValueDeleted") : Value(c.IncomingText));
        var (shortLocal, shortIncoming, shortened) = (Shorten(local), Shorten(incoming), local.Length > RowValueLength || incoming.Length > RowValueLength);
        return new SyncChangeRow(c.Seq, title, field, kind, shortLocal, shortIncoming)
        {
            AccessibleName = _l.Format("Sync_ChangeAccessible", title, field, kind, shortLocal, shortIncoming),
            IsShortened = shortened,
            FullLocalText = local,
            FullIncomingText = incoming,
        };
    }

    /// <summary>
    /// RA-03: package text with control, bidi-control, invisible formatting (zero-width) and malformed characters made visible (never shortened here). Line breaks
    /// between lines are kept; every other control character, a lone CR included, becomes U+FFFD.
    /// </summary>
    private static string Neutral(string text) =>
        string.Join('\n', text.Split('\n').Select(line => UntrustedText.ForReview(line, Math.Max(1, line.Length))));

    private static string Shorten(string text) => text.Length <= RowValueLength ? text : text[..(RowValueLength - 1)] + "…";

    /// <summary>
    /// RA-03: a whole-record value ("Name: …" lines, <see cref="ReviewText"/>) with its field names in the UI language; other values
    /// unchanged. Line breaks inside a value stay (they are followed by an indent, so they cannot look like another field).
    /// </summary>
    private string FieldLines(ConflictField field, string text)
    {
        if (field is not (ConflictField.Existence or ConflictField.Details or ConflictField.TagDefinition or ConflictField.CollectionDefinition))
        {
            return text;
        }

        return string.Join('\n', ReviewText.Parse(text).Select(line => line.Key is null ? line.Value
            : _l.GetString("Sync_Detail" + line.Key) + ": " + (line.Key == ReviewText.Favorite
                ? _l.GetString(line.Value == "1" ? "Sync_FavoriteYes" : "Sync_FavoriteNo")
                : line.Value)));
    }

    private ConflictKind? SelectedKind => SelectedConflictKind?.Id is { } id ? (ConflictKind)id.ToByteArray()[0] : null;

    private async Task ReloadConflictsAsync()
    {
        _conflictAfter = 0;
        Conflicts.Clear();
        await LoadMoreConflictsAsync();
    }

    public async Task LoadMoreConflictsAsync()
    {
        if (ReviewId is not { } id)
        {
            return;
        }

        try
        {
            var page = await _import.GetConflictsAsync(id, SelectedKind, _conflictAfter, ConflictPageSize);
            foreach (var c in page)
            {
                Conflicts.Add(ToRow(c));
            }

            if (page.Count > 0)
            {
                _conflictAfter = page[^1].Seq;
            }

            HasMoreConflicts = page.Count == ConflictPageSize;
            HasConflicts = Conflicts.Count > 0;
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            Show(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
        }
    }

    private SyncConflictRow ToRow(SyncConflict c)
    {
        string Value(string? text) => c.Field == ConflictField.Favorite
            ? _l.GetString(text == "1" ? "Sync_FavoriteYes" : "Sync_FavoriteNo")
            : text is null ? _l.GetString(c.Field == ConflictField.Existence ? "Sync_ValueDeleted" : "Sync_ValueEmpty")
            : text.Length == 0 ? _l.GetString("Sync_ValueEmpty") : FieldLines(c.Field, text);
        var title = UntrustedText.ForReview(c.Label ?? c.RecordKey, 400);
        var field = _l.GetString("Sync_Field" + c.Field);
        var resolution = _l.GetString("Sync_Resolution" + c.Resolution);
        var local = Neutral(Value(c.LocalText));
        var incoming = Neutral(Value(c.IncomingText));
        var (shortLocal, shortIncoming) = (Shorten(local), Shorten(incoming));
        return new SyncConflictRow(c.Seq, title, field, KindText(c.Kind), shortLocal, shortIncoming, c.CanMerge, resolution)
        {
            AccessibleName = _l.Format("Sync_ConflictAccessible", title, field, shortLocal, shortIncoming, resolution),
            IsShortened = local.Length > RowValueLength || incoming.Length > RowValueLength,
            FullLocalText = local,
            FullIncomingText = incoming,
        };
    }

    private string KindText(ConflictKind kind) => _l.GetString("Sync_Kind" + kind);

    /// <summary>
    /// Applies a resolution to the selected conflict, or (when <paramref name="all"/>) to every conflict shown on the page. RA-03: a
    /// conflict behind "more" was never seen and is not decided by "all"; it keeps blocking the apply until it is loaded and decided.
    /// </summary>
    public async Task ResolveAsync(ConflictResolution resolution, bool all)
    {
        if (ReviewId is not { } id || (!all && SelectedConflict is null) || (all && Conflicts.Count == 0))
        {
            return;
        }

        await RunAsync(async ct =>
        {
            var seqs = all ? Conflicts.Select(c => c.Seq).ToList() : [SelectedConflict!.Seq];
            await _import.ResolveAsync(id, resolution, SelectedKind, seqs, onlyUnresolved: false, ct);
            await ShowReviewAsync(await _import.GetReviewAsync(id, ct));
        });
    }

    /// <summary>Folder mappings and options changed: the package is analysed again (nothing is applied).</summary>
    public async Task UpdateImportOptionsAsync()
    {
        if (ReviewId is not { } id)
        {
            return;
        }

        await RunAsync(async ct =>
        {
            var map = SourceMappings.Where(m => m.Selected.Id is not null).ToDictionary(m => m.ForeignId, m => m.Selected.Id!.Value);
            var review = await _import.UpdateOptionsAsync(id, new ImportOptions { SourceMap = map, CreateUnmatched = CreateUnmatched, MatchByContent = MatchByContent, ApplyDeletions = ApplyDeletions },
                new Progress<SyncProgress>(p => ProgressText = DescribeProgress(p)), ct);
            await ShowReviewAsync(review);
        });
    }

    public async Task ApplyImportAsync()
    {
        if (ReviewId is not { } id)
        {
            return;
        }

        await RunAsync(async ct =>
        {
            ImportCounters counters;
            try
            {
                // CHECK2-007: only the analysis this screen shows can be applied.
                counters = await _import.ApplyReviewedAsync(id, _reviewRevision, new Progress<SyncProgress>(p => ProgressText = DescribeProgress(p)), ct);
            }
            catch (StaleReviewException)
            {
                await ShowReviewAsync(await _import.GetReviewAsync(id, ct));
                Show(NoticeSeverity.Warning, _l.GetString("Sync_ReviewStale"));
                return;
            }

            Show(counters.ChangedSinceReview > 0 || counters.NotShown > 0 ? NoticeSeverity.Warning : NoticeSeverity.Success,
                counters.NotShown > 0
                    ? _l.Format("Sync_ImportDoneNotShown", N(counters.ItemsCreated), N(counters.ItemsUpdated), N(counters.ConflictsApplied), N(counters.ChangedSinceReview), N(counters.NotShown))
                    : _l.Format("Sync_ImportDone", N(counters.ItemsCreated), N(counters.ItemsUpdated), N(counters.ConflictsApplied), N(counters.ChangedSinceReview)));
            CloseReview();
            await LoadImportsAsync();
        });
    }

    public async Task DiscardImportAsync()
    {
        if (ReviewId is not { } id)
        {
            return;
        }

        await RunAsync(async ct =>
        {
            await _import.DiscardAsync(id, ct);
            CloseReview();
            await LoadImportsAsync();
        });
    }

    private void CloseReview()
    {
        ReviewId = null;
        HasReview = false;
        ReviewLines.Clear();
        Conflicts.Clear();
        Changes.Clear();
        ChangeFieldOptions.Clear();
        SourceMappings.Clear();
        HasConflicts = false;
        HasChanges = false;
        HasMoreChanges = false;
        HasSourceMappings = false;
        _canApplyReview = false;
        _reviewRevision = 0;
        _totalChanges = 0;
        _shownBefore = 0;
        _shown.Clear();
        UpdateCommands();
    }

    private async Task LoadImportsAsync()
    {
        var imports = await _import.ListAsync(20);
        Imports.Clear();
        foreach (var i in imports)
        {
            Imports.Add(new SyncImportRow(i.Id, _l.Format("Sync_ImportRow", UntrustedText.ForReview(i.OriginLabel, 400), i.CreatedUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)),
                _l.GetString("Sync_ImportState" + i.State), i.State is ImportState.Review or ImportState.Interrupted));
        }
    }

    // ================================================================== LAN
    public async Task SetLanEnabledAsync(bool enabled)
    {
        await RunAsync(async ct =>
        {
            await _lan.SetEnabledAsync(enabled, ct);
            await RefreshLanAsync();
        });
    }

    private readonly SemaphoreSlim _lanRefresh = new(1, 1);

    /// <summary>One refresh at a time (events from the LAN service and the page's own operations can overlap).</summary>
    private async Task RefreshLanAsync()
    {
        await _lanRefresh.WaitAsync();
        try
        {
            await RefreshLanCoreAsync();
        }
        finally
        {
            _lanRefresh.Release();
        }
    }

    private async Task RefreshLanCoreAsync()
    {
        var (state, session, peers, inbox) = await Task.Run(() => (_lan.State, _lan.Session, _lan.PairedDevices, _identity.GetIdentity().IsUsable ? _lan.Inbox : []));
        LanEnabled = state != LanState.Disabled;
        IsReceiving = state == LanState.Receiving;
        LanStateText = _l.GetString("Sync_Lan" + state);
        SessionText = session is null
            ? string.Empty
            : _l.Format("Sync_SessionInfo", string.Join(", ", session.Addresses.Select(a => a + ":" + session.Port.ToString(CultureInfo.InvariantCulture))),
                session.ExpiresUtc.ToLocalTime().ToString("t", CultureInfo.CurrentCulture),
                _l.GetString(session.PairingAllowed ? "Sync_PairingOpen" : "Sync_PairingClosed"));
        var selected = SelectedPeer?.DeviceId;
        PairedDevices.Clear();
        foreach (var p in peers)
        {
            PairedDevices.Add(new SyncPairedRow(p.DeviceId, p.Label, p.ShortPin, _l.Format("Sync_PairedOn", p.PairedUtc.ToLocalTime().ToString("d", CultureInfo.CurrentCulture))));
        }

        SelectedPeer = PairedDevices.FirstOrDefault(p => p.DeviceId == selected) ?? PairedDevices.FirstOrDefault();
        HasNoPeers = PairedDevices.Count == 0;
        Inbox.Clear();
        foreach (var package in inbox)
        {
            Inbox.Add(new SyncInboxRow(package.PackageId, package.Path, package.FromDevice, _l.Format("Sync_InboxRow", UntrustedText.ForReview(package.FromLabel, 400)), _l.Format("Sync_InboxDetail",
                Bytes(package.SizeBytes), package.ReceivedUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture))));
        }

        UpdateCommands();
    }

    public async Task StartReceivingAsync()
    {
        await RunAsync(async ct =>
        {
            await _lan.StartReceivingAsync(new LanReceiveOptions
            {
                AllowPairing = AllowPairing,
                LoopbackOnly = LoopbackOnly,
                Duration = TimeSpan.FromMinutes(Math.Clamp(ReceiveMinutes, 1, LanReceiveOptions.MaxMinutes)),
            }, ct);
            await RefreshLanAsync();
        });
    }

    public async Task StopReceivingAsync()
    {
        await _lan.StopReceivingAsync();
        await RefreshLanAsync();
    }

    private bool TryEndpoint(out LanEndpoint endpoint)
    {
        if (LanEndpoint.TryParse(RemoteAddress, out endpoint))
        {
            return true;
        }

        Show(NoticeSeverity.Warning, _l.GetString("Sync_AddressInvalid"));
        return false;
    }

    public async Task PairAsync()
    {
        if (!TryEndpoint(out var endpoint))
        {
            return;
        }

        await RunAsync(async ct =>
        {
            var result = await _lan.PairAsync(endpoint, prompt => _dispatcher.TryEnqueue(() => RaisePairing(prompt)), ct);
            Show(result.Paired ? NoticeSeverity.Success : NoticeSeverity.Warning,
                result.Paired ? _l.Format("Sync_Paired", result.Device!.Label) : _l.GetString(result.Reason == "declined-here" ? "Sync_PairDeclinedHere" : "Sync_PairDeclinedThere"));
            await RefreshLanAsync();
        });
    }

    private void RaisePairing(PairingPrompt prompt)
    {
        if (PairingPromptRequested is { } handler)
        {
            handler(this, prompt);
        }
        else
        {
            prompt.Confirm(false);
        }
    }

    public async Task RevokeAsync()
    {
        if (SelectedPeer is not { } peer)
        {
            return;
        }

        await _lan.RevokeAsync(peer.DeviceId);
        Show(NoticeSeverity.Success, _l.Format("Sync_Revoked", peer.Label));
        await RefreshLanAsync();
    }

    /// <summary>Exports with the current export choices to a temporary file and sends it to the selected paired device.</summary>
    public async Task SendMetadataAsync(string packagePath)
    {
        if (SelectedPeer is not { } peer || !TryEndpoint(out var endpoint))
        {
            return;
        }

        await RunAsync(async ct =>
        {
            await _lan.SendMetadataAsync(peer.DeviceId, endpoint, packagePath, new Progress<long>(b => ProgressText = _l.Format("Sync_SentBytes", Bytes(b))), ct);

            // RA-03: the paired device now holds this export: a reply from it (and only from it) may take values without a conflict
            // where this library still holds what was sent.
            await _export.RecordDeliveredAsync(packagePath, peer.DeviceId, ct);
            Show(NoticeSeverity.Success, _l.Format("Sync_MetadataSent", peer.Label));
        });
    }

    public async Task RemoveInboxAsync()
    {
        if (SelectedInbox is not { } row)
        {
            return;
        }

        await Task.Run(() => _lan.RemoveFromInbox(row.PackageId));
        await RefreshLanAsync();
    }

    // While an operation of this page runs it refreshes the LAN section itself when it ends.
    private void OnLanChanged(object? sender, EventArgs e) => _dispatcher.TryEnqueue(() =>
    {
        if (!IsBusy)
        {
            _ = RefreshLanAsync();
        }
    });

    private void OnPairingRequested(object? sender, PairingPrompt prompt)
    {
        if (!_dispatcher.TryEnqueue(() => RaisePairing(prompt)))
        {
            prompt.Confirm(false);
        }
    }

    private void OnTransferRequested(object? sender, IncomingTransferRequest request)
    {
        if (!_dispatcher.TryEnqueue(() =>
            {
                if (IncomingTransferRequested is { } handler)
                {
                    handler(this, request);
                }
                else
                {
                    request.Decline();
                }
            }))
        {
            request.Decline();
        }
    }

    private void OnReceiveProgress(object? sender, TransferProgress p) =>
        _dispatcher.TryEnqueue(() => ReceiveProgressText = _l.Format("Sync_ReceiveProgress", N(p.FilesDone), N(p.FileCount), Bytes(p.BytesDone), Bytes(p.TotalBytes),
            _l.GetString("Sync_FileState" + p.CurrentState)));

    /// <summary>Preview lines for an incoming offer (the page shows them with the destination choice).</summary>
    public IReadOnlyList<string> DescribeOffer(IncomingTransferRequest request, string? destination)
    {
        ArgumentNullException.ThrowIfNull(request);
        var lines = new List<string>
        {
            _l.Format("Sync_OfferFrom", request.From.Label, request.From.ShortPin),
            _l.Format("Sync_OfferFiles", N(request.Files.Count), Bytes(request.TotalBytes)),
        };
        lines.AddRange(request.Files.Take(20).Select(f => "• " + f.Name + " (" + Bytes(f.SizeBytes) + ")"));
        if (request.Files.Count > 20)
        {
            lines.Add(_l.Format("Sync_OfferMore", N(request.Files.Count - 20)));
        }

        if (destination is not null)
        {
            var existing = request.Files.Count(f => File.Exists(Path.Combine(destination, f.Name)));
            if (existing > 0)
            {
                lines.Add(_l.Format("Sync_OfferCollisions", N(existing)));
            }

            try
            {
                var root = Path.GetPathRoot(Path.GetFullPath(destination));
                if (root is not null)
                {
                    lines.Add(_l.Format("Sync_OfferFreeSpace", Bytes(new DriveInfo(root).AvailableFreeSpace)));
                }
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
            {
                lines.Add(_l.GetString("Sync_OfferFreeSpaceUnknown"));
            }
        }

        if (request.IsResume)
        {
            lines.Add(_l.GetString("Sync_OfferResume"));
        }

        lines.Add(_l.GetString("Sync_OfferPolicy"));
        return lines;
    }

    // ================================================================== physical transfer (outgoing)
    public async Task PlanTransferAsync()
    {
        await RunAsync(async ct =>
        {
            var ids = await CollectItemsAsync(SelectedTransferScope, ct);
            var plan = await _planner.PlanAsync(ids, new Progress<(int Done, int Total)>(p => ProgressText = _l.Format("Sync_Hashing", N(p.Done), N(p.Total))), ct);
            _plan = plan;
            TransferPreviewLines.Clear();
            TransferPreviewLines.Add(_l.Format("Sync_PlanFiles", N(plan.Files.Count), Bytes(plan.TotalBytes)));
            TransferPreviewLines.Add(_l.Format("Sync_PlanTo", SelectedPeer?.Label ?? _l.GetString("Sync_NoPeer")));
            foreach (var group in plan.Excluded.GroupBy(e => e.Reason))
            {
                TransferPreviewLines.Add(_l.Format("Sync_PlanExcluded", N(group.Count()), _l.GetString("Sync_Exclusion_" + group.Key.Replace("-", string.Empty, StringComparison.Ordinal))));
            }

            TransferPreviewLines.Add(_l.GetString("Sync_PlanPolicy"));
            TransferPreviewLines.Add(_l.GetString("Sync_PlanCancel"));
            HasTransferPlan = true;
            UpdateCommands();
        });
    }

    private async Task<IReadOnlyCollection<Guid>> CollectItemsAsync(SyncScopeOption? scope, CancellationToken ct)
    {
        var query = (Filter(scope) ?? new ItemQuery()) with { PageSize = ItemQuery.MaxPageSize, Sort = ItemSortField.Name };
        var ids = new List<Guid>();
        string? cursor = null;
        do
        {
            var page = await _catalog.QueryItemsAsync(query with { Cursor = cursor }, ct);
            ids.AddRange(page.Items.Where(i => i.Storage != StoragePresence.None).Select(i => i.Id));
            cursor = page.NextCursor;
        }
        while (cursor is not null && ids.Count < MaxTransferItems);

        return ids.Take(MaxTransferItems).ToList();
    }

    /// <summary>The user approved the shown plan: send it to the selected paired device.</summary>
    public async Task SendPlanAsync()
    {
        if (_plan is not { } plan || SelectedPeer is not { } peer || !TryEndpoint(out var endpoint))
        {
            return;
        }

        await SendAsync(peer, endpoint, plan);
        _plan = null;
        HasTransferPlan = false;
        TransferPreviewLines.Clear();
        UpdateCommands();
    }

    private async Task SendAsync(SyncPairedRow peer, LanEndpoint endpoint, TransferPlan plan)
    {
        await RunAsync(async ct =>
        {
            var progress = new Progress<TransferProgress>(p => ProgressText = _l.Format("Sync_SendProgress", N(p.FilesDone), N(p.FileCount), Bytes(p.BytesDone), Bytes(p.TotalBytes)));
            var summary = await _lan.SendFilesAsync(peer.DeviceId, endpoint, plan, progress, ct);
            Show(summary.State == TransferState.Completed ? NoticeSeverity.Success : NoticeSeverity.Warning,
                _l.Format("Sync_TransferDone", N(summary.Verified), N(summary.Failed), _l.GetString("Sync_TransferState" + summary.State)));
        });

        // Also after a cancellation or a failure: the history then shows the transfer as interrupted (resumable).
        await LoadTransfersAsync();
    }

    public async Task ResumeTransferAsync()
    {
        if (SelectedTransfer is not { CanResume: true, Outgoing: true } row || SelectedPeer is not { } peer || !TryEndpoint(out var endpoint))
        {
            return;
        }

        if (await _planner.ReloadAsync(row.Id) is { } plan)
        {
            await SendAsync(peer, endpoint, plan);
        }
    }

    public async Task DiscardTransferAsync()
    {
        if (SelectedTransfer is not { CanDiscard: true } row)
        {
            return;
        }

        await RunAsync(async ct =>
        {
            await _lan.DiscardIncomingAsync(row.Id, ct);
            await LoadTransfersAsync();
        });
    }

    private async Task LoadTransfersAsync()
    {
        var rows = await _planner.ListAsync(30);
        Transfers.Clear();
        foreach (var t in rows)
        {
            var outgoing = t.Direction == 0;
            Transfers.Add(new SyncTransferRow(t.Id,
                _l.Format(outgoing ? "Sync_TransferOut" : "Sync_TransferIn", t.PeerLabel, N(t.FileCount), Bytes(t.TotalBytes)),
                _l.GetString("Sync_TransferState" + t.State) + (t.Error is { } e ? " — " + e : string.Empty),
                t.State is TransferState.Interrupted && outgoing, t.State is TransferState.Interrupted && !outgoing, outgoing));
        }
    }

    // ================================================================== shared
    public void Cancel() => _operation?.Cancel();

    private async Task RunAsync(Func<CancellationToken, Task> work)
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        ProgressText = string.Empty;
        using var cts = new CancellationTokenSource();
        _operation = cts;
        try
        {
            await work(cts.Token);
        }
        catch (OperationCanceledException)
        {
            Show(NoticeSeverity.Informational, _l.GetString("Sync_Cancelled"));
        }
        catch (PortablePackageException ex)
        {
            // Phase 18: the reason is a localized sentence per problem (the English detail went straight to the UI before); the
            // technical detail stays in the log.
            _logger.LogInformation(ex, "A metadata package was refused ({Problem})", ex.Problem);
            Show(NoticeSeverity.Error, _l.Format("Sync_PackageRefused", _l.GetString("Sync_Problem_" + ex.Problem)));
        }
        catch (Exception ex) when (IsExpected(ex) || ex is TimeoutException || ex is System.Security.Authentication.AuthenticationException || ex is System.Net.Sockets.SocketException)
        {
            _logger.LogInformation(ex, "A device sync operation failed");
            Show(NoticeSeverity.Error, ex is System.Security.Authentication.AuthenticationException ? _l.GetString("Sync_AuthFailed") : ErrorText.Describe(ex, _l));
        }
        finally
        {
            _operation = null;
            ProgressText = string.Empty;
            IsBusy = false;
        }
    }

    private string DescribeProgress(SyncProgress p) => p.Total is { } total
        ? _l.Format("Sync_Progress" + p.Phase, N(p.Done), N(total))
        : _l.Format("Sync_Progress" + p.Phase, N(p.Done), "…");

    private static string N(long value) => value.ToString("N0", CultureInfo.CurrentCulture);

    private static string Bytes(long bytes) => ByteSizeFormatter.Format(bytes, CultureInfo.CurrentCulture);

    private void Show(NoticeSeverity severity, string message)
    {
        MessageSeverity = severity;
        Message = message;
        HasMessage = true;
    }

    private static bool IsExpected(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or System.Data.Common.DbException
            or CatalogNotFoundException or CatalogConflictException or Application.Security.UnsafePathException;

    public void Dispose()
    {
        if (_subscribed)
        {
            _subscribed = false;
            _lan.StateChanged -= OnLanChanged;
            _lan.PairingRequested -= OnPairingRequested;
            _lan.TransferRequested -= OnTransferRequested;
            _lan.ReceiveProgress -= OnReceiveProgress;
        }

        _operation?.Cancel();
    }
}
