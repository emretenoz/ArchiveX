using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Preview;
using ArchiveX.Application.Security;
using ArchiveX.Domain.Library;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Preview;

/// <summary>
/// Single entry point for previews: resolves a readable copy, detects the content type from its bytes, selects the
/// first provider that declares the format, and falls back to "details only" when none does. Managed and referenced
/// items go through exactly the same path.
/// </summary>
public sealed class PreviewService : IPreviewService
{
    private readonly IPreviewSourceResolver _resolver;
    private readonly IFileTypeDetector _detector;
    private readonly IPreviewProvider[] _providers;
    private readonly IItemMetadataStore _metadata;
    private readonly TemporaryCopies _copies;
    private readonly IClock _clock;
    private readonly PreviewLimits _limits;
    private readonly ILogger<PreviewService> _logger;

    public PreviewService(
        IPreviewSourceResolver resolver,
        IFileTypeDetector detector,
        IEnumerable<IPreviewProvider> providers,
        IItemMetadataStore metadata,
        TemporaryCopies copies,
        IClock clock,
        PreviewLimits limits,
        ILogger<PreviewService> logger)
    {
        ArgumentNullException.ThrowIfNull(providers);
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _detector = detector ?? throw new ArgumentNullException(nameof(detector));
        _providers = providers.ToArray();
        _metadata = metadata ?? throw new ArgumentNullException(nameof(metadata));
        _copies = copies ?? throw new ArgumentNullException(nameof(copies));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _limits = limits ?? throw new ArgumentNullException(nameof(limits));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public IPreviewProvider? ProviderFor(FileTypeInfo type) => _providers.FirstOrDefault(p => p.CanHandle(type));

    public async Task<ItemPreviewInfo> DescribeAsync(Guid itemId, CancellationToken cancellationToken = default)
    {
        var resolution = await _resolver.ResolveAsync(itemId, cancellationToken).ConfigureAwait(false);
        var recorded = resolution.Item is null ? null : await _metadata.GetMediaFactsAsync(itemId, cancellationToken).ConfigureAwait(false);
        if (resolution is not { Status: SourceStatus.Available, Source: { } source })
        {
            return new ItemPreviewInfo { Resolution = resolution, RecordedFacts = recorded };
        }

        FileTypeInfo type;
        try
        {
            type = await _detector.DetectAsync(source.Path, source.Extension, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (SafeFile.IsIo(ex))
        {
            return new ItemPreviewInfo { Resolution = resolution, RecordedFacts = recorded, FactsFailure = PreviewFailure.Unreadable };
        }

        var provider = ProviderFor(type);
        if (provider is null || !provider.Capabilities.HasFlag(PreviewCapabilities.Facts))
        {
            return new ItemPreviewInfo { Resolution = resolution, Type = type, Capability = provider?.Kind ?? PreviewKind.None, RecordedFacts = recorded };
        }

        try
        {
            var facts = await Guard.RunAsync(ct => provider.ExtractFactsAsync(source, type, ct), _limits.OperationTimeout, cancellationToken).ConfigureAwait(false);
            if (!facts.IsEmpty && (recorded is null || recorded.ContentIdentity != source.ContentIdentity || recorded.Facts != facts))
            {
                await RecordAsync(itemId, facts, source.ContentIdentity, cancellationToken).ConfigureAwait(false);
                recorded = new RecordedMediaFacts(facts, source.ContentIdentity, _clock.UtcNow);
            }

            return new ItemPreviewInfo { Resolution = resolution, Type = type, Capability = provider.Kind, CurrentFacts = facts, RecordedFacts = recorded };
        }
        catch (PreviewException ex)
        {
            _logger.LogInformation("Facts not read ({Reason}) for item {ItemId}", ex.Reason, itemId);
            return new ItemPreviewInfo { Resolution = resolution, Type = type, Capability = provider.Kind, RecordedFacts = recorded, FactsFailure = ex.Reason };
        }
    }

    public async Task<PreviewOpenResult> OpenAsync(Guid itemId, PreviewOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var resolution = await _resolver.ResolveAsync(itemId, cancellationToken).ConfigureAwait(false);
        var source = resolution.Source;
        if (resolution.Status == SourceStatus.OnlineOnly && !options.AllowOnlineOnlyDownload)
        {
            return new PreviewOpenResult(PreviewOpenStatus.NeedsDownloadConsent, null) { SourceStatus = resolution.Status, Source = source };
        }

        if (source is null || resolution.Status is not (SourceStatus.Available or SourceStatus.OnlineOnly))
        {
            return new PreviewOpenResult(PreviewOpenStatus.SourceUnavailable, null) { SourceStatus = resolution.Status };
        }

        FileTypeInfo type;
        try
        {
            type = await _detector.DetectAsync(source.Path, source.Extension, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (SafeFile.IsIo(ex))
        {
            return new PreviewOpenResult(PreviewOpenStatus.Failed, null)
            {
                SourceStatus = SourceStatus.Inaccessible,
                Failure = PreviewFailure.Unreadable,
                Source = source,
                Message = ex.Message,
            };
        }

        var provider = ProviderFor(type);
        if (provider is null)
        {
            return new PreviewOpenResult(PreviewOpenStatus.NotSupported, null) { SourceStatus = resolution.Status, Type = type, Source = source };
        }

        try
        {
            var session = await provider.OpenAsync(source, type, options, cancellationToken).ConfigureAwait(false);
            _logger.LogDebug("Preview opened with {Provider} for item {ItemId}", provider.Name, itemId);
            return new PreviewOpenResult(PreviewOpenStatus.Opened, session) { SourceStatus = resolution.Status, Type = type, Source = source };
        }
        catch (PreviewException ex)
        {
            // Never log the password; the message of a password failure does not contain it.
            _logger.LogInformation("Preview failed ({Reason}) with {Provider} for item {ItemId}", ex.Reason, provider.Name, itemId);
            return new PreviewOpenResult(PreviewOpenStatus.Failed, null)
            {
                SourceStatus = resolution.Status,
                Failure = ex.Reason,
                Type = type,
                Source = source,
                Message = ex.Message,
            };
        }
    }

    public async Task<string> PrepareExternalOpenAsync(Guid itemId, CancellationToken cancellationToken = default)
    {
        var resolution = await _resolver.ResolveAsync(itemId, cancellationToken).ConfigureAwait(false);
        if (resolution is not { Status: SourceStatus.Available, Source: { } source })
        {
            throw new PreviewException(PreviewFailure.Unreadable, "No copy of this item can be read right now.");
        }

        // Decided now, on the copy that will really be launched (Phase 9): the path's own extension, the item's name and
        // the bytes. A referenced file renamed in place (report.txt -> report.bat, same size and time) keeps its item and
        // name, so a check made earlier from the item alone is not enough.
        var launchName = source.Kind == StorageKind.Referenced ? source.Path : TemporaryCopies.SafeFileName(source.DisplayName);
        var refused = LaunchPolicy.WhyRefused(source.Kind == StorageKind.Referenced ? source.Path : Path.Combine(_copies.Root, launchName), source.DisplayName);
        if (refused is null)
        {
            FileTypeInfo type;
            try
            {
                type = await _detector.DetectAsync(source.Path, source.Extension, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (SafeFile.IsIo(ex))
            {
                throw SafeFile.Unreadable(ex);
            }

            if (type.Category == ContentCategory.Executable)
            {
                refused = "The file contains a program. ArchiveX does not start programs or scripts.";
            }
        }

        if (refused is not null)
        {
            _logger.LogWarning("Open with the default app refused for item {ItemId}: {Reason}", itemId, refused);
            throw new PreviewException(PreviewFailure.NotSupported, refused);
        }

        if (source.Kind == StorageKind.Referenced)
        {
            return source.Path; // the user's own file, opened where it is
        }

        // A vault blob is never handed to another program: give it a read-only temporary copy, marked with the original's
        // Mark-of-the-Web zone when one was recorded, so SmartScreen and Protected View treat it like the original.
        var zone = await _metadata.GetOriginZoneAsync(itemId, cancellationToken).ConfigureAwait(false);
        return await _copies.CreateAsync(source, cancellationToken, zone).ConfigureAwait(false);
    }

    private async Task RecordAsync(Guid itemId, MediaFacts facts, string identity, CancellationToken cancellationToken)
    {
        try
        {
            await _metadata.RecordMediaFactsAsync(itemId, facts, identity, _clock.UtcNow, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Data.Common.DbException)
        {
            // Recording is a convenience for offline viewing; failure must not break the details pane.
            _logger.LogWarning(ex, "Media facts could not be recorded for item {ItemId}", itemId);
        }
    }
}
