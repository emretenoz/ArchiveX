using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Settings;
using ArchiveX.Application.Sync;
using ArchiveX.Infrastructure.Catalog;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Infrastructure.Sync.Lan;

/// <summary>
/// The opt-in LAN transport (ADR-124, ADR-125). Lifecycle: no socket exists while LAN transfer is disabled or no receiving session is
/// running; a session binds one TCP listener (all interfaces, or loopback only) on a port chosen by Windows, accepts at most
/// <see cref="MaxConnections"/> connections, and closes when it expires, when the user stops it, when LAN transfer is disabled, when the
/// identity is reset, and on shutdown. Every connection is TLS 1.2/1.3 with both sides presenting their device key; outside an
/// explicit pairing, a key that is not pinned fails the handshake.
/// </summary>
public sealed partial class LanSyncService : ILanSyncService, IDisposable
{
    public const int MaxConnections = 4;
    public const int MaxPairingAttemptsPerSession = 3;
    public static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DecisionTimeout = TimeSpan.FromMinutes(5);

    private readonly IAppPaths _paths;
    private readonly IClock _clock;
    private readonly ISettingsService _settings;
    private readonly IDeviceIdentityStore _identity;
    private readonly ILogger<LanSyncService> _logger;
    private readonly LanKeyStore _keys;
    private readonly PairingStore _pairings;
    private readonly SqliteTransferStore _transfers;
    private readonly ConcurrentDictionary<Guid, Connection> _connections = new();
    private int _incoming;

    /// <summary>Incoming connections accepted and not yet ended (test hook for the cap, CHECK2-026).</summary>
    internal int IncomingConnections => Volatile.Read(ref _incoming);
    private readonly Lock _gate = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _sessionCts;
    private ReceiveSessionInfo? _session;
    private int _pairingAttempts;
    private bool _disposed;

