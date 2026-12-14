using System.Text;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Security;
using ArchiveX.Domain.Jobs;
using ArchiveX.Plugin;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Application.Plugins;

public sealed record PluginClassificationPayload(string PluginId, Guid RunId, Guid? CollectionId, Guid? TagId);

public sealed record PluginClassificationResult(long Items, long Labeled, long Labels);

/// <summary>
/// Extension point 1 (metadata classifier, ADR-135): a persistent job that sends the scope in pages of 500 (id order, constant memory at
/// any catalog size) to the plugin and stores the validated answers as pending label rows; the run's labels replace the plugin's previous
/// labels in one transaction at the end. A failure, cancellation, disable or crash discards the pending rows: the visible labels are
/// always those of the last complete run. Nothing but the plugin-label tables is written; files are never opened.
/// </summary>
public sealed class PluginClassificationJobHandler : IJobHandler
{
    public const int PageSize = ClassifierLimits.MaxItemsPerRequest;

    private readonly PluginService _plugins;
    private readonly IPluginCatalog _catalog;
    private readonly IClock _clock;
    private readonly ILogger<PluginClassificationJobHandler> _logger;

    public PluginClassificationJobHandler(PluginService plugins, IPluginCatalog catalog, IClock clock, ILogger<PluginClassificationJobHandler> logger)
    {
        _plugins = plugins;
        _catalog = catalog;
        _clock = clock;
        _logger = logger;
    }

    public JobKind Kind => JobKind.PluginClassification;

    // Not resumed half-way: an interrupted run starts over (its pending rows are discarded first). Plugin failures are not retried.
    public JobTraits Traits { get; } = new(JobResourceClass.Cpu) { CanPause = false, Resume = ResumePolicy.Automatic, DefaultMaxAttempts = 1 };

    public static string LockFor(string pluginId) => "plugin:" + pluginId;

    public IReadOnlyCollection<string> GetLockKeys(JobRecord job)
    {
        ArgumentNullException.ThrowIfNull(job);
        var payload = JobJson.Deserialize<PluginClassificationPayload>(job.PayloadJson, "payload");
        return [LockFor(payload.PluginId)];
    }

    public static JobRequest Request(string pluginId, PluginItemScope scope, string? subject) => new(JobKind.PluginClassification, JobPriority.User)
    {
        PayloadJson = JobJson.Serialize(new PluginClassificationPayload(pluginId, Guid.NewGuid(), scope.CollectionId, scope.TagId)),
        DedupKey = LockFor(pluginId),
        Subject = subject,
        MaxAttempts = 1,
    };

