using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using ArchiveX.Preview.Isolation;

namespace ArchiveX.MediaWorker.TestHost;

/// <summary>
/// The production worker loop with extra, test-only operations. Tests start it through <see cref="MediaWorkerPool"/> with the
/// same command line and restrictions as ArchiveX.MediaWorker.exe.
/// </summary>
internal static class Program
{
    private const uint Magic = 0x574D_5841;
    private const ushort Version = 1;

    private const ushort Crash = 0x7F01, Hang = 0x7F02, Garbage = 0x7F03, Oversize = 0x7F04, WrongId = 0x7F05, BadVersion = 0x7F06,
        TruncateAndExit = 0x7F07, AllocateMemory = 0x7F08, SpawnChild = 0x7F09, Report = 0x7F0A, BadImage = 0x7F0B, Slow = 0x7F0C,
        ExitMidResponse = 0x7F0D, WriteFile = 0x7F0E, ManyImages = 0x7F0F, BigJson = 0x7F10, Echo = 0x7F11;

    [MTAThread]
    public static async Task<int> Main(string[] args)
    {
        if (args is not ["--archivex-media-worker"] || !Console.IsInputRedirected || !Console.IsOutputRedirected)
        {
            return 2;
        }

        await using var input = Console.OpenStandardInput();
        await using var output = Console.OpenStandardOutput();
        return await MediaWorkerServer.RunAsync(input, output, HandleAsync).ConfigureAwait(false);
    }

    private static async Task<bool> HandleAsync(ushort operation, uint id, byte[] payload, Stream output)
    {
        var reply = (ushort)(operation | 0x8000);
        if (operation < 0x7F00)
        {
            // Real operations on files whose name asks for it misbehave like a decoder hit by a hostile file.
            var text = Encoding.UTF8.GetString(payload);
            if (text.Contains("crash-me", StringComparison.Ordinal))
            {
                Environment.FailFast("fault injection: decoder crash");
            }

            if (text.Contains("hang-me", StringComparison.Ordinal))
            {
                Thread.Sleep(Timeout.Infinite);
            }

            return false;
        }

        switch (operation)
        {
            case Crash:
                Environment.FailFast("fault injection: crash");
                return true;
            case Hang:
                Thread.Sleep(Timeout.Infinite);
                return true;
            case Garbage:
                await output.WriteAsync(Encoding.ASCII.GetBytes("this is not a frame at all, just noise......")).ConfigureAwait(false);
                await output.FlushAsync().ConfigureAwait(false);
                return true;
            case Oversize:
                await WriteHeaderAsync(output, Version, reply, id, uint.MaxValue - 1).ConfigureAwait(false);
                return true;
            case WrongId:
                await WriteFrameAsync(output, reply, id + 1, Json("{}")).ConfigureAwait(false);
                return true;
            case BadVersion:
                await WriteHeaderAsync(output, 99, reply, id, 0).ConfigureAwait(false);
                return true;
            case TruncateAndExit:
                await WriteHeaderAsync(output, Version, reply, id, 1000).ConfigureAwait(false);
                await output.WriteAsync(new byte[10]).ConfigureAwait(false);
                await output.FlushAsync().ConfigureAwait(false);
                Environment.Exit(0);
                return true;
            case ExitMidResponse:
                {
                    var full = Json("{\"a\":1}");
                    await WriteHeaderAsync(output, Version, reply, id, (uint)full.Length).ConfigureAwait(false);
                    await output.WriteAsync(full.AsMemory(0, 3)).ConfigureAwait(false);
                    await output.FlushAsync().ConfigureAwait(false);
                    Environment.Exit(0);
                    return true;
                }

            case AllocateMemory:
                {
                    // Touch every page so the commit is real; the job's per-process memory limit must stop this.
                    var megabytes = BinaryPrimitives.ReadInt32LittleEndian(payload);
                    var blocks = new List<byte[]>();
                    for (var i = 0; i < megabytes; i++)
                    {
                        var block = GC.AllocateUninitializedArray<byte>(1024 * 1024);
                        for (var p = 0; p < block.Length; p += 4096)
                        {
                            block[p] = 1;
                        }

                        blocks.Add(block);
                    }

                    await WriteFrameAsync(output, reply, id, Json("{\"allocated\":" + blocks.Count + "}")).ConfigureAwait(false);
                    return true;
                }

            case SpawnChild:
                {
                    string result;
                    try
                    {
                        using var child = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "whoami.exe"))
                        {
                            UseShellExecute = false,
                            RedirectStandardOutput = true,
                            CreateNoWindow = true,
                        });
                        child?.WaitForExit(5000);
                        result = "started";
                    }
                    catch (Exception ex)
                    {
                        result = "blocked:" + ex.GetType().Name;
                    }