    public LanSyncService(IAppPaths paths, IClock clock, ISettingsService settings, IDeviceIdentityStore identity, SqliteTransferStore transfers, ILogger<LanSyncService> logger)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _identity = identity ?? throw new ArgumentNullException(nameof(identity));
        _transfers = transfers ?? throw new ArgumentNullException(nameof(transfers));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _keys = new LanKeyStore(paths, clock);
        _pairings = new PairingStore(paths);
        _identity.IdentityReset += OnIdentityReset;
    }

    public event EventHandler? StateChanged;

    public event EventHandler<PairingPrompt>? PairingRequested;

    public event EventHandler<IncomingTransferRequest>? TransferRequested;

    public event EventHandler<TransferProgress>? ReceiveProgress;

    public LanState State => !_settings.Current.LanTransferEnabled ? LanState.Disabled : _listener is null ? LanState.Idle : LanState.Receiving;

    public ReceiveSessionInfo? Session => _session;

    public IReadOnlyList<PairedDevice> PairedDevices => _pairings.All;

    public string LocalKeyPin => _keys.Pin;

    /// <summary>The port of the running session's listener (tests).</summary>
    internal int? ListeningPort => (_listener?.LocalEndpoint as IPEndPoint)?.Port;

    /// <summary>Test seam: called after each received chunk is written (fault injection).</summary>
    internal Action<Guid, int, long>? AfterChunkHook { get; set; }

    /// <summary>Test seam: called at each receive step of a file (fault injection: "kill" at a stage).</summary>
    internal Action<Guid, int, TransferFileState>? ReceiveStageHook { get; set; }

    /// <summary>Test seam (CHECK2-026): this device, as a sender, repeats every FileDone frame — a misbehaving peer.</summary>
    internal bool RepeatFileDoneForTests { get; set; }

    /// <summary>
    /// CHECK2-026: total size the metadata inbox may hold (<see cref="MaxInboxBytes"/>); lowered per instance by tests, which cannot
    /// send gigabytes.
    /// </summary>
    internal long InboxByteLimit { get; set; } = MaxInboxBytes;

    public async Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        if (!enabled)
        {
            await StopReceivingAsync();
            CloseAllConnections();
        }

        await _settings.UpdateAsync(s => s with { LanTransferEnabled = enabled }, cancellationToken);
        _logger.LogInformation("LAN transfer {State}", enabled ? "enabled (nothing listens until a receiving session is started)" : "disabled");
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RequireUsable()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_settings.Current.LanTransferEnabled)
        {
            throw new InvalidOperationException("LAN transfer is turned off.");
        }

        if (!_identity.GetIdentity().IsUsable)
        {
            throw new InvalidOperationException("This device's identity must be renewed before LAN transfer can be used.");
        }
    }

    public async Task<ReceiveSessionInfo> StartReceivingAsync(LanReceiveOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        RequireUsable();
        await StopReceivingAsync();
        var duration = options.Duration <= TimeSpan.Zero || options.Duration > TimeSpan.FromMinutes(LanReceiveOptions.MaxMinutes)
            ? TimeSpan.FromMinutes(10) : options.Duration;
        _ = _keys.Certificate; // create the key before anyone connects
        TcpListener listener;
        if (options.LoopbackOnly)
        {
            listener = new TcpListener(IPAddress.Loopback, 0);
        }
        else
        {
            listener = new TcpListener(IPAddress.IPv6Any, 0);
            listener.Server.DualMode = true;
        }

        listener.Server.ExclusiveAddressUse = true;
        listener.Start(MaxConnections);
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var cts = new CancellationTokenSource(duration);
        var info = new ReceiveSessionInfo(port, options.LoopbackOnly ? ["127.0.0.1"] : LocalAddresses(), _clock.UtcNow + duration, options.AllowPairing, options.LoopbackOnly);
        lock (_gate)
        {
            _listener = listener;
            _sessionCts = cts;
            _session = info;
            _pairingAttempts = 0;
        }

        cts.Token.Register(() => _ = StopReceivingAsync());
        _ = Task.Run(() => AcceptLoopAsync(listener, cts.Token), CancellationToken.None);
        _logger.LogInformation("LAN receiving session started on port {Port} ({Scope}, pairing {Pairing}) until {Expires:u}",
            port, options.LoopbackOnly ? "loopback only" : "all interfaces", options.AllowPairing ? "allowed" : "not allowed", info.ExpiresUtc);
        StateChanged?.Invoke(this, EventArgs.Empty);
        return info;
    }

    public Task StopReceivingAsync()
    {
        TcpListener? listener;
        CancellationTokenSource? cts;
        lock (_gate)
        {
            listener = _listener;
            cts = _sessionCts;
            _listener = null;
            _sessionCts = null;
            _session = null;
        }

        if (listener is null)
        {
            return Task.CompletedTask;
        }

        listener.Stop();
        listener.Dispose();
        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        cts?.Dispose();
        foreach (var connection in _connections.Values.Where(c => c.Incoming))
        {
            connection.Close();
        }

        _logger.LogInformation("LAN receiving session stopped; no socket is listening");
        StateChanged?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    private static List<string> LocalAddresses()
    {
        var list = new List<string>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
            {
                continue;
            }

            foreach (var address in nic.GetIPProperties().UnicastAddresses)
            {
                if (address.Address.AddressFamily == AddressFamily.InterNetwork)
                {
                    list.Add(address.Address.ToString());
                }
            }
        }

        return list.Distinct().Take(8).ToList();
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException or InvalidOperationException)
            {
                return;
            }

            // Check #2 (CHECK2-026): the cap is a counter reserved here, at accept, and released when the handler ends. Counting
            // registered connections let a burst through, because a connection registers only once its handler runs.
            if (Interlocked.Increment(ref _incoming) > MaxConnections)
            {
                Interlocked.Decrement(ref _incoming);
                client.Dispose(); // resource limit: refuse without reading anything
                continue;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await HandleIncomingAsync(client, ct);
                }
                finally
                {
                    Interlocked.Decrement(ref _incoming);
                }
            }, CancellationToken.None);
        }
    }

    // ------------------------------------------------------------------ connections
    private sealed class Connection : IDisposable
    {
        private readonly CancellationTokenSource _cts;

        public Connection(TcpClient client, SslStream ssl, bool incoming, CancellationToken parent)
        {
            Client = client;
            Ssl = ssl;
            Incoming = incoming;
            Frames = new LanFrames(ssl);
            _cts = CancellationTokenSource.CreateLinkedTokenSource(parent);
        }

        public Guid Id { get; } = Guid.NewGuid();

        public TcpClient Client { get; }

        public SslStream Ssl { get; }

        public LanFrames Frames { get; }

        public bool Incoming { get; }

        public PairedDevice? Peer { get; set; }

        public string RemotePin { get; set; } = string.Empty;

        public CancellationToken Token => _cts.Token;

        public void Close()
        {
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            Client.Dispose();
        }

        public void Dispose()
        {
            Close();
            Ssl.Dispose();
            Frames.Dispose();
            _cts.Dispose();
        }
    }

    private static SslProtocols Protocols => SslProtocols.Tls12 | SslProtocols.Tls13;

    /// <summary>
    /// Incoming: the peer's certificate must be present; it is accepted when its key is pinned, or — only while this session allows
    /// pairing and attempts remain — for the pairing exchange, which then proves the key with the code both users compare. CA chain
    /// and name errors are expected (self-signed device keys) and are not what authenticates a device: the pinned key is.
    /// </summary>
    private bool ValidateIncoming(X509Certificate? certificate)
    {
        if (certificate is null)
        {
            return false;
        }

        using var cert = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        var pin = LanKeyStore.PinOf(cert);
        return _pairings.ByPin(pin) is not null || (_session is { PairingAllowed: true } && Volatile.Read(ref _pairingAttempts) < MaxPairingAttemptsPerSession);
    }

    private async Task HandleIncomingAsync(TcpClient client, CancellationToken sessionToken)
    {
        client.NoDelay = true;
        var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false, (_, cert, _, _) => ValidateIncoming(cert));
        using var connection = new Connection(client, ssl, incoming: true, sessionToken);
        _connections[connection.Id] = connection;
        try
        {
            using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(connection.Token))
            {
                handshake.CancelAfter(HandshakeTimeout);
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = _keys.Certificate,
                    ClientCertificateRequired = true,
                    EnabledSslProtocols = Protocols,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    EncryptionPolicy = EncryptionPolicy.RequireEncryption,
                }, handshake.Token);
            }

            if (!ssl.IsAuthenticated || !ssl.IsEncrypted || !ssl.IsMutuallyAuthenticated || ssl.RemoteCertificate is null)
            {
                return;
            }

            using (var remote = X509CertificateLoader.LoadCertificate(ssl.RemoteCertificate.GetRawCertData()))
            {
                connection.RemotePin = LanKeyStore.PinOf(remote);
            }

            connection.Frames.ReadTimeout = HandshakeTimeout;
            var hello = await connection.Frames.ExpectJsonAsync(FrameType.Hello, connection.Token);
            var (version, remoteId, remoteLabel, purpose) = ReadHello(hello);
            var me = _identity.GetIdentity();
            if (version is null)
            {
                await SendErrorAsync(connection, "Incompatible ArchiveX LAN protocol version.");
                return;
            }

            if (remoteId == me.DeviceId)
            {
                await SendErrorAsync(connection, "Both devices use the same ArchiveX identity (a copied data folder). Renew the identity on one of them.");
                return;
            }

            if (purpose == "pair")
            {
                await RespondToPairingAsync(connection, me, remoteId, remoteLabel, version.Value);
                return;
            }

            var peer = _pairings.ByPin(connection.RemotePin);
            if (peer is null || peer.DeviceId != remoteId)
            {
                await SendErrorAsync(connection, "This device is not paired.");
                return;
            }

            connection.Peer = peer;
            await connection.Frames.WriteJsonAsync(FrameType.HelloReply, HelloPayload(me, version.Value), connection.Token);
            await ServeSessionAsync(connection);
        }
        catch (Exception ex) when (ex is IOException or AuthenticationException or LanProtocolException or TimeoutException or OperationCanceledException
            or ObjectDisposedException or SocketException or InvalidOperationException or UnauthorizedAccessException)
        {
            _logger.LogInformation("An incoming LAN connection ended: {Reason}", ex.Message);
        }
        finally
        {
            _connections.TryRemove(connection.Id, out _);
        }
    }

    private static (int? Version, Guid DeviceId, string Label, string Purpose) ReadHello(System.Text.Json.JsonElement hello)
    {
        var min = (int)LanFrames.ReqLong(hello, "min", 1, 1000);
        var max = (int)LanFrames.ReqLong(hello, "max", min, 1000);
        var chosen = Math.Min(max, LanProtocolVersions.Max);
        int? version = chosen >= Math.Max(min, LanProtocolVersions.Min) ? chosen : null;
        var purpose = LanFrames.ReqStr(hello, "purpose", 16);
        if (purpose is not ("pair" or "session"))
        {
            throw new LanProtocolException("Unknown connection purpose.");
        }

        string label;
        try
        {
            label = DeviceIdentity.NormalizeLabel(LanFrames.ReqStr(hello, "label", DeviceIdentity.MaxLabelLength));
        }
        catch (ArgumentException ex)
        {
            throw new LanProtocolException("The device name is not acceptable.", ex);
        }

        return (version, LanFrames.ReqId(hello, "deviceId"), label, purpose);
    }

    private static object HelloPayload(DeviceIdentity me, int version) => new { min = version, max = version, purpose = "session", deviceId = me.DeviceId.ToString("D"), label = me.Label };

    private static Task SendErrorAsync(Connection connection, string reason) =>
        connection.Frames.WriteJsonAsync(FrameType.Error, new { reason }, connection.Token);

    /// <summary>Opens an authenticated connection. <paramref name="expectedPin"/> null only for pairing (the code then proves the key).</summary>
    private async Task<(Connection Connection, Guid RemoteId, string RemoteLabel)> ConnectAsync(LanEndpoint endpoint, string purpose, string? expectedPin, CancellationToken ct)
    {
        RequireUsable();
        var client = new TcpClient(AddressFamily.InterNetworkV6) { NoDelay = true };
        client.Client.DualMode = true;
        try
        {
            using var connect = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connect.CancelAfter(HandshakeTimeout);
            await client.ConnectAsync(endpoint.Host, endpoint.Port, connect.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            client.Dispose();
            throw new TimeoutException($"No ArchiveX device answered at {endpoint}.");
        }
        catch
        {
            client.Dispose();
            throw;
        }

        string? seenPin = null;
        var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false, (_, cert, _, _) =>
        {
            if (cert is null)
            {
                return false;
            }

            using var c = X509CertificateLoader.LoadCertificate(cert.GetRawCertData());
            seenPin = LanKeyStore.PinOf(c);
            return expectedPin is null || string.Equals(seenPin, expectedPin, StringComparison.Ordinal);
        });
        var connection = new Connection(client, ssl, incoming: false, ct);
        _connections[connection.Id] = connection;
        try
        {
            var certificate = _keys.Certificate;
            using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                handshake.CancelAfter(HandshakeTimeout);
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = "archivex-device",
                    ClientCertificates = [certificate],
                    LocalCertificateSelectionCallback = (_, _, _, _, _) => certificate,
                    EnabledSslProtocols = Protocols,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    EncryptionPolicy = EncryptionPolicy.RequireEncryption,
                }, handshake.Token);
            }

            connection.RemotePin = seenPin ?? throw new AuthenticationException("The other device presented no key.");
            var me = _identity.GetIdentity();
            connection.Frames.ReadTimeout = HandshakeTimeout;
            await connection.Frames.WriteJsonAsync(FrameType.Hello, new { min = LanProtocolVersions.Min, max = LanProtocolVersions.Max, purpose, deviceId = me.DeviceId.ToString("D"), label = me.Label }, ct);
            var reply = await connection.Frames.ExpectJsonAsync(FrameType.HelloReply, ct);
            var remoteId = LanFrames.ReqId(reply, "deviceId");

            // Check #2 (CHECK2-026): outgoing connections carry their peer too, so revoking a pairing also closes a session we opened.
            connection.Peer ??= seenPin is null ? null : _pairings.ByPin(seenPin);
            string remoteLabel;
            try
            {
                remoteLabel = DeviceIdentity.NormalizeLabel(LanFrames.ReqStr(reply, "label", DeviceIdentity.MaxLabelLength));
            }
            catch (ArgumentException ex)
            {
                throw new LanProtocolException("The device name is not acceptable.", ex);
            }

            if (remoteId == me.DeviceId)
            {
                throw new LanProtocolException("Both devices use the same ArchiveX identity (a copied data folder). Renew the identity on one of them.");
            }

            return (connection, remoteId, remoteLabel);
        }
        catch
        {
            _connections.TryRemove(connection.Id, out _);
            connection.Dispose();
            throw;
        }
    }

    // ------------------------------------------------------------------ pairing (ADR-125)
    public async Task<PairingResult> PairAsync(LanEndpoint endpoint, Action<PairingPrompt> onPrompt, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(onPrompt);
        var (connection, remoteId, remoteLabel) = await ConnectAsync(endpoint, "pair", expectedPin: null, cancellationToken);
        using (connection)
        {
            try
            {
                var me = _identity.GetIdentity();
                var myNonce = RandomNumberGenerator.GetBytes(32);
                await connection.Frames.WriteJsonAsync(FrameType.PairCommit, new { commit = Convert.ToHexStringLower(SHA256.HashData(myNonce)) }, connection.Token);
                var theirs = await connection.Frames.ExpectJsonAsync(FrameType.PairNonce, connection.Token);
                var theirNonce = Convert.FromHexString(LanFrames.ReqHex(theirs, "nonce", 64));
                await connection.Frames.WriteJsonAsync(FrameType.PairReveal, new { nonce = Convert.ToHexStringLower(myNonce) }, connection.Token);
                var code = ComputeCode(_keys.Pin, connection.RemotePin, myNonce, theirNonce, me.DeviceId, remoteId);
                var prompt = new PairingPrompt(remoteId, remoteLabel, connection.RemotePin, code, isInitiator: true);
                onPrompt(prompt);
                return await FinishPairingAsync(connection, prompt);
            }
            finally
            {
                _connections.TryRemove(connection.Id, out _);
            }
        }
    }

    private async Task RespondToPairingAsync(Connection connection, DeviceIdentity me, Guid remoteId, string remoteLabel, int version)
    {
        if (_session is not { PairingAllowed: true } || Interlocked.Increment(ref _pairingAttempts) > MaxPairingAttemptsPerSession)
        {
            await SendErrorAsync(connection, "This device is not accepting pairing requests now.");
            return;
        }

        await connection.Frames.WriteJsonAsync(FrameType.HelloReply, HelloPayload(me, version), connection.Token);
        var commit = LanFrames.ReqHex(await connection.Frames.ExpectJsonAsync(FrameType.PairCommit, connection.Token), "commit", 64);
        var myNonce = RandomNumberGenerator.GetBytes(32);
        await connection.Frames.WriteJsonAsync(FrameType.PairNonce, new { nonce = Convert.ToHexStringLower(myNonce) }, connection.Token);
        var theirNonce = Convert.FromHexString(LanFrames.ReqHex(await connection.Frames.ExpectJsonAsync(FrameType.PairReveal, connection.Token), "nonce", 64));
        if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(commit), SHA256.HashData(theirNonce)))
        {
            await SendErrorAsync(connection, "The pairing exchange was not consistent.");
            return;
        }

        // Codes are computed with the initiator's values first on both sides.
        var code = ComputeCode(connection.RemotePin, _keys.Pin, theirNonce, myNonce, remoteId, me.DeviceId);
        var prompt = new PairingPrompt(remoteId, remoteLabel, connection.RemotePin, code, isInitiator: false);
        var handler = PairingRequested;
        if (handler is null)
        {
            prompt.Confirm(false);
        }
        else
        {
            handler(this, prompt);
        }

        await FinishPairingAsync(connection, prompt);
    }

    private async Task<PairingResult> FinishPairingAsync(Connection connection, PairingPrompt prompt)
    {
        connection.Frames.ReadTimeout = DecisionTimeout;
        bool local;
        try
        {
            local = await prompt.LocalDecision.WaitAsync(DecisionTimeout, connection.Token);
        }
        catch (TimeoutException)
        {
            local = false;
        }

        await connection.Frames.WriteJsonAsync(FrameType.PairConfirm, new { accepted = local }, connection.Token);
        var remote = LanFrames.ReqBool(await connection.Frames.ExpectJsonAsync(FrameType.PairConfirm, connection.Token), "accepted");
        if (!local || !remote)
        {
            _logger.LogInformation("Pairing with {Device} was not confirmed ({Who})", prompt.RemoteDeviceId, !local ? "declined here" : "declined on the other device");
            return new PairingResult(false, null, !local ? "declined-here" : "declined-there");
        }

        var device = new PairedDevice(prompt.RemoteDeviceId, prompt.RemoteLabel, prompt.RemotePin, _clock.UtcNow);
        _pairings.Add(device);
        _logger.LogInformation("Paired with device {Device} (key {Pin})", device.DeviceId, device.ShortPin);
        StateChanged?.Invoke(this, EventArgs.Empty);
        return new PairingResult(true, device, null);
    }

    /// <summary>Six-digit comparison code: SHA-256 over a fixed label, both key pins, both nonces and both device ids (initiator first).</summary>
    internal static string ComputeCode(string initiatorPin, string responderPin, byte[] initiatorNonce, byte[] responderNonce, Guid initiatorId, Guid responderId)
    {
        var text = string.Join('\n', "ArchiveX-pair-v1", initiatorPin, responderPin, Convert.ToHexStringLower(initiatorNonce),
            Convert.ToHexStringLower(responderNonce), initiatorId.ToString("D"), responderId.ToString("D"));
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return (BinaryPrimitives.ReadUInt32BigEndian(hash) % 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
    }

    public Task RevokeAsync(Guid deviceId)
    {
        if (_pairings.Remove(deviceId))
        {
            foreach (var connection in _connections.Values.Where(c => c.Peer?.DeviceId == deviceId))
            {
                connection.Close();
            }

            _logger.LogInformation("Pairing with device {Device} revoked", deviceId);
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        return Task.CompletedTask;
    }

    public async Task RenewKeyAsync()
    {
        await StopReceivingAsync();
        CloseAllConnections();
        _keys.Renew();
        _pairings.Clear();
        _logger.LogInformation("LAN key renewed; all pairings were removed");
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnIdentityReset(object? sender, EventArgs e)
    {
        _ = StopReceivingAsync();
        CloseAllConnections();
        _keys.Forget();
        _pairings.Forget();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void CloseAllConnections()
    {
        foreach (var connection in _connections.Values)
        {
            connection.Close();
        }
    }

    private PairedDevice RequirePaired(Guid deviceId) =>
        _pairings.All.FirstOrDefault(p => p.DeviceId == deviceId) ?? throw new InvalidOperationException("That device is not paired.");

    /// <summary>Synchronous shutdown (the container disposes singletons synchronously): closes the listener and every connection.</summary>
    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _identity.IdentityReset -= OnIdentityReset;
        await StopReceivingAsync();
        CloseAllConnections();
        _keys.Forget();
    }
}
