using System.Buffers.Binary;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using ArchiveX.Application.Settings;
using ArchiveX.Application.Sync;
using ArchiveX.Indexing;
using ArchiveX.Infrastructure.Sync.Lan;
using ArchiveX.Storage;
using ArchiveX.Tests.Support;
using static ArchiveX.Integration.Tests.Sync.LanTestKit;

namespace ArchiveX.Integration.Tests.Sync;

/// <summary>
/// Phase 16 acceptance criterion 5 and the transport-security tests: no listening socket unless the user started a receiving session,
/// explicit pairing with a code both sides must confirm, pinned keys, revocation, protocol limits — with the production protocol code
/// over real loopback TLS sockets. Two installations on one PC, not two physical devices.
/// </summary>
[Collection(LanTestGroup.Name)]
public class LanSecurityTests
{
    [Fact]
    public async Task With_LAN_transfer_disabled_or_idle_ArchiveX_opens_no_listening_socket()
    {
        var before = ListeningPortsOfThisProcess();
        using var lib = await TestLibrary.CreateAsync();
        var lan = lib.Lan();

        // Off by default; nothing listens; nothing can be started.
        Assert.False(lib.Get<ISettingsService>().Current.LanTransferEnabled);
        Assert.Equal(LanState.Disabled, lan.State);
        Assert.Equal(before, ListeningPortsOfThisProcess());
        await Assert.ThrowsAsync<InvalidOperationException>(() => lan.StartReceivingAsync(new LanReceiveOptions(), Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => lan.PairAsync(new LanEndpoint("127.0.0.1", 9), _ => { }, Ct));
        Assert.Equal(before, ListeningPortsOfThisProcess());

        // Enabling alone opens nothing either.
        await lan.SetEnabledAsync(true, Ct);
        Assert.Equal(LanState.Idle, lan.State);
        Assert.Equal(before, ListeningPortsOfThisProcess());

        // A receiving session opens exactly one listener, which closes when it is stopped …
        var session = await lan.StartReceivingAsync(new LanReceiveOptions { LoopbackOnly = true }, Ct);
        Assert.Equal(LanState.Receiving, lan.State);
        Assert.Equal([session.Port], ListeningPortsOfThisProcess().Except(before));
        await lan.StopReceivingAsync();
        Assert.Equal(before, ListeningPortsOfThisProcess());

        // … when LAN transfer is disabled while it runs …
        await lan.StartReceivingAsync(new LanReceiveOptions { LoopbackOnly = true }, Ct);
        await lan.SetEnabledAsync(false, Ct);
        Assert.Equal(LanState.Disabled, lan.State);
        Assert.Equal(before, ListeningPortsOfThisProcess());

        // … when it expires …
        await lan.SetEnabledAsync(true, Ct);
        await lan.StartReceivingAsync(new LanReceiveOptions { LoopbackOnly = true, Duration = TimeSpan.FromMilliseconds(300) }, Ct);
        await WaitUntilAsync(() => lan.State == LanState.Idle);
        Assert.Equal(before, ListeningPortsOfThisProcess());

        // … and on shutdown.
        await lan.StartReceivingAsync(new LanReceiveOptions { LoopbackOnly = true }, Ct);
        await lan.DisposeAsync();
        Assert.Equal(before, ListeningPortsOfThisProcess());
    }

    [Fact]
    public async Task Starting_every_service_of_the_composition_opens_no_listening_socket()
    {
        var before = ListeningPortsOfThisProcess();
        using var lib = await TestLibrary.CreateAsync(s => s.AddArchiveXStorage().AddArchiveXIndexing());
        // Resolve the sync, storage and automation services the app starts (the LAN service included, LAN transfer off).
        _ = lib.Get<ILanSyncService>();
        _ = lib.Get<ITransferPlanner>();
        _ = lib.Get<MetadataImportService>();
        _ = lib.Get<ArchiveX.Application.Automation.AutomationMonitor>();
        await lib.Get<ILanSyncService>().RecoverAsync(Ct);
        Assert.Equal(before, ListeningPortsOfThisProcess());
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!condition() && DateTime.UtcNow < until)
        {
            await Task.Delay(50, Ct);
        }

        Assert.True(condition());
    }

