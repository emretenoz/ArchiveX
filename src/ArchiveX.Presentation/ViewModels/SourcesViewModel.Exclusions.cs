using System.Data.Common;
using System.Globalization;
using ArchiveX.App.Services;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Security;
using ArchiveX.Application.Sources;
using ArchiveX.Domain.Library;

namespace ArchiveX.App.ViewModels;

/// <summary>What is at an excluded folder's path now.</summary>
public enum ExclusionFolderState
{
    Ok,

    /// <summary>Nothing is there (renamed, moved or deleted). A renamed folder stays excluded.</summary>
    Missing,

    /// <summary>Another folder is there than the one that was excluded; it is not scanned until the user confirms or removes it.</summary>
    Changed,
}

/// <summary>One excluded folder as the dialog shows it. <see cref="FileId"/> null asks the save to take the folder now at the path.</summary>
public sealed record ExclusionEntry(string RelativePath, string? FileId, ExclusionFolderState State);

/// <summary>What the exclusions dialog starts from.</summary>
public sealed record ExclusionEditor(Guid SourceId, string Name, string Root, SystemExclusions Defaults, IReadOnlyList<ExclusionEntry> Folders);

/// <summary>ADR-171: the folders a referenced folder leaves out.</summary>
public sealed partial class SourcesViewModel
{
    /// <summary>
    /// What to ask before adding <paramref name="path"/>: null unless it contains ArchiveX's own folders or folders that are left out
    /// by default.
    /// </summary>
    public async Task<ExclusionEditor?> ReviewNewFolderAsync(string path)
    {
        var needed = await Task.Run(() => _protection.OwnedRoots(null).Any(r => PathPolicy.IsWithin(path, r, allowEqual: false))
            || ExclusionPlan.SystemTargets(path, _protection.System).Count > 0);
        return needed ? new ExclusionEditor(Guid.Empty, Path.GetFileName(Path.TrimEndingDirectorySeparator(path)) is { Length: > 0 } name ? name : path,
            path, SystemExclusions.All, []) : null;
    }

    public async Task<ExclusionEditor?> LoadExclusionsAsync()


    {
        if (Selected is not { } s)
        {
            return null;
        }

        try
        {
            IsBusy = true;
            var settings = await _sources.GetExclusionSettingsAsync(s.Id);
            var folders = await Task.Run(() => settings.Folders.Select(f => Describe(s.RawRoot, f)).ToList());
            return new ExclusionEditor(s.Id, s.Name, s.RawRoot, settings.Defaults, folders);
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or IOException or CatalogException)
        {
            Show(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
            return null;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>The path below the registered folder, or null (with a message) when the folder is not below it.</summary>
    public string? RelativeToRoot(string root, string picked)
    {
        var relative = Path.GetRelativePath(root, picked);
        if (relative is "." || relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
        {
            Show(NoticeSeverity.Warning, _l.Format("Exclusions_Outside", picked, root));
            return null;
        }

        return relative;
    }

    /// <summary>How many items saving would move to and from Trash (nothing changes).</summary>
    public async Task<ExclusionChange?> PreviewExclusionsAsync(Guid sourceId, ExclusionSettings settings)
    {
        try
        {
            IsBusy = true;
            return await _sources.PreviewExclusionSettingsAsync(sourceId, settings);
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or IOException or CatalogException or ArgumentException)
        {
            Show(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
            return null;
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task SaveExclusionsAsync(Guid sourceId, ExclusionSettings settings)
    {
        ExclusionChange change;
        try
        {
            IsBusy = true;
            change = await _sources.SetExclusionSettingsAsync(sourceId, settings);
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or IOException or CatalogException or ArgumentException)
        {
            Show(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
            return;
        }
        finally
        {
            IsBusy = false;
        }

        // The scan brings the catalog up to date with what is included now; its result replaces the message. While another folder is
        // being watched by this page, the job is only queued. A scan of this folder that already runs starts over by itself.
        if (IsScanning)
        {
            await _scheduler.EnqueueAsync(JobRequests.Scan(sourceId, Sources.FirstOrDefault(s => s.Id == sourceId)?.Name ?? string.Empty));
        }

        await ScanAsync(sourceId);
        var culture = CultureInfo.CurrentCulture;
        Show(NoticeSeverity.Success, _l.Format("Exclusions_Saved", change.ToTrash.ToString("N0", culture), change.Restored.ToString("N0", culture)));
    }

    private static ExclusionEntry Describe(string root, ExcludedFolder folder)
    {
        var path = Path.Combine(root, folder.RelativePath);
        var state = !Directory.Exists(path) ? ExclusionFolderState.Missing
            : folder.FileId is { } saved && SafeFileSystem.TryGetFileIdentity(path) is { } now && !string.Equals(now.FileId, saved, StringComparison.OrdinalIgnoreCase)
                ? ExclusionFolderState.Changed
                : ExclusionFolderState.Ok;
        return new ExclusionEntry(folder.RelativePath, folder.FileId, state);
    }
}
