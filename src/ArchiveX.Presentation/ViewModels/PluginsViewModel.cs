using System.Collections.ObjectModel;
using System.Globalization;
using ArchiveX.App.Services;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Organization;
using ArchiveX.Application.Plugins;
using ArchiveX.Domain.Jobs;
using ArchiveX.Plugin;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;

namespace ArchiveX.App.ViewModels;

/// <summary>One plugin in the list.</summary>
public sealed record PluginRow(
    string Id,
    string Title,
    string VersionText,
    string StatusText,
    PluginStatus Status,
    string PublisherText,
    bool CanEnable,
    bool CanDisable,
    bool CanChangePermissions,
    bool CanRemove,
    bool CanDeleteData,
    bool CanRetryRemoval,
    bool CanClassify,
    bool CanExport,
    string? ExportExtension,
    string? ExportFormat)
{
    public string AccessibleName => $"{Title}, {VersionText}, {StatusText}";
}

/// <summary>One permission in the approval dialog: what it lets the plugin see or do, in plain words.</summary>
public sealed partial class PluginPermissionChoice : ObservableObject
{
    public PluginPermissionChoice(string permission, string title, string description, bool required, bool isChecked)
    {
        Permission = permission;
        Title = title;
        Description = description;
        Required = required;
        IsChecked = isChecked || required;
    }

    public string Permission { get; }

    public string Title { get; }

    public string Description { get; }

    public bool Required { get; }

    public bool CanToggle => !Required;

    [ObservableProperty]
    public partial bool IsChecked { get; set; }
}

public sealed record PluginScopeOption(string Label, PluginItemScope Scope);

/// <summary>
/// Plugins page (Phase 17). Installation and enabling are separate steps, each approved by the user: a package is inspected and
/// previewed (nothing runs), installed disabled, and enabled only with explicitly chosen permissions after a trial start in the
/// restricted host. Runs (classifier) and exports are explicit user actions on a chosen scope. Everything here goes through
/// <see cref="PluginService"/>, which enforces the permissions; this view model only presents them.
/// </summary>
public sealed partial class PluginsViewModel : ObservableObject, IDisposable
{
    private readonly PluginService _plugins;
    private readonly PluginExportService _export;
    private readonly IPluginCatalog _catalog;
    private readonly IJobScheduler _jobs;
    private readonly ICollectionService _collections;
    private readonly ITagService _tags;
    private readonly ILocalizer _l;
    private readonly IUiDispatcher _dispatcher;
    private readonly ILogger<PluginsViewModel> _logger;
    private CancellationTokenSource? _operation;
    private bool _subscribed;

    public PluginsViewModel(PluginService plugins, PluginExportService export, IPluginCatalog catalog, IJobScheduler jobs, ICollectionService collections, ITagService tags,
        ILocalizer localizer, IUiDispatcher dispatcher, ILogger<PluginsViewModel> logger)
    {
        _plugins = plugins;
        _export = export;
        _catalog = catalog;
        _jobs = jobs;
        _collections = collections;
        _tags = tags;
        _l = localizer;
        _dispatcher = dispatcher;
        _logger = logger;
    }

    public ObservableCollection<PluginRow> Plugins { get; } = [];

    public ObservableCollection<string> DetailLines { get; } = [];

    public ObservableCollection<string> PermissionLines { get; } = [];

    public ObservableCollection<string> FailureLines { get; } = [];

    public ObservableCollection<string> LabelLines { get; } = [];

    public ObservableCollection<string> PreviewLines { get; } = [];

    public ObservableCollection<PluginPermissionChoice> PermissionChoices { get; } = [];

    public ObservableCollection<PluginScopeOption> ScopeOptions { get; } = [];

    [ObservableProperty]
    public partial PluginRow? SelectedPlugin { get; set; }

    [ObservableProperty]
    public partial bool HasSelection { get; set; }

    [ObservableProperty]
    public partial bool HasPlugins { get; set; }

    [ObservableProperty]
    public partial PluginScopeOption? SelectedScope { get; set; }

    [ObservableProperty]
    public partial bool HasFailures { get; set; }

    [ObservableProperty]
    public partial bool HasLabels { get; set; }