                    await WriteFrameAsync(output, reply, id, Json(JsonSerializer.Serialize(new { result }))).ConfigureAwait(false);
                    return true;
                }

            case WriteFile:
                {
                    // The test passes a path inside its own (medium integrity) test folder; a low-integrity worker must not write there.
                    var path = Encoding.UTF8.GetString(payload);
                    string result;
                    try
                    {
                        File.WriteAllText(path, "written by the worker");
                        result = "written";
                    }
                    catch (Exception ex)
                    {
                        result = "denied:" + ex.GetType().Name;
                    }

                    await WriteFrameAsync(output, reply, id, Json(JsonSerializer.Serialize(new { result }))).ConfigureAwait(false);
                    return true;
                }

            case Report:
                {
                    _ = IsProcessInJob(Process.GetCurrentProcess().Handle, 0, out var inJob);
                    var environment = Environment.GetEnvironmentVariables().Keys.Cast<string>().Order(StringComparer.OrdinalIgnoreCase).ToArray();
                    var report = new
                    {
                        pid = Environment.ProcessId,
                        inJob,
                        environment,
                        diagnostics = Environment.GetEnvironmentVariable("DOTNET_EnableDiagnostics"),
                        console = GetConsoleWindow() != 0,
                    };
                    await WriteFrameAsync(output, reply, id, Json(JsonSerializer.Serialize(report))).ConfigureAwait(false);
                    return true;
                }

            case BadImage:
                {
                    // Claims a 10x10 picture but carries only 10 bytes.
                    using var ms = new MemoryStream();
                    using var w = new BinaryWriter(ms);
                    var json = Encoding.UTF8.GetBytes("{}");
                    w.Write(json.Length);
                    w.Write(json);
                    w.Write(1);
                    w.Write(10);
                    w.Write(10);
                    w.Write(0);
                    w.Write(10);
                    w.Write(new byte[10]);
                    w.Flush();
                    await WriteFrameAsync(output, reply, id, ms.ToArray()).ConfigureAwait(false);
                    return true;
                }

            case ManyImages:
                {
                    using var ms = new MemoryStream();
                    using var w = new BinaryWriter(ms);
                    w.Write(2);
                    w.Write(Encoding.UTF8.GetBytes("{}"));
                    w.Write(1_000_000);
                    w.Flush();
                    await WriteFrameAsync(output, reply, id, ms.ToArray()).ConfigureAwait(false);
                    return true;
                }

            case BigJson:
                {
                    using var ms = new MemoryStream();
                    using var w = new BinaryWriter(ms);
                    w.Write(64 * 1024 * 1024);
                    w.Write(new byte[16]);
                    w.Flush();
                    await WriteFrameAsync(output, reply, id, ms.ToArray()).ConfigureAwait(false);
                    return true;
                }

            case Slow:
                await Task.Delay(BinaryPrimitives.ReadInt32LittleEndian(payload)).ConfigureAwait(false);
                await WriteFrameAsync(output, reply, id, Json("{\"slow\":true}")).ConfigureAwait(false);
                return true;
            case Echo:
                await WriteFrameAsync(output, reply, id, Json(JsonSerializer.Serialize(new { pid = Environment.ProcessId }))).ConfigureAwait(false);
                return true;
            default:
                return false; // production handling (real decoding and "unknown operation")
        }
    }

    /// <summary>A response payload with only a JSON part.</summary>
    private static byte[] Json(string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        var payload = new byte[8 + bytes.Length];
        BinaryPrimitives.WriteInt32LittleEndian(payload, bytes.Length);
        bytes.CopyTo(payload, 4);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(4 + bytes.Length), 0);
        return payload;
    }

    private static async Task WriteFrameAsync(Stream output, ushort operation, uint id, byte[] payload)
    {
        await WriteHeaderAsync(output, Version, operation, id, (uint)payload.Length).ConfigureAwait(false);
        await output.WriteAsync(payload).ConfigureAwait(false);
        await output.FlushAsync().ConfigureAwait(false);
    }

    private static async Task WriteHeaderAsync(Stream output, ushort version, ushort operation, uint id, uint length)
    {
        var header = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(header, Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(4), version);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(6), operation);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), id);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12), length);
        await output.WriteAsync(header).ConfigureAwait(false);
        await output.FlushAsync().ConfigureAwait(false);
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessInJob(nint process, nint job, [MarshalAs(UnmanagedType.Bool)] out bool result);

    [DllImport("kernel32.dll")]
    private static extern nint GetConsoleWindow();
}