    public async Task<JobOutcome> ExecuteAsync(JobContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var payload = context.ReadPayload<PluginClassificationPayload>();
        var ct = context.CancellationToken;
        var scope = new PluginItemScope(payload.CollectionId, payload.TagId);
        await _catalog.DiscardLabelRunAsync(payload.RunId, CancellationToken.None).ConfigureAwait(false);
        PluginSessionHandle session;
        try
        {
            session = await _plugins.OpenSessionAsync(payload.PluginId, PluginExtensionTypes.MetadataClassifier, [PluginPermissions.ReadItems, PluginPermissions.WriteLabels], ct)
                .ConfigureAwait(false);
        }
        catch (PluginPermissionException ex)
        {
            throw new JobFailedException("plugin.refused", "The plugin may not run: " + ex.Reason, transient: false, ex);
        }
        catch (PluginHostException ex)
        {
            throw new JobFailedException("plugin." + ex.Kind, "The plugin could not start (" + ex.Kind + ").", transient: false, ex);
        }

        await using (session.ConfigureAwait(false))
        {
            long done = 0, labeled = 0, labels = 0;
            try
            {
                var total = await _catalog.CountItemsAsync(scope, ct).ConfigureAwait(false);
                await _catalog.StartLabelRunAsync(payload.PluginId, payload.RunId, _clock.UtcNow, ct).ConfigureAwait(false);
                Guid? after = null;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var page = await _catalog.ReadItemsAsync(scope, after, PageSize, session.CanReadTags, ct).ConfigureAwait(false);
                    if (page.Count == 0)
                    {
                        break;
                    }

                    var answer = await session.ClassifyAsync(page, ct).ConfigureAwait(false);
                    var useful = answer.Where(a => a.Labels.Count > 0).ToArray();
                    if (useful.Length > 0)
                    {
                        await _catalog.AddLabelsAsync(payload.PluginId, payload.RunId, useful, ct).ConfigureAwait(false);
                    }

                    done += page.Count;
                    labeled += useful.Length;
                    labels += useful.Sum(a => a.Labels.Count);
                    after = page[^1].Id;
                    context.ReportProgress(new JobProgress(done, total, 0, null));
                    if (page.Count < PageSize)
                    {
                        break;
                    }
                }

                await _catalog.CompleteLabelRunAsync(payload.PluginId, payload.RunId, _clock.UtcNow, CancellationToken.None).ConfigureAwait(false);
                _logger.LogInformation("Plugin classification finished: {Items} item(s), {Labeled} labeled", done, labeled);
                var result = new PluginClassificationResult(done, labeled, labels);
                return new JobOutcome(JobJson.Serialize(result), $"{labeled}/{done}");
            }
            catch (Exception ex)
            {
                await _catalog.DiscardLabelRunAsync(payload.RunId, CancellationToken.None).ConfigureAwait(false);
                switch (ex)
                {
                    case OperationCanceledException:
                        throw;
                    case PluginPermissionException refused:
                        throw new JobFailedException("plugin.refused", "The plugin was disabled or lost a permission during the run (" + refused.Reason + ").", transient: false, ex);
                    case PluginHostException failed:
                        throw new JobFailedException("plugin." + failed.Kind, "The plugin failed (" + failed.Kind + "); no labels of this run were kept.", transient: false, ex);
                    default:
                        throw;
                }
            }
        }
    }
}

public sealed record PluginExportResult(long Items, long Characters, long Bytes);

/// <summary>
/// Extension point 2 (metadata exporter, ADR-135): an export the user starts for a scope and a destination they picked. ArchiveX sends the
/// items in pages, validates every piece of text and writes it (UTF-8) to a temporary file next to the destination; the destination is
/// replaced only when the whole export succeeded. The plugin never learns the path; on any failure the temporary file is deleted.
/// </summary>
public sealed class PluginExportService
{
    public const int PageSize = 500;

    private readonly PluginService _plugins;
    private readonly IPluginCatalog _catalog;
    private readonly IClock _clock;
    private readonly ILogger<PluginExportService> _logger;
    private readonly IAppPaths? _paths;
    private readonly Storage.IManagedStorageLocation? _vault;
    private readonly PathProtection _protection;

    public PluginExportService(PluginService plugins, IPluginCatalog catalog, IClock clock, ILogger<PluginExportService> logger,
        PathProtection protection, IAppPaths? paths = null, Storage.IManagedStorageLocation? vault = null)
    {
        _plugins = plugins;
        _catalog = catalog;
        _clock = clock;
        _logger = logger;
        _paths = paths;
        _vault = vault;
        _protection = protection;
    }

    /// <summary>
    /// Check #2 final re-audit (RA-07): the destination must not lie in ArchiveX's own data (database, backups, plugin code and data)
    /// or in the managed vault — compared folder by folder (not as a bare string prefix) and after Windows resolves links and subst drives.
    /// </summary>
    private async Task RequireOutsideOwnDataAsync(string destination, CancellationToken cancellationToken)
    {
        var full = Path.GetFullPath(destination);
        var roots = new List<string> { _plugins.Layout.Root };
        if (_paths is not null)
        {
            roots.Add(_paths.Root);
        }

        if (_vault is not null)
        {
            roots.Add(await _vault.GetRootAsync(cancellationToken).ConfigureAwait(false));
        }

        var folder = Path.GetDirectoryName(full) ?? full;
        if (_protection.Classify(full) == ProtectionKind.Critical)
        {
            throw new ArgumentException("The export destination must not be in a system folder.", nameof(destination));
        }

        if (roots.Any(root => SafeFileSystem.IsWithinResolved(root, full) || SafeFileSystem.IsWithinResolved(root, folder)))
        {
            throw new ArgumentException("The export destination must be outside ArchiveX's own data, the plugin folders and the managed vault.", nameof(destination));
        }
    }

