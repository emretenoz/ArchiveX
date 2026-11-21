using System.Reflection;
using System.Runtime.Loader;
using System.Threading.Channels;
using ArchiveX.Plugin;
using ArchiveX.Plugins.Protocol;

namespace ArchiveX.PluginHost;

/// <summary>
/// The host's request loop: Hello, then one Initialize, then classifier or exporter calls one at a time until Shutdown or the end of
/// the pipe. A Cancel frame cancels the call in progress. This process is not trusted by ArchiveX: everything it answers is validated
/// again on the ArchiveX side, and ArchiveX ends the process at a deadline. The loop exists to give honest plugins a well-defined
/// lifecycle, not to contain malicious ones (the AppContainer and job do that).
/// </summary>
internal sealed class PluginHostServer
{
    private readonly Stream _input;
    private readonly Stream _output;
    private readonly Channel<PluginFrame> _requests = Channel.CreateBounded<PluginFrame>(new BoundedChannelOptions(4) { SingleReader = true, SingleWriter = true });
    private readonly Lock _gate = new();
    private (uint Id, CancellationTokenSource Cts)? _current;
    private IArchiveXPlugin? _plugin;
    private IMetadataClassifier? _classifier;
    private IMetadataExporter? _exporter;
    private HashSet<string> _granted = [];

    public PluginHostServer(Stream input, Stream output)
    {
        _input = input;
        _output = output;
    }

    public async Task<int> RunAsync()
    {
        await PluginFrames.WriteAsync(_output, (ushort)PluginOperation.Hello, 0, PluginFrames.Hello(Environment.ProcessId), CancellationToken.None).ConfigureAwait(false);
        var reader = Task.Run(ReadLoopAsync);
        await foreach (var frame in _requests.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            if (frame.Operation == PluginOperation.Shutdown)
            {
                await DisposePluginAsync().ConfigureAwait(false);
                await RespondAsync(frame, PluginFrames.Serialize(new EmptyMessage())).ConfigureAwait(false);
                return 0;
            }

            using var cts = new CancellationTokenSource();
            lock (_gate)
            {
                _current = (frame.RequestId, cts);
            }

            try
            {
                await RespondAsync(frame, await HandleAsync(frame, cts.Token).ConfigureAwait(false)).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await ErrorAsync(frame, new ErrorResponse(PluginErrorCode.Cancelled, null, null)).ConfigureAwait(false);
            }
            catch (PluginLoadException ex)
            {
                await ErrorAsync(frame, new ErrorResponse(PluginErrorCode.LoadFailed, null, ex.Message)).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex) when (ex.Source == nameof(PluginHostServer))
            {
                await ErrorAsync(frame, new ErrorResponse(PluginErrorCode.InvalidRequest, null, ex.Message)).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // A plugin may throw anything; the host reports it and keeps the protocol intact.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                await ErrorAsync(frame, new ErrorResponse(PluginErrorCode.PluginFailed, ex.GetType().FullName, ex.Message)).ConfigureAwait(false);
            }
            finally
            {
                lock (_gate)
                {
                    _current = null;
                }
            }
        }

        await reader.ConfigureAwait(false);
        await DisposePluginAsync().ConfigureAwait(false);
        return 0;
    }

    /// <summary>Reads frames; Cancel is handled here (while a call runs), everything else is queued in order.</summary>
    private async Task ReadLoopAsync()
    {
        try
        {
            while (await PluginFrames.ReadAsync(_input, PluginFrames.MaxRequest, op => Enum.IsDefined((PluginOperation)op) && op != (ushort)PluginOperation.Hello,
                       CancellationToken.None).ConfigureAwait(false) is { } raw)
            {
                var frame = new PluginFrame((PluginOperation)raw.Operation, raw.RequestId, raw.Payload);
                if (frame.Operation == PluginOperation.Cancel)
                {
                    var target = PluginFrames.Deserialize<CancelRequest>(frame.Payload).Target;
                    lock (_gate)
                    {
                        if (_current is { } current && current.Id == target)
                        {
                            current.Cts.Cancel();
                        }
                    }

                    continue;
                }

                await _requests.Writer.WriteAsync(frame).ConfigureAwait(false);
                if (frame.Operation == PluginOperation.Shutdown)
                {
                    break;
                }
            }
        }
        catch (IOException)
        {
            // ArchiveX closed the pipe: end.
        }
        catch (InvalidDataException)
        {
            // ArchiveX never sends a bad frame; if one arrives the session is over.
        }
        finally
        {
            _requests.Writer.TryComplete();
        }
    }

