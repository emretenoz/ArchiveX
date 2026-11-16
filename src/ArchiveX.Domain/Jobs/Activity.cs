namespace ArchiveX.Domain.Jobs;

/// <summary>Category of an activity record (<c>ActivityLog.category</c>). Values are pinned.</summary>
public enum ActivityCategory
{
    Other = 0,
    Source = 1,
    Scan = 2,
    Import = 3,
    Integrity = 4,
    Database = 5,
    Duplicates = 6,
    Recovery = 7,
    Job = 8,
    Metadata = 9,
    Maintenance = 10,
}

/// <summary>Outcome recorded with an activity (<c>ActivityLog.result</c>). Values are pinned.</summary>
public enum ActivityResult
{
    Info = 0,
    Succeeded = 1,
    Warning = 2,
    Failed = 3,
    Cancelled = 4,
}
