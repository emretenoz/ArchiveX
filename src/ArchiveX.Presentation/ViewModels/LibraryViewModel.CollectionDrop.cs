using System.Globalization;
using ArchiveX.App.Services;
using ArchiveX.Domain.Search;
using Microsoft.Extensions.Logging;

namespace ArchiveX.App.ViewModels;

/// <summary>A validated drop of library items onto a manual collection: what will be added and what was left out.</summary>
public sealed record CollectionDropPlan(Guid CollectionId, string CollectionName, IReadOnlyList<Guid> ItemIds, int Skipped);

/// <summary>
/// Phase 11: drag library items onto a manual collection. Only catalog data changes (a collection is a list inside ArchiveX);
/// no file is copied, moved or touched. Every drop is re-validated: the payload must come from this process, the target must
/// still exist and be a manual collection, and only items that still exist and are not in the trash are added.
/// </summary>
public sealed partial class LibraryViewModel
{
    /// <summary>Payload for a drag of <paramref name="rows"/>, or null (with a message) when the drag cannot be started.</summary>
    public string? BeginItemDrag(IReadOnlyList<ItemRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var payload = ItemDragPayload.Create(rows.Select(r => r.Id).ToArray());
        if (payload is null && rows.Count > ItemDragPayload.MaxItems)
        {
            ShowMessage(NoticeSeverity.Warning, _l.Format("CollectionDrop_TooMany", ItemDragPayload.MaxItems.ToString("N0", CultureInfo.CurrentCulture)));
        }

        return payload;
    }

    /// <summary>Checks a drop and returns what it would do; null (with a message) when nothing can be added.</summary>
    public async Task<CollectionDropPlan?> PlanCollectionDropAsync(Guid collectionId, string? payload)
    {
        if (ItemDragPayload.TryParse(payload) is not { } ids)
        {
            ShowMessage(NoticeSeverity.Warning, _l.GetString("CollectionDrop_NotItems"));
            return null;
        }

        try
        {
            var collection = await _collections.GetAsync(collectionId);
            if (collection is null)
            {
                ShowMessage(NoticeSeverity.Warning, _l.GetString("CollectionDrop_TargetGone"));
                return null;
            }

            if (collection.IsSmart)
            {
                // Smart collections list what matches their filter; items cannot be added by hand.
                ShowMessage(NoticeSeverity.Warning, _l.Format("CollectionDrop_Smart", UntrustedText.ForDisplay(collection.Name)));
                return null;
            }

            var valid = new List<Guid>(ids.Count);
            foreach (var id in ids)
            {
                if (await _catalog.GetItemAsync(id) is { IsTrashed: false })
                {
                    valid.Add(id);
                }
            }

            if (valid.Count == 0)
            {
                ShowMessage(NoticeSeverity.Warning, _l.GetString("CollectionDrop_NothingLeft"));
                return null;
            }

            return new CollectionDropPlan(collection.Id, UntrustedText.ForDisplay(collection.Name), valid, ids.Count - valid.Count);
        }
        catch (Exception ex) when (ErrorText.IsOperational(ex))
        {
            _logger.LogWarning(ex, "A drop onto a collection could not be checked");
            ShowMessage(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
            return null;
        }
    }

    /// <summary>Confirmation for a drop of more than one item (the batch rule, ADR-085); null for a single item.</summary>
    public BatchConfirmation? DescribeCollectionDrop(CollectionDropPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.ItemIds.Count <= 1)
        {
            return null;
        }

        var text = _l.GetString("Batch_CollectionText");
        if (plan.Skipped > 0)
        {
            text += Environment.NewLine + Environment.NewLine + _l.Format("CollectionDrop_SkippedNote", plan.Skipped.ToString("N0", CultureInfo.CurrentCulture));
        }

        return new BatchConfirmation(_l.Format("Batch_CollectionTitle", plan.ItemIds.Count.ToString("N0", CultureInfo.CurrentCulture), plan.CollectionName),
            text, _l.GetString("Batch_CollectionPrimary"), true);
    }

    /// <summary>Adds the planned items through the collection service and reports added / already there / skipped.</summary>
    public async Task<int> DropOnCollectionAsync(CollectionDropPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        try
        {
            var added = await _collections.AddItemsAsync(plan.CollectionId, plan.ItemIds);
            var already = plan.ItemIds.Count - added;
            var message = _l.Format("Library_AddedToCollection", added, plan.CollectionName, already);
            if (plan.Skipped > 0)
            {
                message += " " + _l.Format("CollectionDrop_SkippedNote", plan.Skipped.ToString("N0", CultureInfo.CurrentCulture));
            }

            ShowMessage(plan.Skipped > 0 ? NoticeSeverity.Warning : NoticeSeverity.Success, message);
            await AfterOrganizationChangeAsync([.. plan.ItemIds]);
            return added;
        }
        catch (Exception ex) when (ErrorText.IsOperational(ex))
        {
            _logger.LogWarning(ex, "Adding dropped items to a collection failed");
            ShowMessage(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
            return 0;
        }
    }
}