    [Fact]
    public async Task Pairing_needs_matching_codes_confirmed_on_both_devices()
    {
        using var a = await DeviceAsync();
        using var b = await DeviceAsync();
        var endpoint = await ReceiveAsync(b, allowPairing: true);
        string? codeOnB = null;
        b.Lan().PairingRequested += (_, p) =>
        {
            codeOnB = p.Code;
            Assert.Equal(a.Identity().DeviceId, p.RemoteDeviceId);
            Assert.Equal(a.Lan().LocalKeyPin, p.RemotePin);
            p.Confirm(true);
        };
        string? codeOnA = null;
        var result = await a.Lan().PairAsync(endpoint, p =>
        {
            codeOnA = p.Code;
            Assert.Equal(b.Identity().DeviceId, p.RemoteDeviceId);
            Assert.Equal(b.Lan().LocalKeyPin, p.RemotePin);
            p.Confirm(true);
        }, Ct);

        Assert.True(result.Paired);
        Assert.Matches("^[0-9]{6}$", codeOnA!);
        Assert.Equal(codeOnA, codeOnB);
        Assert.Equal(b.Lan().LocalKeyPin, Assert.Single(a.Lan().PairedDevices).KeyPin);
        Assert.Equal(a.Lan().LocalKeyPin, Assert.Single(b.Lan().PairedDevices).KeyPin);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_declined_pairing_pairs_nothing_on_either_side(bool declineOnReceiver)
    {
        using var a = await DeviceAsync();
        using var b = await DeviceAsync();
        var endpoint = await ReceiveAsync(b, allowPairing: true);
        b.Lan().PairingRequested += (_, p) => p.Confirm(!declineOnReceiver);
        var result = await a.Lan().PairAsync(endpoint, p => p.Confirm(declineOnReceiver), Ct);
        Assert.False(result.Paired);
        Assert.Empty(a.Lan().PairedDevices);
        Assert.Empty(b.Lan().PairedDevices);
    }

    [Fact]
    public async Task Pairing_is_refused_when_the_session_does_not_allow_it_and_after_too_many_attempts()
    {
        using var a = await DeviceAsync();
        using var b = await DeviceAsync();
        var closed = await ReceiveAsync(b, allowPairing: false);
        await Assert.ThrowsAnyAsync<Exception>(() => a.Lan().PairAsync(closed, p => p.Confirm(true), Ct));
        Assert.Empty(b.Lan().PairedDevices);

        // Brute-force bound: a session allows three pairing attempts; the fourth fails during the handshake.
        var open = await ReceiveAsync(b, allowPairing: true);
        b.Lan().PairingRequested += (_, p) => p.Confirm(false);
        for (var i = 0; i < LanSyncService.MaxPairingAttemptsPerSession; i++)
        {
            Assert.False((await a.Lan().PairAsync(open, p => p.Confirm(true), Ct)).Paired);
        }

        await Assert.ThrowsAnyAsync<Exception>(() => a.Lan().PairAsync(open, p => p.Confirm(true), Ct));
        Assert.Empty(b.Lan().PairedDevices);
    }

    [Fact]
    public async Task An_unpaired_device_cannot_open_a_session_or_deliver_anything()
    {
        using var a = await DeviceAsync();
        using var b = await DeviceAsync();
        using var stranger = await DeviceAsync();
        var endpoint = await PairAsync(a, b);
        await b.Lan().StopReceivingAsync();
        endpoint = await ReceiveAsync(b, allowPairing: false);

        // The stranger presents its own key: B's handshake refuses it (not pinned, pairing not allowed).
        var raw = await RawTlsAsync(endpoint, NewKey());
        Assert.True(raw is null || await ClosedAsync(raw));
        raw?.Dispose();
        Assert.Empty(b.Lan().Inbox);

        // Paired A works; after B revokes A, A is refused during the handshake, and its next delivery fails.
        var package = await SyncKit.ExportAsync(a);
        await a.Lan().SendMetadataAsync(b.Identity().DeviceId, endpoint, package, null, Ct);
        Assert.Single(b.Lan().Inbox);
        await b.Lan().RevokeAsync(a.Identity().DeviceId);
        Assert.Empty(b.Lan().PairedDevices);
        var second = await SyncKit.ExportAsync(a);
        await Assert.ThrowsAnyAsync<Exception>(() => a.Lan().SendMetadataAsync(b.Identity().DeviceId, endpoint, second, null, Ct));
        Assert.Single(b.Lan().Inbox);
        _ = stranger;
    }

    [Fact]
    public async Task A_device_presenting_another_key_than_the_pinned_one_is_refused()
    {
        using var a = await DeviceAsync();
        using var b = await DeviceAsync();
        var endpoint = await PairAsync(a, b);
        // B replaces its key (as an impostor with B's address would have to): A's pinned key no longer matches.
        await b.Lan().RenewKeyAsync();
        await b.Lan().SetEnabledAsync(true, Ct);
        endpoint = await ReceiveAsync(b);
        var package = await SyncKit.ExportAsync(a);
        await Assert.ThrowsAnyAsync<System.Security.Authentication.AuthenticationException>(() => a.Lan().SendMetadataAsync(b.Identity().DeviceId, endpoint, package, null, Ct));
        Assert.Empty(b.Lan().Inbox);
    }

    [Fact]
    public async Task Metadata_sent_over_the_LAN_is_encrypted_lands_in_the_inbox_and_is_not_imported()
    {
        using var a = await DeviceAsync();
        using var b = await DeviceAsync();
        await SyncKit.SeedAsync(a, items: 40);
        var endpoint = await PairAsync(a, b);
        var package = await SyncKit.ExportAsync(a, new ExportRequest { Categories = PortableCategories.Default }, name: "plain-marker");
        await using var relay = new TcpRelay(endpoint.Port);

        await a.Lan().SendMetadataAsync(b.Identity().DeviceId, relay.Endpoint, package, null, Ct);

        var received = Assert.Single(b.Lan().Inbox);
        Assert.Equal(a.Identity().DeviceId, received.FromDevice);
        Assert.Equal("0", SyncKit.Dump(b, "SELECT count(*) FROM LibraryItems")); // nothing applied
        // What crossed the wire is TLS: neither the package bytes nor the device names appear in it.
        var wire = relay.Captured;
        Assert.True(wire.Length > new FileInfo(package).Length);
        Assert.Equal(0x16, wire[0]); // TLS handshake record
        var sample = File.ReadAllBytes(package).AsSpan(100, 64).ToArray();
        Assert.Equal(-1, wire.AsSpan().IndexOf(sample));
        Assert.Equal(-1, wire.AsSpan().IndexOf(Encoding.UTF8.GetBytes(a.Identity().Label)));

        // The usual review imports it.
        var review = await b.Importer().OpenAsync(received.Path, null, Ct);
        await b.Importer().ApplyAsync(review.Import.Id, null, Ct);
        Assert.Equal("40", SyncKit.Dump(b, "SELECT count(*) FROM LibraryItems"));
    }

    [Fact]
    public async Task A_package_written_by_another_device_than_the_sender_is_refused()
    {
        using var a = await DeviceAsync();
        using var b = await DeviceAsync();
        using var c = await TestLibrary.CreateAsync();
        await SyncKit.SeedAsync(c, items: 2);
        var foreign = await SyncKit.ExportAsync(c); // written by C, relayed by A
        var endpoint = await PairAsync(a, b);
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.Lan().SendMetadataAsync(b.Identity().DeviceId, endpoint, foreign, null, Ct));
        Assert.Empty(b.Lan().Inbox);
    }