    private async Task<byte[]> HandleAsync(PluginFrame frame, CancellationToken ct)
    {
        switch (frame.Operation)
        {
            case PluginOperation.Initialize:
                await InitializeAsync(PluginFrames.Deserialize<InitializeRequest>(frame.Payload), ct).ConfigureAwait(false);
                return PluginFrames.Serialize(new EmptyMessage());
            case PluginOperation.Classify:
                {
                    var classifier = _classifier ?? throw Invalid("The plugin is not initialized as a classifier.");
                    var items = ToItems(PluginFrames.Deserialize<ItemsRequest>(frame.Payload));
                    var results = await classifier.ClassifyAsync(items, ct).ConfigureAwait(false) ?? [];
                    var dto = new LabelsDto[results.Count];
                    for (var i = 0; i < results.Count; i++)
                    {
                        var r = results[i] ?? throw new InvalidOperationException("The classifier returned a null entry.");
                        dto[i] = new LabelsDto(r.ItemId, [.. r.Labels ?? []]);
                    }

                    return PluginFrames.Serialize(new ClassifyResponse(dto));
                }

            case PluginOperation.ExportBegin:
                {
                    var exporter = _exporter ?? throw Invalid("The plugin is not initialized as an exporter.");
                    var begin = PluginFrames.Deserialize<ExportBeginRequest>(frame.Payload);
                    var text = await exporter.BeginAsync(new ExportInfo(begin.ItemCount, DateTimeOffset.FromUnixTimeMilliseconds(begin.CreatedUtcMs), begin.IncludesTags), ct).ConfigureAwait(false);
                    return PluginFrames.Serialize(new TextResponse(text ?? string.Empty));
                }

            case PluginOperation.ExportItems:
                {
                    var exporter = _exporter ?? throw Invalid("The plugin is not initialized as an exporter.");
                    var text = await exporter.WriteItemsAsync(ToItems(PluginFrames.Deserialize<ItemsRequest>(frame.Payload)), ct).ConfigureAwait(false);
                    return PluginFrames.Serialize(new TextResponse(text ?? string.Empty));
                }

            case PluginOperation.ExportEnd:
                {
                    var exporter = _exporter ?? throw Invalid("The plugin is not initialized as an exporter.");
                    return PluginFrames.Serialize(new TextResponse(await exporter.EndAsync(ct).ConfigureAwait(false) ?? string.Empty));
                }

            default:
                throw Invalid("Unsupported operation.");
        }
    }

    private static InvalidOperationException Invalid(string message) => new(message) { Source = nameof(PluginHostServer) };