    [ObservableProperty]
    public partial PluginInstallPreview? PendingPreview { get; set; }

    [ObservableProperty]
    public partial bool CanApprovePreview { get; set; }

    [ObservableProperty]
    public partial string PreviewTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial string ProgressText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Message { get; set; } = string.Empty;

    [ObservableProperty]
    public partial NoticeSeverity MessageSeverity { get; set; }

    [ObservableProperty]
    public partial bool HasMessage { get; set; }

    partial void OnSelectedPluginChanged(PluginRow? value)
    {
        HasSelection = value is not null;
        _ = LoadDetailsAsync(value?.Id);
    }

    // ------------------------------------------------------------------ loading
    public async Task LoadAsync()
    {
        if (!_subscribed)
        {
            _subscribed = true;
            _plugins.Changed += OnPluginsChanged;
            _jobs.JobChanged += OnJobChanged;
        }

        await LoadScopesAsync();
        await RefreshAsync();
    }

    private async Task LoadScopesAsync()
    {
        try
        {
            var collections = await _collections.ListAllAsync();
            var tags = await _tags.ListAsync();
            ScopeOptions.Clear();
            ScopeOptions.Add(new PluginScopeOption(_l.GetString("Plugins_ScopeAll"), PluginItemScope.All));
            foreach (var c in collections.Where(c => !c.IsSmart))
            {
                ScopeOptions.Add(new PluginScopeOption(_l.Format("Plugins_ScopeCollection", c.Name), new PluginItemScope(CollectionId: c.Id)));
            }

            foreach (var t in tags)
            {
                ScopeOptions.Add(new PluginScopeOption(_l.Format("Plugins_ScopeTag", t.Name), new PluginItemScope(TagId: t.Id)));
            }

            SelectedScope ??= ScopeOptions[0];
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            _logger.LogInformation(ex, "Plugin scopes could not be loaded");
        }
    }