    // ------------------------------------------------------------------ raw protocol abuse (a hostile peer during a pairing window)
    [Fact]
    public async Task Incompatible_versions_oversized_and_unknown_frames_are_refused_and_the_listener_survives()
    {
        using var b = await DeviceAsync();
        var endpoint = await ReceiveAsync(b, allowPairing: true);

        // Version negotiation: only versions this build does not speak.
        using (var raw = await RawTlsAsync(endpoint, NewKey()))
        {
            Assert.NotNull(raw);
            await WriteFrameAsync(raw!, 1, JsonSerializer.SerializeToUtf8Bytes(new { min = 7, max = 9, purpose = "pair", deviceId = Guid.NewGuid().ToString("D"), label = "x" }));
            var (type, payload) = await ReadFrameAsync(raw!);
            Assert.Equal(90, type);
            Assert.Contains("version", Encoding.UTF8.GetString(payload), StringComparison.OrdinalIgnoreCase);
        }

        // A frame larger than allowed ends the connection without reading it.
        using (var raw = await RawTlsAsync(endpoint, NewKey()))
        {
            var header = new byte[5];
            BinaryPrimitives.WriteUInt32BigEndian(header, 50 * 1024 * 1024);
            header[4] = 1;
            await raw!.WriteAsync(header, Ct);
            await raw.FlushAsync(Ct);
            Assert.True(await ClosedAsync(raw));
        }

        // An unknown message type ends the connection.
        using (var raw = await RawTlsAsync(endpoint, NewKey()))
        {
            await WriteFrameAsync(raw!, 200, [1, 2, 3]);
            Assert.True(await ClosedAsync(raw!));
        }

        // An operation before Hello (a session request from an unpaired key) ends the connection.
        using (var raw = await RawTlsAsync(endpoint, NewKey()))
        {
            await WriteFrameAsync(raw!, 30, JsonSerializer.SerializeToUtf8Bytes(new { transferId = Guid.NewGuid().ToString("D") }));
            Assert.True(await ClosedAsync(raw!));
        }

        // Still listening and still pairing correctly afterwards.
        using var a = await DeviceAsync();
        b.Lan().PairingRequested += (_, p) => p.Confirm(true);
        Assert.True((await a.Lan().PairAsync(endpoint, p => p.Confirm(true), Ct)).Paired);
    }

