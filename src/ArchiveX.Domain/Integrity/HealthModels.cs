namespace ArchiveX.Domain.Integrity;

/// <summary>Health of one aspect of the library. "Not checked" is never shown as healthy.</summary>
public enum HealthStatus
{
    NotChecked = 0,
    Healthy = 1,
    Warning = 2,
    Error = 3,

    /// <summary>A check ran but could not reach a conclusion (for example the vault drive was disconnected).</summary>
    Unknown = 4,
}

/// <summary>Result of verifying one managed blob. Persisted in <c>ManagedBlobs.verify_status</c>.</summary>
public enum BlobVerificationStatus
{
    NotVerified = 0,
    Verified = 1,
    Missing = 2,

    /// <summary>The file exists but could not be opened (locked, permission denied, device error).</summary>
    Inaccessible = 3,

    /// <summary>The content no longer matches its SHA-256 address.</summary>
    HashMismatch = 4,

    /// <summary>The file length differs from the recorded size (corruption or truncation).</summary>
    SizeMismatch = 5,

    /// <summary>The recorded relative path is not the content-addressed path for the hash.</summary>
    PathMismatch = 6,
}

public static class BlobVerificationStatusExtensions
{
    public static bool IsCorrupted(this BlobVerificationStatus status) =>
        status is BlobVerificationStatus.HashMismatch or BlobVerificationStatus.SizeMismatch;

    public static bool IsProblem(this BlobVerificationStatus status) =>
        status is not (BlobVerificationStatus.NotVerified or BlobVerificationStatus.Verified);
}
