namespace ArchiveX.Application.Sync;

/// <summary>Whether the stored device identity can be used (ADR-119).</summary>
public enum DeviceIdentityStatus
{
    /// <summary>The identity was created on this Windows account and its local binding verified.</summary>
    Valid = 0,

    /// <summary>
    /// The identity file exists but its binding (a random secret protected with DPAPI for this Windows user) cannot be read: the
    /// data folder was most likely copied from another computer or user account. Export, import and LAN transfer are blocked until
    /// the user creates a new identity, so two installations never act as one device.
    /// </summary>
    CopiedFromAnotherInstallation = 1,

    /// <summary>The identity file is damaged. A new identity must be created (the catalog is not affected).</summary>
    Damaged = 2,
}

/// <summary>
/// This ArchiveX installation as other devices see it (ADR-119). The id is 128 random bits from the operating system's
/// cryptographic generator: no hardware, serial number, MAC address or account is used, and nothing is sent anywhere.
/// It is distinct from catalog item ids, Phase 15 volume identities and the LAN key pair (whose public key is pinned by
/// paired devices).
/// </summary>
public sealed record DeviceIdentity
{
    public const int MaxLabelLength = 100;

    public required Guid DeviceId { get; init; }

    /// <summary>A name the user can change; shown to other devices during pairing and in exported packages.</summary>
    public required string Label { get; init; }

    public required DateTimeOffset CreatedUtc { get; init; }

    public DeviceIdentityStatus Status { get; init; } = DeviceIdentityStatus.Valid;

    /// <summary>Identities this installation used before a reset (recorded, never presented as its own again).</summary>
    public IReadOnlyList<Guid> PreviousIds { get; init; } = [];

    public bool IsUsable => Status == DeviceIdentityStatus.Valid;

    /// <summary>The first 8 hex digits, for display next to the label ("Office PC · 3f2a9c1d").</summary>
    public string ShortId => DeviceId.ToString("N")[..8];

    public static string NormalizeLabel(string? label)
    {
        var trimmed = (label ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            throw new ArgumentException("A device name is required.", nameof(label));
        }

        if (trimmed.Length > MaxLabelLength)
        {
            trimmed = trimmed[..MaxLabelLength];
        }

        return Domain.Search.UntrustedText.RequireSafeName(trimmed, "device name", nameof(label));
    }
}

/// <summary>Stores the device identity in the data folder (<c>device\identity.json</c>), outside the catalog and its backups.</summary>
public interface IDeviceIdentityStore
{
    /// <summary>Loads the identity, creating one on first use. Never throws for a copied or damaged file: see <see cref="DeviceIdentity.Status"/>.</summary>
    DeviceIdentity GetIdentity();

    /// <summary>Replaces the identity with a new random one (the old id is kept in <see cref="DeviceIdentity.PreviousIds"/>). Pairings and the LAN key are discarded.</summary>
    DeviceIdentity Reset(string? label = null);

    DeviceIdentity SetLabel(string label);

    /// <summary>The next export sequence number of this device (strictly increasing, persisted before it is returned).</summary>
    long NextExportSequence();

    /// <summary>Raised after a reset (pairings and keys are gone).</summary>
    event EventHandler? IdentityReset;
}
