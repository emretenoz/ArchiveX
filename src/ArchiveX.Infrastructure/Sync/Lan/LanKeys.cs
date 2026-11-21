using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Security;
using ArchiveX.Application.Sync;

namespace ArchiveX.Infrastructure.Sync.Lan;

/// <summary>
/// This device's LAN key (ADR-125): an ECDSA P-256 key pair with a self-signed certificate, used only to authenticate this device to
/// paired devices inside TLS. The certificate is never trusted through a CA and never installed in a Windows certificate store; peers
/// pin the SHA-256 of its public key (SubjectPublicKeyInfo). Stored as a DPAPI-protected PKCS#12 blob in <c>device\lan-key.bin</c>.
/// </summary>
internal sealed class LanKeyStore
{
    public const string FileName = "lan-key.bin";

    private readonly IAppPaths _paths;
    private readonly IClock _clock;
    private readonly Lock _gate = new();
    private X509Certificate2? _certificate;

    public LanKeyStore(IAppPaths paths, IClock clock)
    {
        _paths = paths;
        _clock = clock;
    }

    /// <summary>The certificate with its private key (created on first use).</summary>
    public X509Certificate2 Certificate
    {
        get
        {
            lock (_gate)
            {
                return _certificate ??= LoadOrCreate();
            }
        }
    }

    public string Pin => PinOf(Certificate);

    /// <summary>Hex SHA-256 of the certificate's SubjectPublicKeyInfo (the pinned key fingerprint).</summary>
    public static string PinOf(X509Certificate2 certificate) =>
        Convert.ToHexStringLower(SHA256.HashData(certificate.PublicKey.ExportSubjectPublicKeyInfo()));

    public void Renew()
    {
        lock (_gate)
        {
            _certificate?.Dispose();
            _certificate = null;
            using var folder = OwnedDirectory.Open(_paths.Root, DeviceIdentityStore.FolderName);
            folder.DeleteFile(FileName);
        }
    }

    /// <summary>Forgets the in-memory key (after an identity reset deleted the file).</summary>
    public void Forget()
    {
        lock (_gate)
        {
            _certificate?.Dispose();
            _certificate = null;
        }
    }

    private X509Certificate2 LoadOrCreate()
    {
        using var folder = OwnedDirectory.Open(_paths.Root, DeviceIdentityStore.FolderName);
        if (folder.FileExists(FileName))
        {
            var blob = File.ReadAllBytes(folder.PathOf(FileName));
            if (Dpapi.TryUnprotect(blob) is { } pfx)
            {
                try
                {
                    return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.UserKeySet);
                }
                catch (CryptographicException)
                {
                    // damaged: replaced below (pairings made with the old key no longer match and must be renewed)
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(pfx);
                }
            }

            folder.DeleteFile(FileName);
        }

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=ArchiveX device", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid("1.3.6.1.5.5.7.3.1"), new Oid("1.3.6.1.5.5.7.3.2")], false)); // server and client authentication
        var now = _clock.UtcNow;
        using var created = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(10));
        var bytes = created.Export(X509ContentType.Pkcs12);
        try
        {
            var temporary = "lan-key." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            using (var stream = folder.CreateNew(temporary))
            {
                stream.Write(Dpapi.Protect(bytes));
                stream.Flush(flushToDisk: true);
            }

            folder.MoveFile(temporary, folder, FileName, replace: true);

            // Loaded from PKCS#12 so the private key lives in a key container Windows TLS (SChannel) can use.
            return X509CertificateLoader.LoadPkcs12(bytes, null, X509KeyStorageFlags.UserKeySet);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }
}

/// <summary>Paired devices (pinned keys) in <c>device\pairings.json</c>, DPAPI-protected (tampering makes the file unreadable).</summary>
internal sealed class PairingStore
{
    public const string FileName = "pairings.json";
    public const int MaxPairings = 100;

    private readonly IAppPaths _paths;
    private readonly Lock _gate = new();
    private List<PairedDevice>? _cache;

    public PairingStore(IAppPaths paths) => _paths = paths;

    public IReadOnlyList<PairedDevice> All
    {
        get
        {
            lock (_gate)
            {
                return (_cache ??= Load()).ToList();
            }
        }
    }

    public PairedDevice? ByPin(string pin) => All.FirstOrDefault(p => string.Equals(p.KeyPin, pin, StringComparison.Ordinal));

    public void Add(PairedDevice device)
    {
        lock (_gate)
        {
            var list = (_cache ??= Load()).Where(p => p.DeviceId != device.DeviceId && !string.Equals(p.KeyPin, device.KeyPin, StringComparison.Ordinal)).ToList();
            if (list.Count >= MaxPairings)
            {
                throw new InvalidOperationException($"At most {MaxPairings} devices can be paired.");
            }

            list.Add(device);
            Save(list);
            _cache = list;
        }
    }

    public bool Remove(Guid deviceId)
    {
        lock (_gate)
        {
            var list = _cache ??= Load();
            var kept = list.Where(p => p.DeviceId != deviceId).ToList();
            if (kept.Count == list.Count)
            {
                return false;
            }

            Save(kept);
            _cache = kept;
            return true;
        }
    }

    public void Forget()
    {
        lock (_gate)
        {
            _cache = null;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            Save([]);
            _cache = [];
        }
    }

    private sealed record Entry(string DeviceId, string Label, string Pin, long PairedUtc);

    private List<PairedDevice> Load()
    {
        using var folder = OwnedDirectory.Open(_paths.Root, DeviceIdentityStore.FolderName);
        if (!folder.FileExists(FileName))
        {
            return [];
        }

        var data = Dpapi.TryUnprotect(File.ReadAllBytes(folder.PathOf(FileName)));
        if (data is null)
        {
            return []; // another user/computer or tampered: trust nothing
        }

        try
        {
            var entries = JsonSerializer.Deserialize<List<Entry>>(data) ?? [];
            return entries.Where(e => Guid.TryParseExact(e.DeviceId, "D", out _) && SyncHash.IsSha256Hex(e.Pin))
                .Take(MaxPairings)
                .Select(e => new PairedDevice(Guid.ParseExact(e.DeviceId, "D"), e.Label, e.Pin, DateTimeOffset.FromUnixTimeMilliseconds(e.PairedUtc)))
                .ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private void Save(List<PairedDevice> list)
    {
        using var folder = OwnedDirectory.Open(_paths.Root, DeviceIdentityStore.FolderName);
        var json = JsonSerializer.SerializeToUtf8Bytes(list.Select(p => new Entry(p.DeviceId.ToString("D"), p.Label, p.KeyPin, p.PairedUtc.ToUnixTimeMilliseconds())).ToList());
        var temporary = "pairings." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        using (var stream = folder.CreateNew(temporary))
        {
            stream.Write(Dpapi.Protect(json));
            stream.Flush(flushToDisk: true);
        }

        folder.MoveFile(temporary, folder, FileName, replace: true);
    }
}