    private async Task InitializeAsync(InitializeRequest request, CancellationToken ct)
    {
        if (_plugin is not null)
        {
            throw Invalid("The plugin is already initialized.");
        }

        var directory = Path.GetFullPath(request.PluginDirectory);
        var assemblyPath = Path.GetFullPath(Path.Combine(directory, request.EntryAssembly));
        if (!assemblyPath.StartsWith(directory.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase) || !File.Exists(assemblyPath))
        {
            throw new PluginLoadException("The entry assembly is not inside the plugin folder.");
        }

        Assembly assembly;
        Type? type;
        try
        {
            assembly = new PluginLoadContext(directory).LoadFromAssemblyPath(assemblyPath);
            type = assembly.GetType(request.EntryType, throwOnError: false, ignoreCase: false);
        }
        catch (Exception ex) when (ex is BadImageFormatException or FileLoadException or FileNotFoundException or ReflectionTypeLoadException)
        {
            throw new PluginLoadException("The entry assembly could not be loaded (" + ex.GetType().Name + ").");
        }

        if (type is null || !typeof(IArchiveXPlugin).IsAssignableFrom(type) || type.IsAbstract || type.GetConstructor(Type.EmptyTypes) is null)
        {
            throw new PluginLoadException("The entry type was not found or does not implement IArchiveXPlugin with a public parameterless constructor.");
        }

        foreach (var extension in request.Extensions)
        {
            var required = extension switch
            {
                PluginExtensionTypes.MetadataClassifier => typeof(IMetadataClassifier),
                PluginExtensionTypes.MetadataExporter => typeof(IMetadataExporter),
                _ => null,
            };
            if (required is null || !required.IsAssignableFrom(type))
            {
                throw new PluginLoadException("The entry type does not implement the declared extension '" + extension + "'.");
            }
        }

        var plugin = (IArchiveXPlugin)Activator.CreateInstance(type)!;
        _granted = new HashSet<string>(request.Granted, StringComparer.Ordinal);
        await plugin.InitializeAsync(new Context(request.PluginId, request.PluginVersion, request.HostContract, _granted, request.DataDirectory), ct).ConfigureAwait(false);
        _plugin = plugin;
        _classifier = request.Extensions.Contains(PluginExtensionTypes.MetadataClassifier) ? plugin as IMetadataClassifier : null;
        _exporter = request.Extensions.Contains(PluginExtensionTypes.MetadataExporter) ? plugin as IMetadataExporter : null;
    }

    private static CatalogItem[] ToItems(ItemsRequest request)
    {
        var items = new CatalogItem[request.Items.Length];
        for (var i = 0; i < items.Length; i++)
        {
            var d = request.Items[i];
            items[i] = new CatalogItem(d.Id, d.Name, d.Extension, d.Kind, d.Size, DateTimeOffset.FromUnixTimeMilliseconds(d.AddedUtcMs),
                DateTimeOffset.FromUnixTimeMilliseconds(d.ModifiedUtcMs), d.Favorite, d.Tags);
        }

        return items;
    }

    private async Task DisposePluginAsync()
    {
        if (_plugin is { } plugin)
        {
            _plugin = null;
            try
            {
                await plugin.DisposeAsync().ConfigureAwait(false);
            }
#pragma warning disable CA1031 // A failing dispose must not change how the session ends.
            catch (Exception)
#pragma warning restore CA1031
            {
            }
        }
    }

    private Task RespondAsync(PluginFrame frame, byte[] payload) =>
        PluginFrames.WriteAsync(_output, (ushort)((ushort)frame.Operation | PluginFrames.ResponseFlag), frame.RequestId, payload, CancellationToken.None);

    private Task ErrorAsync(PluginFrame frame, ErrorResponse error) =>
        PluginFrames.WriteAsync(_output, PluginFrames.ErrorResponse, frame.RequestId, PluginFrames.Serialize(error with { Message = Shorten(error.Message) }), CancellationToken.None);

    private static string? Shorten(string? text) => text is null ? null : text.Length <= 512 ? text : text[..512];

    private sealed record Context(string PluginId, string PluginVersion, string HostContractVersion, IReadOnlySet<string> GrantedPermissions, string DataDirectory) : IPluginContext;
}

/// <summary>The plugin could not be loaded as declared.</summary>
internal sealed class PluginLoadException : Exception
{
    public PluginLoadException()
    {
    }

    public PluginLoadException(string message)
        : base(message)
    {
    }

    public PluginLoadException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary>
/// Resolves a plugin's own dependencies from its folder only. The SDK assembly always comes from the host (one shared identity), so a
/// package cannot substitute its own copy of the contract types.
/// </summary>
internal sealed class PluginLoadContext(string directory) : AssemblyLoadContext("plugin", isCollectible: false)
{
    private const string Sdk = "ArchiveX.Plugin.Abstractions";

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        if (string.Equals(assemblyName.Name, Sdk, StringComparison.OrdinalIgnoreCase) || assemblyName.Name is null)
        {
            return null;
        }

        var candidate = Path.Combine(directory, assemblyName.Name + ".dll");
        return File.Exists(candidate) ? LoadFromAssemblyPath(candidate) : null;
    }

    protected override nint LoadUnmanagedDll(string unmanagedDllName) => 0; // native code only from the system search path rules (no package DLLs by name)
}