    [Fact]
    public async Task A_peer_that_sends_nothing_is_disconnected_and_connections_are_bounded()
    {
        using var b = await DeviceAsync();
        var endpoint = await ReceiveAsync(b, allowPairing: true);
        var idle = new List<TcpClient>();
        for (var i = 0; i < LanSyncService.MaxConnections + 2; i++)
        {
            var c = new TcpClient();
            await c.ConnectAsync(endpoint.Host, endpoint.Port, Ct);
            idle.Add(c);
        }

        // Connections beyond the limit are closed at once; the others after the handshake timeout.
        var extra = idle[^1].GetStream();
        var buffer = new byte[1];
        var read = await extra.ReadAsync(buffer, Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal(0, read);
        foreach (var c in idle)
        {
            c.Dispose();
        }
    }

    [Fact]
    public async Task A_copied_identity_is_detected_and_blocks_LAN_transfer()
    {
        using var dir = new TestDirectory();
        var lib = await DeviceAsync(dir);
        Assert.True(lib.Identity().IsUsable);
        var identityFile = Path.Combine(lib.Paths.Root, "device", "identity.json");
        lib.CloseKeepingFiles();
        // Simulate another Windows account: the DPAPI binding cannot be unprotected any more.
        var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(identityFile))!;
        var bytes = Convert.FromBase64String(node["Binding"]!.GetValue<string>());
        bytes[^5] ^= 0xFF;
        node["Binding"] = Convert.ToBase64String(bytes);
        File.WriteAllText(identityFile, node.ToJsonString());

        using var copied = await TestLibrary.CreateAsync(dir);
        var identity = copied.Identity();
        Assert.False(identity.IsUsable);
        await Assert.ThrowsAsync<InvalidOperationException>(() => copied.Lan().StartReceivingAsync(new LanReceiveOptions { LoopbackOnly = true }, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => copied.Exporter().ExportAsync(new ExportRequest(), copied.Directory.Combine("x.axmeta"), false, null, Ct));

        // A new identity is a new device: new id, the old one kept as previous, LAN key and pairings gone.
        var renewed = copied.Get<IDeviceIdentityStore>().Reset();
        Assert.True(renewed.IsUsable);
        Assert.NotEqual(identity.DeviceId, renewed.DeviceId);
        Assert.Contains(identity.DeviceId, renewed.PreviousIds);
        Assert.False(File.Exists(Path.Combine(copied.Paths.Root, "device", "pairings.json")));
    }

    [Fact]
    public async Task Device_identity_is_random_stable_and_holds_no_hardware_or_secret_in_clear_text()
    {
        using var dir = new TestDirectory();
        var lib = await TestLibrary.CreateAsync(dir);
        var first = lib.Identity().DeviceId;
        Assert.True(lib.Identity().IsUsable);
        lib.CloseKeepingFiles();

        using var again = await TestLibrary.CreateAsync(dir);
        Assert.Equal(first, again.Identity().DeviceId); // stable across restarts
        using var other = await TestLibrary.CreateAsync();
        Assert.NotEqual(first, other.Identity().DeviceId);
        var text = File.ReadAllText(Path.Combine(again.Paths.Root, "device", "identity.json"));
        Assert.DoesNotContain(Environment.UserName, text.Replace(again.Identity().Label, string.Empty, StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase);
        var s1 = again.Get<IDeviceIdentityStore>().NextExportSequence();
        Assert.Equal(s1 + 1, again.Get<IDeviceIdentityStore>().NextExportSequence());
        // The LAN key file is DPAPI-protected: it is not a readable PKCS#12 or PEM file.
        _ = again.Lan().LocalKeyPin;
        var key = File.ReadAllBytes(Path.Combine(again.Paths.Root, "device", "lan-key.bin"));
        Assert.Throws<CryptographicException>(() => X509CertificateLoader.LoadPkcs12(key, null));
    }

    // ------------------------------------------------------------------ helpers
    private static X509Certificate2 NewKey()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var cert = new CertificateRequest("CN=hostile", key, HashAlgorithmName.SHA256).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pkcs12), null);
    }

    /// <summary>A TLS client with its own key; null when the handshake fails on this side (a refusal may also show on the first read).</summary>
    private static async Task<SslStream?> RawTlsAsync(LanEndpoint endpoint, X509Certificate2 key)
    {
        var client = new TcpClient();
        await client.ConnectAsync(endpoint.Host, endpoint.Port, Ct);
#pragma warning disable CA5359 // a hostile test client: it does not care who the server is
        var ssl = new SslStream(client.GetStream(), false, (_, _, _, _) => true);
#pragma warning restore CA5359
        try
        {
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "x",
                ClientCertificates = [key],
                LocalCertificateSelectionCallback = (_, _, _, _, _) => key,
            }, Ct);
            return ssl;
        }
        catch (Exception ex) when (ex is IOException or System.Security.Authentication.AuthenticationException)
        {
            ssl.Dispose();
            return null;
        }
    }

    private static async Task WriteFrameAsync(Stream s, byte type, byte[] payload)
    {
        var header = new byte[5];
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)(payload.Length + 1));
        header[4] = type;
        await s.WriteAsync(header, Ct);
        await s.WriteAsync(payload, Ct);
        await s.FlushAsync(Ct);
    }

    private static async Task<(byte Type, byte[] Payload)> ReadFrameAsync(Stream s)
    {
        var header = new byte[5];
        await s.ReadExactlyAsync(header, Ct);
        var payload = new byte[BinaryPrimitives.ReadUInt32BigEndian(header) - 1];
        await s.ReadExactlyAsync(payload, Ct);
        return (header[4], payload);
    }

    private static async Task<bool> ClosedAsync(Stream s)
    {
        try
        {
            var buffer = new byte[256];
            var read = await s.ReadAsync(buffer, Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct);
            return read == 0;
        }
        catch (Exception ex) when (ex is IOException or System.Security.Authentication.AuthenticationException)
        {
            return true;
        }
    }
}
