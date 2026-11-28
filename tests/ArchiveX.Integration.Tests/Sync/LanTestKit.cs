using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Sources;
using ArchiveX.Application.Sync;
using ArchiveX.Infrastructure.Sync.Lan;
using ArchiveX.Tests.Support;

namespace ArchiveX.Integration.Tests.Sync;

/// <summary>LAN tests open real sockets; they run alone so the listener checks see only their own sockets.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class LanTestGroup
{
    public const string Name = "LAN (real loopback sockets)";
}

/// <summary>Two isolated installations on one PC talking over real loopback TLS: not a two-device LAN test.</summary>
internal static class LanTestKit
{
    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static LanSyncService Lan(this TestLibrary lib) => lib.Get<LanSyncService>();

    public static async Task<TestLibrary> DeviceAsync(TestDirectory? dir = null)
    {
        var lib = dir is null ? await TestLibrary.CreateAsync() : await TestLibrary.CreateAsync(dir);
        await lib.Lan().SetEnabledAsync(true, Ct);
        return lib;
    }

    public static async Task<LanEndpoint> ReceiveAsync(TestLibrary lib, bool allowPairing = false, TimeSpan? duration = null)
    {
        var session = await lib.Lan().StartReceivingAsync(new LanReceiveOptions { AllowPairing = allowPairing, LoopbackOnly = true, Duration = duration ?? TimeSpan.FromMinutes(5) }, Ct);
        return new LanEndpoint("127.0.0.1", session.Port);
    }

    /// <summary>Pairs a with b (b receives with pairing allowed, both users confirm). Returns b's endpoint.</summary>
    public static async Task<LanEndpoint> PairAsync(TestLibrary a, TestLibrary b)
    {
        var endpoint = await ReceiveAsync(b, allowPairing: true);
        void Accept(object? s, PairingPrompt p) => p.Confirm(true);
        b.Lan().PairingRequested += Accept;
        try
        {
            var result = await a.Lan().PairAsync(endpoint, p => p.Confirm(true), Ct);
            Assert.True(result.Paired, result.Reason);
        }
        finally
        {
            b.Lan().PairingRequested -= Accept;
        }

        return endpoint;
    }

    /// <summary>Referenced items backed by real synthetic files (random bytes, fixed seed) in a registered folder.</summary>
    public static async Task<List<(Guid Id, string Path, string Sha)>> FilesAsync(TestLibrary lib, params int[] sizes)
    {
        var root = lib.Directory.Combine("Gönderilecek");
        Directory.CreateDirectory(root);
        var source = await lib.Get<ISourceService>().RegisterAsync(root, null, Ct);
        var list = new List<(Guid, string, string)>();
        var random = new Random(16);
        for (var i = 0; i < sizes.Length; i++)
        {
            var path = Path.Combine(root, $"dosya-{i:00}.bin");
            var bytes = new byte[sizes[i]];
            random.NextBytes(bytes);
            await File.WriteAllBytesAsync(path, bytes, Ct);
            var item = await lib.Catalog.AddItemAsync(new NewLibraryItem(Path.GetFileName(path), bytes.Length),
                new NewReferencedLocation(path, bytes.Length) { SourceId = source.Id, LastWriteUtc = File.GetLastWriteTimeUtc(path) }, Ct);
            list.Add((item.Id, path, Convert.ToHexStringLower(SHA256.HashData(bytes))));
        }

        return list;
    }

