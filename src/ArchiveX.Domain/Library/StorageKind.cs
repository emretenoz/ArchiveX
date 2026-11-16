namespace ArchiveX.Domain.Library;

/// <summary>
/// Where the bytes of a logical library item physically live.
/// A storage kind is never converted silently into another kind.
/// </summary>
public enum StorageKind
{
    /// <summary>Bytes were copied into the ArchiveX-controlled blob store.</summary>
    Managed = 1,

    /// <summary>Bytes stay at their original location; ArchiveX only indexes them.</summary>
    Referenced = 2,
}
