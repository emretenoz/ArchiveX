using System.Diagnostics;
using System.Net.Sockets;
using ArchiveX.Plugin;

namespace ArchiveX.Plugin.FaultSample;

/// <summary>
/// Reads <c>mode.txt</c> from its data folder at initialization: line 1 = mode, line 2 = argument. Probe modes answer with one label
/// per item describing what the OS allowed (<c>probe:ok</c> / <c>probe:denied:&lt;exception&gt;</c>), so tests can assert restrictions from
/// the ArchiveX side.
/// </summary>
public sealed class FaultPlugin : IArchiveXPlugin, IMetadataClassifier, IMetadataExporter
{
    private string _mode = "ok";
    private string _argument = string.Empty;
    private string _data = string.Empty;
    private int _calls;
    private IPluginContext? _context;

    public async ValueTask InitializeAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        _data = context.DataDirectory;
        var file = Path.Combine(_data, "mode.txt");
        if (File.Exists(file))
        {
            var lines = await File.ReadAllLinesAsync(file, cancellationToken).ConfigureAwait(false);
            _mode = lines.Length > 0 ? lines[0].Trim() : "ok";
            _argument = lines.Length > 1 ? lines[1].Trim() : string.Empty;
        }

        switch (_mode)
        {
            case "init-throw":
                throw new InvalidOperationException("initialization failed on purpose: C:\\Users\\secret\\path");
            case "init-hang":
                Thread.Sleep(Timeout.Infinite);
                break;
            case "init-crash":
                Environment.FailFast("fault sample");
                break;
        }
    }

    public async ValueTask<IReadOnlyList<ItemLabels>> ClassifyAsync(IReadOnlyList<CatalogItem> items, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(items);
        _calls++;
        switch (_mode)
        {
            case "crash":
                Environment.FailFast("fault sample");
                break;
            case "crash-second":
                if (_calls >= 2)
                {
                    Environment.FailFast("fault sample");
                }

                break;
            case "hang":
                Thread.Sleep(Timeout.Infinite); // ignores cancellation: only ending the process stops it
                break;
            case "hang-cooperative":
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                break;
            case "throw":
                throw new InvalidOperationException("classifier failed on purpose");
            case "unknown-item":
                return [new ItemLabels(Guid.NewGuid(), ["x"])];
            case "too-many-labels":
                return [new ItemLabels(items[0].Id, [.. Enumerable.Range(0, 40).Select(i => "l" + i)])];
            case "control-label":
                return [new ItemLabels(items[0].Id, ["bad\u0007label"])];
            case "huge":
                return [new ItemLabels(items[0].Id, [new string('x', 40 * 1024 * 1024)])];
            case "memory":
                var hog = new List<byte[]>();
                while (true)
                {
                    hog.Add(new byte[64 * 1024 * 1024]);
                    Array.Fill(hog[^1], (byte)1);
                }

            case "garbage-stdout":
                using (var raw = Console.OpenStandardOutput())
                {
                    raw.Write("not a frame at all, sixteen+ bytes"u8);
                    raw.Flush();
                }

                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                break;
            case "fill-data":
                await File.WriteAllBytesAsync(Path.Combine(_data, "big.bin"), new byte[int.Parse(_argument, System.Globalization.CultureInfo.InvariantCulture)], cancellationToken).ConfigureAwait(false);
                break;
            case "read-file":
                return Probe(items, () => File.ReadAllBytes(_argument));
            case "list-folder":
                return Probe(items, () => Directory.GetFileSystemEntries(_argument));
            case "write-file":
                return Probe(items, () => File.WriteAllText(_argument, "plugin was here"));
            case "connect":
                return Probe(items, () =>
                {
                    using var client = new TcpClient();
                    client.Connect("127.0.0.1", int.Parse(_argument, System.Globalization.CultureInfo.InvariantCulture));
                });
            case "child-process":
                return Probe(items, () =>
                {
                    using var child = Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetEnvironmentVariable("SystemRoot") ?? "C:\\Windows", "System32", "whoami.exe"))
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                    });
                    child?.WaitForExit(2000);
                });
            case "echo-tags":
                return [.. items.Select(i => new ItemLabels(i.Id, [i.Tags is null ? "tags:none" : "tags:" + i.Tags.Count]))];
            case "echo-grants":
                return [new ItemLabels(items[0].Id, [.. _context!.GrantedPermissions.Order().Select(g => "grant:" + g)])];
        }

        return [.. items.Select(i => new ItemLabels(i.Id, ["seen"]))];
    }

    private static IReadOnlyList<ItemLabels> Probe(IReadOnlyList<CatalogItem> items, Action action)
    {
        string label;
        try
        {
            action();
            label = "probe:ok";
        }
#pragma warning disable CA1031 // the probe reports whatever the OS refused
        catch (Exception ex)
#pragma warning restore CA1031
        {
            label = "probe:denied:" + ex.GetType().Name;
        }

        return [new ItemLabels(items[0].Id, [label.Length > 64 ? label[..64] : label])];
    }

    public ValueTask<string> BeginAsync(ExportInfo info, CancellationToken cancellationToken) =>
        ValueTask.FromResult(_mode == "export-nul" ? "bad\0text" : "begin\n");

    public ValueTask<string> WriteItemsAsync(IReadOnlyList<CatalogItem> items, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(items);
        _calls++;
        if (_mode == "export-throw-second" && _calls >= 2)
        {
            throw new InvalidOperationException("export failed on purpose");
        }

        if (_mode == "export-crash-second" && _calls >= 2)
        {
            Environment.FailFast("fault sample");
        }

        return ValueTask.FromResult(string.Concat(items.Select(i => i.Name + "\n")));
    }

    public ValueTask<string> EndAsync(CancellationToken cancellationToken) => ValueTask.FromResult("end\n");

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