    public async Task<PluginExportResult> ExportAsync(string pluginId, PluginItemScope scope, string destination, IProgress<(long Done, long Total)>? progress,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(destination);
        if (!Path.IsPathFullyQualified(destination))
        {
            throw new ArgumentException("The export destination must be a full path outside the plugin folders.", nameof(destination));
        }

        await RequireOutsideOwnDataAsync(destination, cancellationToken).ConfigureAwait(false);

        // CHECK2-002: enforced here, not only in the manifest and the save picker: plugin output is never written as an executable type.
        if (!PluginManifestParser.IsAllowedExportExtension(Path.GetExtension(destination)))
        {
            throw new ArgumentException("A plugin export can only be saved as a plain data file (for example .csv, .json or .txt).", nameof(destination));
        }

        await using var session = await _plugins.OpenSessionAsync(pluginId, PluginExtensionTypes.MetadataExporter, [PluginPermissions.ReadItems, PluginPermissions.WriteExport],
            cancellationToken).ConfigureAwait(false);
        var directory = Path.GetDirectoryName(destination)!;
        var temp = Path.Combine(directory, "." + Path.GetFileName(destination) + "." + Guid.NewGuid().ToString("N")[..8] + ".partial");
        long done = 0, chars = 0;
        try
        {
            var total = await _catalog.CountItemsAsync(scope, cancellationToken).ConfigureAwait(false);
            await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
            await using (var writer = new StreamWriter(file, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            {
                var head = await session.ExportBeginAsync(new ExportInfo(total, _clock.UtcNow, session.CanReadTags), cancellationToken).ConfigureAwait(false);
                await writer.WriteAsync(head.AsMemory(), cancellationToken).ConfigureAwait(false);
                chars += head.Length;
                Guid? after = null;
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var page = await _catalog.ReadItemsAsync(scope, after, PageSize, session.CanReadTags, cancellationToken).ConfigureAwait(false);
                    if (page.Count == 0)
                    {
                        break;
                    }

                    var text = await session.ExportItemsAsync(page, cancellationToken).ConfigureAwait(false);
                    await writer.WriteAsync(text.AsMemory(), cancellationToken).ConfigureAwait(false);
                    chars += text.Length;
                    done += page.Count;
                    after = page[^1].Id;
                    progress?.Report((done, total));
                    if (page.Count < PageSize)
                    {
                        break;
                    }
                }

                var tail = await session.ExportEndAsync(cancellationToken).ConfigureAwait(false);
                await writer.WriteAsync(tail.AsMemory(), cancellationToken).ConfigureAwait(false);
                chars += tail.Length;
                await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
                file.Flush(flushToDisk: true);
            }

            var bytes = new FileInfo(temp).Length;
            // CHECK2-002: plugin output is third-party content; mark it like a download so Windows warns before anything acts on it.
            // RA-07: a failure to mark it is a failed export (the unmarked temporary file is deleted below), never silently ignored.
            if (!ZoneIdentifier.Write(temp, ZoneIdentifier.Internet))
            {
                throw new IOException("The export could not be marked as downloaded content (Mark of the Web), so it was not saved. Choose a folder on an NTFS drive.");
            }

            File.Move(temp, destination, overwrite: true); // the user confirmed the destination in the save picker
            _logger.LogInformation("Plugin export finished: {Items} item(s), {Bytes} byte(s)", done, bytes);
            return new PluginExportResult(done, chars, bytes);
        }
        catch
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("The partial export file could not be deleted: {Type}", ex.GetType().Name);
            }

            throw;
        }
    }
}
