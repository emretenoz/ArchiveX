using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Security;
using ArchiveX.Application.Sync;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Infrastructure.Sync;

/// <summary>
/// <c>&lt;data root&gt;\device\identity.json</c> (ADR-119): a random 128-bit device id, a user-editable label, the export sequence and
/// a <i>binding</i> — 32 random bytes protected with DPAPI for the current Windows user, plus their hash with the id. The file holds
/// no secret in clear text. On another computer or account the binding cannot be unprotected: the identity is then reported as copied
/// and nothing is exported, imported or paired until the user creates a new identity. The device folder is not part of catalog
/// backups, so restoring a backup never brings back an old identity or a revoked pairing.
/// </summary>
public sealed class DeviceIdentityStore : IDeviceIdentityStore
{
    public const string FolderName = "device";
    public const string FileName = "identity.json";

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private readonly IAppPaths _paths;
    private readonly IClock _clock;
    private readonly ILogger<DeviceIdentityStore> _logger;
    private readonly Lock _gate = new();
    private DeviceIdentity? _cached;

    public DeviceIdentityStore(IAppPaths paths, IClock clock, ILogger<DeviceIdentityStore> logger)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public event EventHandler? IdentityReset;

    /// <summary>Files of the device folder that belong to the identity and are discarded with it.</summary>
    internal static readonly string[] DependentFiles = ["lan-key.bin", "pairings.json"];

    public DeviceIdentity GetIdentity()
    {
        lock (_gate)
        {
            if (_cached is not null)
            {
                return _cached;
            }

            using var folder = OwnedDirectory.Open(_paths.Root, FolderName);
            if (!folder.FileExists(FileName))
            {
                _cached = Create(folder, DefaultLabel(), [], 0);
                _logger.LogInformation("Created device identity {Short}", _cached.ShortId);
                return _cached;
            }

            _cached = Load(folder.PathOf(FileName));
            if (!_cached.IsUsable)
            {
                _logger.LogWarning("The device identity cannot be used ({Status}); export, import and LAN transfer stay blocked until a new identity is created", _cached.Status);
            }

            return _cached;
        }
    }

