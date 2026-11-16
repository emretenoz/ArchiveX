namespace ArchiveX.Domain.Library;

/// <summary>
/// Which kinds of physical copies a logical item currently has.
/// An item may have a managed copy, a referenced original, or both.
/// </summary>
[Flags]
public enum StoragePresence
{
    None = 0,
    Managed = 1,
    Referenced = 2,
    Both = Managed | Referenced,
}