    public async Task RefreshAsync()
    {
        var selected = SelectedPlugin?.Id;
        IReadOnlyList<PluginInfo> list;
        try
        {
            list = await _plugins.ListAsync();
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            Show(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
            return;
        }

        Plugins.Clear();
        foreach (var info in list)
        {
            Plugins.Add(ToRow(info));
        }

        HasPlugins = Plugins.Count > 0;
        SelectedPlugin = Plugins.FirstOrDefault(p => p.Id == selected) ?? Plugins.FirstOrDefault();
    }

    private PluginRow ToRow(PluginInfo info)
    {
        var m = info.Manifest;
        var status = info.Status;
        var installed = info.Record.State == PluginInstallState.Installed;
        var runnable = status is PluginStatus.Enabled;
        var exporter = m?.Exporter;
        return new PluginRow(
            info.Record.Id,
            m?.Name ?? info.Record.Id,
            _l.Format("Plugins_VersionText", info.Record.Version),
            _l.GetString("Plugins_Status_" + status),
            status,
            _l.Format("Plugins_PublisherClaim", m?.Publisher ?? "—"),
            CanEnable: installed && m is not null && status is PluginStatus.Disabled or PluginStatus.Failed or PluginStatus.NeedsApproval,
            CanDisable: installed && status is PluginStatus.Enabled or PluginStatus.Active or PluginStatus.Loading,
            CanChangePermissions: installed && status is PluginStatus.Enabled && m is { OptionalPermissions.Count: > 0 },
            CanRemove: status is not (PluginStatus.RemovedDataKept or PluginStatus.RemovalIncomplete),
            CanDeleteData: status is PluginStatus.RemovedDataKept,
            CanRetryRemoval: status is PluginStatus.RemovalIncomplete,
            CanClassify: runnable && m!.Implements(PluginExtensionTypes.MetadataClassifier),
            CanExport: runnable && exporter is not null,
            exporter?.FileExtension,
            exporter?.FormatName);
    }

    private async Task LoadDetailsAsync(string? id)
    {
        DetailLines.Clear();
        PermissionLines.Clear();
        FailureLines.Clear();
        LabelLines.Clear();
        HasFailures = false;
        HasLabels = false;
        if (id is null)
        {
            return;
        }

        try
        {
            var info = await _plugins.GetAsync(id);
            if (info is null || SelectedPlugin?.Id != id)
            {
                return;
            }

            var r = info.Record;
            var m = info.Manifest;
            DetailLines.Add(_l.Format("Plugins_DetailId", r.Id));
            DetailLines.Add(_l.Format("Plugins_DetailVersion", r.Version));
            DetailLines.Add(_l.Format("Plugins_PublisherClaim", m?.Publisher ?? "—"));
            DetailLines.Add(_l.GetString("Plugins_DetailUnsigned"));
            if (m is not null)
            {
                if (m.Description.Length > 0)
                {
                    DetailLines.Add(m.Description);
                }

                DetailLines.Add(_l.Format("Plugins_DetailContract", m.Contract.ToString(), PluginContract.Version));
                foreach (var e in m.Extensions)
                {
                    DetailLines.Add(_l.GetString("Plugins_Extension_" + e.Type));
                }
            }
            else
            {
                foreach (var p in info.ManifestProblems.Take(5))
                {
                    DetailLines.Add(_l.Format("Plugins_ManifestProblem", _l.GetString("Plugins_Manifest_" + p.Error), p.Field));
                }
            }

            if (info.Compatibility is { IsCompatible: false } c)
            {
                DetailLines.Add(_l.Format("Plugins_Compat_" + c.State, c.Required.ToString(), c.HostContract));
            }

            DetailLines.Add(_l.Format("Plugins_DetailPackage", r.PackageSha256.Length >= 16 ? r.PackageSha256[..16] : r.PackageSha256));
            DetailLines.Add(_l.Format("Plugins_DetailInstalled", r.InstalledUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)));
            if (info.DataBytes > 0)
            {
                DetailLines.Add(_l.Format("Plugins_DetailData", ByteSizeFormatter.Format(info.DataBytes, CultureInfo.CurrentCulture)));
            }

            DetailLines.Add(_l.GetString("Plugins_DetailIsolation"));
            if (m is not null)
            {
                foreach (var permission in m.DeclaredPermissions)
                {
                    var state = r.Granted.Contains(permission) ? "Plugins_PermGranted" : "Plugins_PermNotGranted";
                    var kind = m.RequiredPermissions.Contains(permission) ? "Plugins_PermRequired" : "Plugins_PermOptional";
                    PermissionLines.Add($"{PermissionTitle(permission)} — {_l.GetString(kind)}, {_l.GetString(state)}");
                }
            }

            foreach (var f in r.Failures.Reverse())
            {
                FailureLines.Add(_l.Format("Plugins_FailureLine", f.Utc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture), _l.GetString("Plugins_Failure_" + f.Kind)));
            }

            HasFailures = FailureLines.Count > 0;
            var (items, top) = await _catalog.ReadLabelSummaryAsync(id, 12, CancellationToken.None);
            if (items > 0)
            {
                LabelLines.Add(_l.Format("Plugins_LabelsItems", N(items)));
                foreach (var t in top)
                {
                    LabelLines.Add(_l.Format("Plugins_LabelCount", t.Label, N(t.Items)));
                }
            }

            HasLabels = LabelLines.Count > 0;
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            _logger.LogInformation(ex, "Plugin details could not be loaded");
        }
    }

    public string PermissionTitle(string permission) => _l.GetString("Plugins_Perm_" + PermissionKey(permission) + "_Title");

    public string PermissionText(string permission) => _l.GetString("Plugins_Perm_" + PermissionKey(permission) + "_Text");

    private static string PermissionKey(string permission) => permission.Replace(".", "_", StringComparison.Ordinal);

    // ------------------------------------------------------------------ install / update
    /// <summary>Inspects a picked package (nothing runs) and fills the preview the page shows for approval.</summary>
    public async Task PreviewPackageAsync(string path)
    {
        DiscardPreview();
        await RunAsync(async ct =>
        {
            ProgressText = _l.GetString("Plugins_Inspecting");
            var preview = await _plugins.PreviewPackageAsync(path, ct);
            PreviewLines.Clear();
            var m = preview.Manifest;
            PreviewTitle = m is null ? _l.GetString("Plugins_PreviewRefusedTitle")
                : _l.Format(preview.IsUpdate ? "Plugins_PreviewUpdateTitle" : "Plugins_PreviewInstallTitle", m.Name, m.Version.ToString());
            if (preview.PackageError is { } error)
            {
                PreviewLines.Add(_l.GetString("Plugins_Package_" + error));
            }

            foreach (var p in preview.ManifestProblems.Take(10))
            {
                PreviewLines.Add(_l.Format("Plugins_ManifestProblem", _l.GetString("Plugins_Manifest_" + p.Error), p.Field));
            }

            if (m is not null)
            {
                PreviewLines.Add(_l.Format("Plugins_DetailId", m.Id));
                PreviewLines.Add(_l.Format("Plugins_PublisherClaim", m.Publisher));
                PreviewLines.Add(_l.GetString("Plugins_DetailUnsigned"));
                if (m.Description.Length > 0)
                {
                    PreviewLines.Add(m.Description);
                }

                PreviewLines.Add(_l.Format("Plugins_PreviewFiles", N(preview.FileCount), ByteSizeFormatter.Format(preview.TotalBytes, CultureInfo.CurrentCulture)));
                PreviewLines.Add(_l.Format("Plugins_DetailPackage", preview.PackageSha256?[..16] ?? "—"));
                if (preview.Compatibility is { IsCompatible: false } c)
                {
                    PreviewLines.Add(_l.Format("Plugins_Compat_" + c.State, c.Required.ToString(), c.HostContract));
                }

                if (preview.IsUpdate)
                {
                    PreviewLines.Add(_l.Format(preview.IsDowngradeOrSame ? "Plugins_PreviewNotNewer" : "Plugins_PreviewUpdateFrom", preview.InstalledVersion ?? "—"));
                    if (preview.PublisherChanged)
                    {
                        PreviewLines.Add(_l.Format("Plugins_PreviewPublisherChanged", Domain.Search.UntrustedText.ForDisplay(preview.InstalledPublisher),
                            Domain.Search.UntrustedText.ForDisplay(m.Publisher)));
                    }

                    foreach (var added in preview.AddedPermissions)
                    {
                        PreviewLines.Add(_l.Format("Plugins_PreviewNewPermission", PermissionTitle(added)));
                    }
                }

                if (preview.KeptDataPublisherChanged)
                {
                    PreviewLines.Add(_l.Format("Plugins_PreviewKeptDataOtherPublisher", Domain.Search.UntrustedText.ForDisplay(preview.KeptDataPublisher),
                        Domain.Search.UntrustedText.ForDisplay(m.Publisher)));
                }

                PreviewLines.Add(_l.GetString("Plugins_PreviewRequests"));
                foreach (var permission in m.DeclaredPermissions)
                {
                    PreviewLines.Add("• " + PermissionTitle(permission) + (m.RequiredPermissions.Contains(permission) ? string.Empty : " (" + _l.GetString("Plugins_PermOptional") + ")"));
                }

                PreviewLines.Add(_l.GetString(preview.IsUpdate ? "Plugins_PreviewUpdateNote" : "Plugins_PreviewInstallNote"));
            }

            PendingPreview = preview;
            CanApprovePreview = preview.CanInstall;
        });
    }

    public void DiscardPreview()
    {
        if (PendingPreview is { } preview)
        {
            _plugins.DiscardPreview(preview.Token);
            PendingPreview = null;
            CanApprovePreview = false;
        }
    }

    public async Task ApprovePreviewAsync()
    {
        if (PendingPreview is not { CanInstall: true } preview)
        {
            return;
        }

        PendingPreview = null;
        CanApprovePreview = false;
        await RunAsync(async ct =>
        {
            ProgressText = _l.GetString("Plugins_Installing");
            var record = await _plugins.InstallAsync(preview.Token, ct);
            await RefreshAsync();
            SelectedPlugin = Plugins.FirstOrDefault(p => p.Id == record.Id);
            Show(NoticeSeverity.Success, _l.Format(preview.IsUpdate ? (record.NeedsApproval ? "Plugins_UpdatedNeedsApproval" : "Plugins_Updated") : "Plugins_Installed",
                preview.Manifest!.Name, record.Version));
        });
    }

    // ------------------------------------------------------------------ permissions and enabling
    /// <summary>Fills <see cref="PermissionChoices"/> for the approval dialog of the selected plugin (current grants pre-checked).</summary>
    public async Task<bool> PreparePermissionChoicesAsync()
    {
        PermissionChoices.Clear();
        if (SelectedPlugin is not { } row || await _plugins.GetAsync(row.Id) is not { Manifest: { } m } info)
        {
            return false;
        }

        foreach (var permission in m.DeclaredPermissions)
        {
            PermissionChoices.Add(new PluginPermissionChoice(permission, PermissionTitle(permission), PermissionText(permission), m.RequiredPermissions.Contains(permission),
                info.Record.Granted.Contains(permission)));
        }

        return true;
    }

    /// <summary>Enables the selected plugin (or changes its grants) with the checked permissions.</summary>
    public async Task ApplyPermissionChoicesAsync()
    {
        if (SelectedPlugin is not { } row)
        {
            return;
        }

        var grants = PermissionChoices.Where(c => c.IsChecked).Select(c => c.Permission).ToArray();
        await RunAsync(async ct =>
        {
            var info = await _plugins.GetAsync(row.Id, ct);
            if (info is { Status: PluginStatus.Enabled } && grants.All(info.Record.Granted.Contains))
            {
                foreach (var revoked in info.Record.Granted.Except(grants).ToArray())
                {
                    await _plugins.RevokeAsync(row.Id, revoked, ct);
                }

                Show(NoticeSeverity.Success, _l.Format("Plugins_PermissionsChanged", row.Title));
            }
            else
            {
                ProgressText = _l.GetString("Plugins_Starting");
                var (result, detail) = await _plugins.EnableAsync(row.Id, grants, ct);
                switch (result)
                {
                    case PluginEnableResult.Enabled:
                        Show(NoticeSeverity.Success, _l.Format("Plugins_Enabled", row.Title));
                        break;
                    case PluginEnableResult.Failed:
                        var kind = detail?.Split(':')[0] ?? nameof(PluginFailureKind.PluginError);
                        Show(NoticeSeverity.Error, _l.Format("Plugins_EnableFailed", row.Title, _l.GetString("Plugins_Failure_" + kind)));
                        break;
                    default:
                        Show(NoticeSeverity.Warning, _l.Format("Plugins_EnableRefused", row.Title));
                        break;
                }
            }

            await RefreshAsync();
        });
    }

    public async Task DisableAsync()
    {
        if (SelectedPlugin is not { } row)
        {
            return;
        }

        await RunAsync(async ct =>
        {
            await _plugins.DisableAsync(row.Id, ct);
            await RefreshAsync();
            Show(NoticeSeverity.Informational, _l.Format("Plugins_Disabled", row.Title));
        });
    }

    // ------------------------------------------------------------------ removal
    public async Task RemoveAsync(bool removeData)
    {
        if (SelectedPlugin is not { } row)
        {
            return;
        }

        await RunAsync(async ct =>
        {
            var result = await _plugins.RemoveAsync(row.Id, removeData, ct);
            await RefreshAsync();
            Show(result == PluginRemovalResult.Incomplete ? NoticeSeverity.Warning : NoticeSeverity.Success, _l.Format("Plugins_Removed_" + result, row.Title));
        });
    }

    public async Task DeleteDataAsync()
    {
        if (SelectedPlugin is not { } row)
        {
            return;
        }

        await RunAsync(async ct =>
        {
            var result = await _plugins.DeleteDataAsync(row.Id, ct);
            await RefreshAsync();
            Show(result == PluginRemovalResult.Incomplete ? NoticeSeverity.Warning : NoticeSeverity.Success, _l.Format("Plugins_Removed_" + result, row.Title));
        });
    }

    public async Task RetryRemovalAsync()
    {
        await RunAsync(async ct =>
        {
            await _plugins.RecoverAsync(ct);
            await RefreshAsync();
        });
    }

    // ------------------------------------------------------------------ extension points
    /// <summary>Starts a classifier run on the chosen scope as a background job (Background tasks shows and can cancel it).</summary>
    public async Task ClassifyAsync()
    {
        if (SelectedPlugin is not { CanClassify: true } row)
        {
            return;
        }

        var scope = SelectedScope ?? ScopeOptions.FirstOrDefault();
        await RunAsync(async ct =>
        {
            var result = await _jobs.EnqueueAsync(PluginClassificationJobHandler.Request(row.Id, scope?.Scope ?? PluginItemScope.All, row.Title), ct);
            Show(NoticeSeverity.Informational, _l.Format(result.Created ? "Plugins_RunStarted" : "Plugins_RunAlready", row.Title));
        });
    }

    public string SuggestedExportName => $"ArchiveX {SelectedPlugin?.ExportFormat ?? "export"} {DateTime.Now.ToString("yyyy-MM-dd HHmm", CultureInfo.InvariantCulture)}";

    public async Task ExportAsync(string destination)
    {
        if (SelectedPlugin is not { CanExport: true } row)
        {
            return;
        }

        var scope = SelectedScope ?? ScopeOptions.FirstOrDefault();
        await RunAsync(async ct =>
        {
            var progress = new Progress<(long Done, long Total)>(p => ProgressText = _l.Format("Plugins_ExportProgress", N(p.Done), N(p.Total)));
            ProgressText = _l.GetString("Plugins_Starting");
            var result = await _export.ExportAsync(row.Id, scope?.Scope ?? PluginItemScope.All, destination, progress, ct);
            Show(NoticeSeverity.Success, _l.Format("Plugins_Exported", N(result.Items), ByteSizeFormatter.Format(result.Bytes, CultureInfo.CurrentCulture)));
        });
    }

    // ------------------------------------------------------------------ shared
    public void Cancel() => _operation?.Cancel();

    private async Task RunAsync(Func<CancellationToken, Task> work)
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        using var cts = new CancellationTokenSource();
        _operation = cts;
        try
        {
            await work(cts.Token);
        }
        catch (OperationCanceledException)
        {
            Show(NoticeSeverity.Informational, _l.GetString("Plugins_Cancelled"));
        }
        catch (PluginPermissionException ex)
        {
            Show(NoticeSeverity.Warning, _l.GetString("Plugins_Refusal_" + ex.Reason));
        }
        catch (PluginHostException ex)
        {
            Show(NoticeSeverity.Error, _l.Format("Plugins_CallFailed", _l.GetString("Plugins_Failure_" + ex.Kind)));
        }
        catch (PluginPackageException ex)
        {
            Show(NoticeSeverity.Error, _l.GetString("Plugins_Package_" + ex.Error));
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            _logger.LogInformation(ex, "A plugin operation failed");
            Show(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
        }
        finally
        {
            _operation = null;
            ProgressText = string.Empty;
            IsBusy = false;
        }
    }

    private void OnPluginsChanged(object? sender, EventArgs e) => _dispatcher.TryEnqueue(() =>
    {
        if (!IsBusy)
        {
            _ = RefreshAsync();
        }
    });

    private void OnJobChanged(object? sender, JobChangedEventArgs e)
    {
        if (e.Job.Kind != JobKind.PluginClassification || e.Job.State is not (JobState.Completed or JobState.Failed or JobState.Cancelled))
        {
            return;
        }

        _dispatcher.TryEnqueue(() =>
        {
            Show(e.Job.State == JobState.Completed ? NoticeSeverity.Success : NoticeSeverity.Warning,
                _l.Format("Plugins_Run" + e.Job.State, e.Job.Subject ?? string.Empty));
            _ = LoadDetailsAsync(SelectedPlugin?.Id);
        });
    }

    private void Show(NoticeSeverity severity, string message)
    {
        MessageSeverity = severity;
        Message = message;
        HasMessage = true;
    }

    private static string N(long value) => value.ToString("N0", CultureInfo.CurrentCulture);

    private static bool IsExpected(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or System.Data.Common.DbException;

    public void Dispose()
    {
        if (_subscribed)
        {
            _subscribed = false;
            _plugins.Changed -= OnPluginsChanged;
            _jobs.JobChanged -= OnJobChanged;
        }

        DiscardPreview();
        _operation?.Cancel();
    }
}