    public static string Sha(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    /// <summary>Approves every incoming offer into <paramref name="destination"/> (counts the offers).</summary>
    public static Func<int> ApproveInto(TestLibrary lib, string destination)
    {
        var count = 0;
        lib.Lan().TransferRequested += (_, r) =>
        {
            Interlocked.Increment(ref count);
            r.Approve(destination);
        };
        return () => Volatile.Read(ref count);
    }

    // ------------------------------------------------------------------ listening sockets of this process (GetExtendedTcpTable)
    public static HashSet<int> ListeningPortsOfThisProcess()
    {
        var pid = (uint)Environment.ProcessId;
        var ports = new HashSet<int>();
        foreach (var family in new[] { AfInet, AfInet6 })
        {
            var size = 0;
            _ = GetExtendedTcpTable(IntPtr.Zero, ref size, false, family, TableOwnerPidListener, 0);
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (GetExtendedTcpTable(buffer, ref size, false, family, TableOwnerPidListener, 0) != 0)
                {
                    continue;
                }

                var count = Marshal.ReadInt32(buffer);
                var rowSize = family == AfInet ? 24 : 56;
                for (var i = 0; i < count; i++)
                {
                    var row = buffer + 4 + (i * rowSize);
                    var (portOffset, pidOffset) = family == AfInet ? (8, 20) : (20, 52);
                    var owner = (uint)Marshal.ReadInt32(row + pidOffset);
                    if (owner == pid)
                    {
                        var raw = (ushort)Marshal.ReadInt32(row + portOffset);
                        ports.Add(IPAddress.NetworkToHostOrder((short)raw) & 0xFFFF);
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        return ports;
    }

    /// <summary>
    /// Check #2: open TCP connections of this process whose local port is <paramref name="port"/> (any state except LISTEN; TIME_WAIT
    /// rows belong to no process). Scoped to one session's port, so parallel tests elsewhere cannot disturb it.
    /// </summary>
    public static int OpenConnectionsOnPort(int port)
    {
        var pid = (uint)Environment.ProcessId;
        var count = 0;
        foreach (var family in new[] { AfInet, AfInet6 })
        {
            var size = 0;
            _ = GetExtendedTcpTable(IntPtr.Zero, ref size, false, family, TableOwnerPidAll, 0);
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (GetExtendedTcpTable(buffer, ref size, false, family, TableOwnerPidAll, 0) != 0)
                {
                    continue;
                }

                var rows = Marshal.ReadInt32(buffer);
                var rowSize = family == AfInet ? 24 : 56;
                var (stateOffset, portOffset, pidOffset) = family == AfInet ? (0, 8, 20) : (48, 20, 52);
                for (var i = 0; i < rows; i++)
                {
                    var row = buffer + 4 + (i * rowSize);
                    var raw = (ushort)Marshal.ReadInt32(row + portOffset);
                    if ((uint)Marshal.ReadInt32(row + pidOffset) == pid && Marshal.ReadInt32(row + stateOffset) != MibTcpStateListen
                        && (IPAddress.NetworkToHostOrder((short)raw) & 0xFFFF) == port)
                    {
                        count++;
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        return count;
    }

    private const int AfInet = 2;
    private const int AfInet6 = 23;
    private const int TableOwnerPidListener = 3;
    private const int TableOwnerPidAll = 5;
    private const int MibTcpStateListen = 2;

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order, int family, int tableClass, uint reserved);
}

/// <summary>
/// A loopback TCP relay between the two installations: records every byte (to prove nothing is plain text), and can add latency,
/// limit bandwidth, cut the connection after a number of bytes or pause. A local harness, not a real network.
/// </summary>
internal sealed class TcpRelay : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly IPEndPoint _target;
    private readonly CancellationTokenSource _cts = new();
    private readonly MemoryStream _captured = new();
    private readonly Lock _gate = new();
    private long _forwarded;

    public TcpRelay(int targetPort)
    {
        _target = new IPEndPoint(IPAddress.Loopback, targetPort);
        _listener.Start();
        _ = Task.Run(AcceptAsync);
    }

    public LanEndpoint Endpoint => new("127.0.0.1", ((IPEndPoint)_listener.LocalEndpoint).Port);

    public int LatencyMs { get; set; }

    public long BytesPerSecond { get; set; }

    /// <summary>Close both sides once this many bytes (sender → receiver) have passed; null = never.</summary>
    public long? CutAfterBytes { get; set; }

    public long Forwarded => Interlocked.Read(ref _forwarded);

    public byte[] Captured
    {
        get
        {
            lock (_gate)
            {
                return _captured.ToArray();
            }
        }
    }

    private async Task AcceptAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient inbound;
            try
            {
                inbound = await _listener.AcceptTcpClientAsync(_cts.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }

            var outbound = new TcpClient();
            try
            {
                await outbound.ConnectAsync(_target, _cts.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                // Check #2 round 2: a failed or cancelled connect used to leave both sockets open (and fault this loop unobserved).
                outbound.Dispose();
                inbound.Dispose();
                if (_cts.IsCancellationRequested)
                {
                    return;
                }

                continue;
            }

            var both = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            _ = PumpAsync(inbound, outbound, upstream: true, both);
            _ = PumpAsync(outbound, inbound, upstream: false, both);
        }
    }

    private async Task PumpAsync(TcpClient from, TcpClient to, bool upstream, CancellationTokenSource both)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            var input = from.GetStream();
            var output = to.GetStream();
            while (!both.IsCancellationRequested)
            {
                var read = await input.ReadAsync(buffer, both.Token);
                if (read == 0)
                {
                    break;
                }

                lock (_gate)
                {
                    if (_captured.Length < 64 * 1024 * 1024)
                    {
                        _captured.Write(buffer, 0, read);
                    }
                }

                if (LatencyMs > 0)
                {
                    await Task.Delay(LatencyMs, both.Token);
                }

                if (BytesPerSecond > 0)
                {
                    await Task.Delay(TimeSpan.FromSeconds((double)read / BytesPerSecond), both.Token);
                }

                if (upstream)
                {
                    var total = Interlocked.Add(ref _forwarded, read);
                    if (CutAfterBytes is { } cut && total >= cut)
                    {
                        break; // a sudden disconnect in the middle of the stream
                    }
                }

                await output.WriteAsync(buffer.AsMemory(0, read), both.Token);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or SocketException)
        {
        }
        finally
        {
            await both.CancelAsync();
            from.Dispose();
            to.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _listener.Stop();
        _listener.Dispose();
        _cts.Dispose();
        _captured.Dispose();
    }
}