    public DeviceIdentity Reset(string? label = null)
    {
        DeviceIdentity identity;
        lock (_gate)
        {
            using var folder = OwnedDirectory.Open(_paths.Root, FolderName);
            var previous = new List<Guid>();
            long sequence = 0;
            if (folder.FileExists(FileName) && TryRead(folder.PathOf(FileName)) is { } old)
            {
                previous.AddRange((old.PreviousIds ?? []).Select(p => Guid.TryParseExact(p, "D", out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty));
                if (Guid.TryParseExact(old.DeviceId, "D", out var oldId))
                {
                    previous.Add(oldId);
                }

                sequence = old.ExportSequence;
            }

            foreach (var file in DependentFiles)
            {
                folder.DeleteFile(file);
            }

            identity = Create(folder, label is null ? _cached?.Label ?? DefaultLabel() : DeviceIdentity.NormalizeLabel(label), previous, sequence);
            _cached = identity;
        }

        _logger.LogInformation("Device identity replaced by {Short}; pairings and the LAN key were discarded", identity.ShortId);
        IdentityReset?.Invoke(this, EventArgs.Empty);
        return identity;
    }

    public DeviceIdentity SetLabel(string label)
    {
        var normalized = DeviceIdentity.NormalizeLabel(label);
        lock (_gate)
        {
            var current = GetIdentity();
            if (!current.IsUsable)
            {
                throw new InvalidOperationException("Create a new device identity first.");
            }

            Update(file => file.Label = normalized);
            _cached = current with { Label = normalized };
            return _cached;
        }
    }

    public long NextExportSequence()
    {
        lock (_gate)
        {
            if (!GetIdentity().IsUsable)
            {
                throw new InvalidOperationException("Create a new device identity first.");
            }

            long next = 0;
            Update(file => next = ++file.ExportSequence);
            return next;
        }
    }

    private void Update(Action<IdentityFile> change)
    {
        using var folder = OwnedDirectory.Open(_paths.Root, FolderName);
        var file = TryRead(folder.PathOf(FileName)) ?? throw new InvalidOperationException("The device identity file could not be read.");
        change(file);
        Write(folder, file);
    }

    private DeviceIdentity Create(OwnedDirectory folder, string label, List<Guid> previous, long sequence)
    {
        var id = new Guid(RandomNumberGenerator.GetBytes(16));
        var secret = RandomNumberGenerator.GetBytes(32);
        var file = new IdentityFile
        {
            Version = 1,
            DeviceId = id.ToString("D"),
            Label = label,
            CreatedUtc = _clock.UtcNow.ToUnixTimeMilliseconds(),
            Binding = Convert.ToBase64String(Dpapi.Protect(secret)),
            BindingCheck = Check(secret, id),
            ExportSequence = sequence,
            PreviousIds = previous.Count == 0 ? null : previous.Select(p => p.ToString("D")).Distinct().ToList(),
        };
        CryptographicOperations.ZeroMemory(secret);
        Write(folder, file);
        return ToIdentity(file, DeviceIdentityStatus.Valid);
    }

    private static string Check(byte[] secret, Guid id)
    {
        var data = new byte[secret.Length + 16];
        secret.CopyTo(data, 0);
        id.ToByteArray().CopyTo(data, secret.Length);
        return Convert.ToHexStringLower(SHA256.HashData(data));
    }

    private static DeviceIdentity Load(string path)
    {
        var file = TryRead(path);
        if (file is null || !Guid.TryParseExact(file.DeviceId, "D", out var id) || file.Binding is null || file.BindingCheck is null)
        {
            return Damaged(file);
        }

        byte[] blob;
        try
        {
            blob = Convert.FromBase64String(file.Binding);
        }
        catch (FormatException)
        {
            return Damaged(file);
        }

        var secret = Dpapi.TryUnprotect(blob);
        if (secret is null)
        {
            return ToIdentity(file, DeviceIdentityStatus.CopiedFromAnotherInstallation);
        }

        var ok = string.Equals(Check(secret, id), file.BindingCheck, StringComparison.Ordinal);
        CryptographicOperations.ZeroMemory(secret);
        return ToIdentity(file, ok ? DeviceIdentityStatus.Valid : DeviceIdentityStatus.Damaged);
    }

    private static DeviceIdentity Damaged(IdentityFile? file) => new()
    {
        DeviceId = Guid.TryParseExact(file?.DeviceId, "D", out var id) ? id : Guid.Empty,
        Label = SafeLabel(file?.Label),
        CreatedUtc = DateTimeOffset.FromUnixTimeMilliseconds(Math.Clamp(file?.CreatedUtc ?? 0, 0, 253_402_300_799_999)),
        Status = DeviceIdentityStatus.Damaged,
    };

    private static DeviceIdentity ToIdentity(IdentityFile file, DeviceIdentityStatus status) => new()
    {
        DeviceId = Guid.ParseExact(file.DeviceId!, "D"),
        Label = SafeLabel(file.Label),
        CreatedUtc = DateTimeOffset.FromUnixTimeMilliseconds(Math.Clamp(file.CreatedUtc, 0, 253_402_300_799_999)),
        Status = status,
        PreviousIds = (file.PreviousIds ?? []).Select(p => Guid.TryParseExact(p, "D", out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).ToList(),
    };

    private static string SafeLabel(string? label)
    {
        try
        {
            return DeviceIdentity.NormalizeLabel(label);
        }
        catch (ArgumentException)
        {
            return "ArchiveX";
        }
    }

    private static string DefaultLabel() => SafeLabel(Environment.MachineName);

    private static IdentityFile? TryRead(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > 64 * 1024)
            {
                return null;
            }

            return JsonSerializer.Deserialize<IdentityFile>(File.ReadAllBytes(path), Json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static void Write(OwnedDirectory folder, IdentityFile file)
    {
        var temporary = "identity." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        using (var stream = folder.CreateNew(temporary))
        {
            JsonSerializer.Serialize(stream, file, Json);
            stream.Flush(flushToDisk: true);
        }

        folder.MoveFile(temporary, folder, FileName, replace: true);
    }

    private sealed class IdentityFile
    {
        public int Version { get; set; }

        public string? DeviceId { get; set; }

        public string? Label { get; set; }

        public long CreatedUtc { get; set; }

        public string? Binding { get; set; }

        public string? BindingCheck { get; set; }

        public long ExportSequence { get; set; }

        public List<string>? PreviousIds { get; set; }
    }
}
