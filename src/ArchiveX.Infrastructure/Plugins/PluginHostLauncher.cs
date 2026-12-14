using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Plugins;
using ArchiveX.Plugin;
using ArchiveX.Plugins.Protocol;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace ArchiveX.Infrastructure.Plugins;

public sealed record PluginHostOptions
{
    /// <summary>Folder that holds ArchiveX.PluginHost.exe (next to ArchiveX.exe, or the test output).</summary>
    public string HostDirectory { get; init; } = AppContext.BaseDirectory;

    /// <summary>Committed memory per host process (job object limit).</summary>
    public long ProcessMemoryLimit { get; init; } = 512L * 1024 * 1024;
}

/// <summary>
/// Starts plugin hosts (ADR-130/131): a private copy of the public host binaries under <c>plugins\runtime\&lt;hash&gt;</c> (readable by
/// AppContainers; the application folder of an installed MSIX cannot be granted to them), started suspended in the plugin's AppContainer
/// with no capabilities, child processes blocked, extension-point DLLs and remote image loads disabled, exactly three inherited handles,
/// a minimal environment, then placed in a job object (kill on close, memory limit, UI limits) and resumed. Pipes are anonymous: no other
/// process can connect.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class PluginHostLauncher : IPluginHostLauncher, IDisposable
{
    internal static readonly string[] HostFiles =
        ["ArchiveX.PluginHost.exe", "ArchiveX.PluginHost.dll", "ArchiveX.PluginHost.runtimeconfig.json", "ArchiveX.PluginHost.deps.json", "ArchiveX.Plugin.Abstractions.dll"];

    private readonly AppContainerPluginSandbox _sandbox;
    private readonly PluginHostOptions _options;
    private readonly PluginLayout _layout;
    private readonly ILogger<PluginHostLauncher> _logger;
    private readonly Lock _jobLock = new();
    private readonly SemaphoreSlim _runtimeLock = new(1, 1);
    private HostJob? _job;
    private string? _runtime;

    public PluginHostLauncher(IAppPaths paths, AppContainerPluginSandbox sandbox, PluginHostOptions options, ILogger<PluginHostLauncher> logger)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _sandbox = sandbox;
        _options = options;
        _layout = PluginLayout.For(paths.Root);
        _logger = logger;
    }

    public async Task<IPluginHostSession> StartAsync(PluginLaunch launch, PluginDeadlines deadlines, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(launch);
        ArgumentNullException.ThrowIfNull(deadlines);
        var runtime = await EnsureRuntimeAsync(cancellationToken).ConfigureAwait(false);
        HostJob job;
        lock (_jobLock)
        {
            job = _job ??= new HostJob(_options.ProcessMemoryLimit, PluginService.MaxConcurrentHosts + 2);
        }

        var sid = AppContainerPluginSandbox.DeriveSid(_sandbox.ProfileName(launch.PluginId));
        PluginHostSession session;
        try
        {
            session = PluginHostSession.Start(Path.Combine(runtime, "ArchiveX.PluginHost.exe"), runtime, sid, job, _options.ProcessMemoryLimit, deadlines);
        }
        finally
        {
            AppContainerPluginSandbox.Free(sid);
        }

        try
        {
            await session.HandshakeAsync(deadlines.Start).ConfigureAwait(false);
            await session.InitializeAsync(new InitializeRequest(launch.PluginId, launch.PluginVersion, PluginContract.Version, launch.PackageFolder, launch.EntryAssembly,
                launch.EntryType, launch.DataFolder, [.. launch.Granted], [.. launch.Extensions]), cancellationToken).ConfigureAwait(false);
            return session;
        }
        catch
        {
            session.Kill();
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Copies the host binaries into the runtime folder named by their combined hash (re-checked on every start, so a modified copy is
    /// replaced) and grants ALL APPLICATION PACKAGES read/execute on that folder only.
    /// </summary>
    internal async Task<string> EnsureRuntimeAsync(CancellationToken ct)
    {
        await _runtimeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var combined = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var sources = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (var name in HostFiles)
            {
                var path = Path.Combine(_options.HostDirectory, name);
                if (!File.Exists(path))
                {
                    if (name.EndsWith(".deps.json", StringComparison.Ordinal))
                    {
                        continue; // optional: a framework-dependent host without deps.json resolves from its own folder
                    }

                    throw new PluginHostException(PluginFailureKind.HostUnavailable, "host-missing");
                }

                var hash = SHA256.HashData(await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false));
                sources[name] = hash;
                combined.AppendData(Encoding.UTF8.GetBytes(name));
                combined.AppendData(hash);
            }

            var folder = Path.Combine(_layout.Runtime, Convert.ToHexStringLower(combined.GetHashAndReset())[..16]);
            if (_runtime == folder && Matches(folder, sources))
            {
                return folder;
            }

            if (!Matches(folder, sources))
            {
                PluginPackage_TryDelete(folder);
                var temp = folder + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
                Directory.CreateDirectory(temp);
                foreach (var name in sources.Keys)
                {
                    File.Copy(Path.Combine(_options.HostDirectory, name), Path.Combine(temp, name));
                }

                AppContainerPluginSandbox.Grant(temp, AppContainerPluginSandbox.AllApplicationPackages, FileSystemRights.ReadAndExecute);
                Directory.Move(temp, folder);
                if (!Matches(folder, sources))
                {
                    throw new PluginHostException(PluginFailureKind.HostUnavailable, "host-copy");
                }
            }

            // Older runtime copies (a previous ArchiveX version) are removed; a folder in use by a running host stays until next time.
            foreach (var old in Directory.EnumerateDirectories(_layout.Runtime).Where(d => !string.Equals(d, folder, StringComparison.OrdinalIgnoreCase)))
            {
                PluginPackage_TryDelete(old);
            }

            _runtime = folder;
            return folder;
        }
        finally
        {
            _runtimeLock.Release();
        }
    }

    private static bool Matches(string folder, Dictionary<string, byte[]> sources)
    {
        if (!Directory.Exists(folder))
        {
            return false;
        }

        foreach (var (name, hash) in sources)
        {
            var path = Path.Combine(folder, name);
            if (!File.Exists(path) || !SHA256.HashData(File.ReadAllBytes(path)).AsSpan().SequenceEqual(hash))
            {
                return false;
            }
        }

        return Directory.EnumerateFiles(folder).Count() == sources.Count;
    }

    private static void PluginPackage_TryDelete(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public void Dispose()
    {
        _job?.Dispose();
        _runtimeLock.Dispose();
    }
}

/// <summary>The job object of all plugin hosts of this ArchiveX process: they die when ArchiveX ends, however it ends.</summary>
[SupportedOSPlatform("windows")]
internal sealed class HostJob : IDisposable
{
    public HostJob(long processMemoryLimit, int maxProcesses)
    {
        Handle = PluginNative.CreateJobObject(0, null);
        if (Handle.IsInvalid)
        {
            throw PluginNative.LastError("CreateJobObject");
        }

        var info = new PluginNative.JobExtendedLimitInformation
        {
            BasicLimitInformation = new PluginNative.JobBasicLimitInformation
            {
                LimitFlags = PluginNative.JobLimitKillOnJobClose | PluginNative.JobLimitDieOnUnhandledException | PluginNative.JobLimitProcessMemory | PluginNative.JobLimitActiveProcess,
                ActiveProcessLimit = (uint)maxProcesses,
            },
            ProcessMemoryLimit = (nuint)processMemoryLimit,
        };
        if (!PluginNative.SetInformationJobObject(Handle, PluginNative.JobObjectExtendedLimitInformation, ref info, Marshal.SizeOf<PluginNative.JobExtendedLimitInformation>()))
        {
            throw PluginNative.LastError("SetInformationJobObject");
        }

        var ui = PluginNative.UiLimits;
        if (!PluginNative.SetInformationJobObject(Handle, PluginNative.JobObjectBasicUiRestrictions, ref ui, sizeof(uint)))
        {
            // Check #2 (CHECK2-028): fail closed, like the limits above.
            var error = PluginNative.LastError("SetInformationJobObject(ui)");
            Handle.Dispose();
            throw error;
        }
    }

    public SafeFileHandle Handle { get; }

    public void Dispose() => Handle.Dispose();
}

/// <summary>One running plugin host and its pipes. Every answer is read with limits; any violation ends the process.</summary>
[SupportedOSPlatform("windows")]
internal sealed class PluginHostSession : IPluginHostSession
{
    private const uint KilledExitCode = 0xA17C;

    private readonly SafeProcessHandle _process;
    private readonly FileStream _toHost;
    private readonly FileStream _fromHost;
    private readonly PluginDeadlines _deadlines;
    private readonly SemaphoreSlim _call = new(1, 1);
    private readonly SemaphoreSlim _write = new(1, 1);
    private uint _nextId;
    private int _killed;

    private PluginHostSession(SafeProcessHandle process, int processId, FileStream toHost, FileStream fromHost, PluginHostRestrictions restrictions, PluginDeadlines deadlines)
    {
        _process = process;
        ProcessId = processId;
        _toHost = toHost;
        _fromHost = fromHost;
        Restrictions = restrictions;
        _deadlines = deadlines;
    }

    public int ProcessId { get; }

    public PluginHostRestrictions Restrictions { get; }

    public SafeProcessHandle ProcessHandle => _process;

    public bool IsAlive => Volatile.Read(ref _killed) == 0 && PluginNative.GetExitCodeProcess(_process, out var code) && code == PluginNative.StillActive;

    public static PluginHostSession Start(string executable, string directory, nint appContainerSid, HostJob job, long memoryLimit, PluginDeadlines deadlines)
    {
        var inheritable = new PluginNative.SecurityAttributes { Length = Marshal.SizeOf<PluginNative.SecurityAttributes>(), InheritHandle = 1 };
        if (!PluginNative.CreatePipe(out var childIn, out var parentOut, ref inheritable, 0) || !PluginNative.CreatePipe(out var parentIn, out var childOut, ref inheritable, 0))
        {
            throw new PluginHostException(PluginFailureKind.HostUnavailable, "pipe");
        }

        PluginNative.SetHandleInformation(parentOut, PluginNative.HandleFlagInherit, 0);
        PluginNative.SetHandleInformation(parentIn, PluginNative.HandleFlagInherit, 0);
        var nul = File.OpenHandle("NUL", FileMode.Open, FileAccess.Write);
        PluginNative.SetHandleInformation(nul, PluginNative.HandleFlagInherit, PluginNative.HandleFlagInherit);

        var handles = new[] { childIn.DangerousGetHandle(), childOut.DangerousGetHandle(), nul.DangerousGetHandle() };
        var handleList = GCHandle.Alloc(handles, GCHandleType.Pinned);
        var childPolicy = Marshal.AllocHGlobal(sizeof(int));
        var mitigation = Marshal.AllocHGlobal(sizeof(ulong));
        var capabilities = Marshal.AllocHGlobal(Marshal.SizeOf<PluginNative.SecurityCapabilities>());
        var environment = Marshal.StringToHGlobalUni(EnvironmentBlock(memoryLimit));
        nint attributes = 0;
        try
        {
            Marshal.WriteInt32(childPolicy, PluginNative.ChildProcessRestricted);
            Marshal.WriteInt64(mitigation, (long)(PluginNative.MitigationExtensionPointDisable | PluginNative.MitigationImageLoadNoRemote));
            // No capabilities at all: no internetClient, privateNetworkClientServer, documents, pictures, removable storage, etc.
            Marshal.StructureToPtr(new PluginNative.SecurityCapabilities { AppContainerSid = appContainerSid, Capabilities = 0, CapabilityCount = 0 }, capabilities, false);
            nint size = 0;
            PluginNative.InitializeProcThreadAttributeList(0, 4, 0, ref size);
            attributes = Marshal.AllocHGlobal(size);
            if (!PluginNative.InitializeProcThreadAttributeList(attributes, 4, 0, ref size)
                || !PluginNative.UpdateProcThreadAttribute(attributes, 0, PluginNative.ProcThreadAttributeHandleList, handleList.AddrOfPinnedObject(), nint.Size * handles.Length, 0, 0)
                || !PluginNative.UpdateProcThreadAttribute(attributes, 0, PluginNative.ProcThreadAttributeSecurityCapabilities, capabilities, Marshal.SizeOf<PluginNative.SecurityCapabilities>(), 0, 0))
            {
                throw new PluginHostException(PluginFailureKind.HostUnavailable, "attributes");
            }

            var childBlocked = PluginNative.UpdateProcThreadAttribute(attributes, 0, PluginNative.ProcThreadAttributeChildProcessPolicy, childPolicy, sizeof(int), 0, 0);
            var mitigated = PluginNative.UpdateProcThreadAttribute(attributes, 0, PluginNative.ProcThreadAttributeMitigationPolicy, mitigation, sizeof(ulong), 0, 0);
            if (!childBlocked || !mitigated)
            {
                // Check #2 (CHECK2-028): hardening fails closed — a plugin host is not started without these policies.
                throw PluginNative.LastError(childBlocked ? "ProcThreadAttributeMitigationPolicy" : "ProcThreadAttributeChildProcessPolicy");
            }

            var startup = new PluginNative.StartupInfoEx
            {
                StartupInfo = new PluginNative.StartupInfo
                {
                    Cb = Marshal.SizeOf<PluginNative.StartupInfoEx>(),
                    Flags = PluginNative.StartfUseStdHandles,
                    StdInput = childIn.DangerousGetHandle(),
                    StdOutput = childOut.DangerousGetHandle(),
                    StdError = nul.DangerousGetHandle(),
                },
                AttributeList = attributes,
            };
            // DETACHED_PROCESS: no console host (a conhost.exe would be a child process, which the policy refuses).
            var flags = PluginNative.CreateSuspended | PluginNative.ExtendedStartupInfoPresent | PluginNative.DetachedProcess | PluginNative.CreateUnicodeEnvironment;
            var command = "\"" + executable + "\" --archivex-plugin-host" + (char)0;
            if (!PluginNative.CreateProcess(executable, command.ToCharArray(), 0, 0, true, flags, environment, directory, ref startup, out var info))
            {
                throw new PluginHostException(PluginFailureKind.HostUnavailable, "start-" + Marshal.GetLastPInvokeError().ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            var process = new SafeProcessHandle(info.Process, ownsHandle: true);
            if (!PluginNative.AssignProcessToJobObject(job.Handle, process))
            {
                PluginNative.TerminateProcess(process, 1);
                PluginNative.CloseHandle(info.Thread);
                process.Dispose();
                throw new PluginHostException(PluginFailureKind.HostUnavailable, "job");
            }

            if (PluginNative.ResumeThread(info.Thread) == uint.MaxValue)
            {
                PluginNative.TerminateProcess(process, 1);
                PluginNative.CloseHandle(info.Thread);
                process.Dispose();
                throw new PluginHostException(PluginFailureKind.HostUnavailable, "resume");
            }

            PluginNative.CloseHandle(info.Thread);
            return new PluginHostSession(process, info.ProcessId, new FileStream(parentOut, FileAccess.Write, 1, isAsync: false), new FileStream(parentIn, FileAccess.Read, 1, isAsync: false),
                new PluginHostRestrictions(AppContainer: true, NoCapabilities: true, InJob: true, childBlocked, memoryLimit), deadlines);
        }
        finally
        {
            childIn.Dispose();
            childOut.Dispose();
            nul.Dispose();
            if (attributes != 0)
            {
                PluginNative.DeleteProcThreadAttributeList(attributes);
                Marshal.FreeHGlobal(attributes);
            }

            handleList.Free();
            Marshal.FreeHGlobal(childPolicy);
            Marshal.FreeHGlobal(mitigation);
            Marshal.FreeHGlobal(capabilities);
            Marshal.FreeHGlobal(environment);
        }
    }

    /// <summary>The first frame must be Hello with this protocol version and the process id Windows gave the host.</summary>
    public async Task HandshakeAsync(TimeSpan timeout)
    {
        var read = Task.Run(() => PluginFrames.ReadAsync(_fromHost, 64, op => op == (ushort)PluginOperation.Hello, CancellationToken.None));
        if (await Task.WhenAny(read, Task.Delay(timeout)).ConfigureAwait(false) != read)
        {
            Kill();
            Observe(read);
            throw new PluginHostException(PluginFailureKind.TimedOut, "start");
        }

        (ushort Operation, uint RequestId, byte[] Payload)? frame;
        try
        {
            frame = await read.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            Kill();
            throw new PluginHostException(PluginFailureKind.ProtocolViolation, "hello", ex);
        }

        if (frame is not { } f)
        {
            _ = PluginNative.WaitForSingleObject(_process, 2000);
            PluginNative.GetExitCodeProcess(_process, out var code);
            throw new PluginHostException(PluginFailureKind.Crashed, "start-exit-0x" + code.ToString("X", System.Globalization.CultureInfo.InvariantCulture));
        }

        if (f.Payload.Length != 8 || BinaryPrimitives.ReadInt32LittleEndian(f.Payload) != PluginFrames.Version
            || BinaryPrimitives.ReadInt32LittleEndian(f.Payload.AsSpan(4)) != ProcessId)
        {
            Kill();
            throw new PluginHostException(PluginFailureKind.ProtocolViolation, "hello");
        }
    }

    public async Task InitializeAsync(InitializeRequest request, CancellationToken ct)
    {
        try
        {
            await CallAsync(PluginOperation.Initialize, PluginFrames.Serialize(request), _deadlines.Initialize, ct).ConfigureAwait(false);
        }
        catch (PluginHostException ex) when (ex.Kind == PluginFailureKind.PluginError)
        {
            throw new PluginHostException(PluginFailureKind.InitializationFailed, ex.Detail, ex);
        }
    }

    public async Task<IReadOnlyList<ItemLabels>> ClassifyAsync(IReadOnlyList<CatalogItem> items, CancellationToken cancellationToken)
    {
        var payload = await CallAsync(PluginOperation.Classify, PluginFrames.Serialize(new ItemsRequest(ToDto(items))), _deadlines.Call, cancellationToken).ConfigureAwait(false);
        var response = Parse<ClassifyResponse>(payload);
        return [.. (response.Results ?? []).Select(r => r is null ? null! : new ItemLabels(r.Id, r.Labels ?? null!))];
    }

    public async Task<string> ExportBeginAsync(ExportInfo info, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(info);
        var payload = await CallAsync(PluginOperation.ExportBegin, PluginFrames.Serialize(new ExportBeginRequest(info.ItemCount, info.CreatedUtc.ToUnixTimeMilliseconds(), info.IncludesTags)),
            _deadlines.Call, cancellationToken).ConfigureAwait(false);
        return Parse<TextResponse>(payload).Text;
    }

    public async Task<string> ExportItemsAsync(IReadOnlyList<CatalogItem> items, CancellationToken cancellationToken) =>
        Parse<TextResponse>(await CallAsync(PluginOperation.ExportItems, PluginFrames.Serialize(new ItemsRequest(ToDto(items))), _deadlines.Call, cancellationToken).ConfigureAwait(false)).Text;

    public async Task<string> ExportEndAsync(CancellationToken cancellationToken) =>
        Parse<TextResponse>(await CallAsync(PluginOperation.ExportEnd, PluginFrames.Serialize(new EmptyMessage()), _deadlines.Call, cancellationToken).ConfigureAwait(false)).Text;

    private T Parse<T>(byte[] payload)
        where T : class
    {
        try
        {
            return PluginFrames.Deserialize<T>(payload);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidDataException or NotSupportedException or ArgumentException)
        {
            Kill();
            throw new PluginHostException(PluginFailureKind.ProtocolViolation, "json", ex);
        }
    }

    private static ItemDto[] ToDto(IReadOnlyList<CatalogItem> items) =>
        [.. items.Select(i => new ItemDto(i.Id, i.Name, i.Extension, i.Kind, i.SizeBytes, i.AddedUtc.ToUnixTimeMilliseconds(), i.ModifiedUtc.ToUnixTimeMilliseconds(), i.IsFavorite,
            i.Tags is null ? null : [.. i.Tags]))];

    /// <summary>
    /// One request, one answer, before <paramref name="deadline"/>. Cancellation sends Cancel and allows a short grace period; after the
    /// deadline, a grace period lapse or any protocol violation the process is ended.
    /// </summary>
    private async Task<byte[]> CallAsync(PluginOperation operation, byte[] payload, TimeSpan deadline, CancellationToken ct)
    {
        if (payload.Length > PluginFrames.MaxRequest)
        {
            throw new ArgumentException("Request too large.", nameof(payload));
        }

        await _call.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!IsAlive)
            {
                throw new PluginHostException(PluginFailureKind.Crashed, "not-running");
            }

            var id = unchecked(++_nextId);
            var expected = (ushort)((ushort)operation | PluginFrames.ResponseFlag);
            var exchange = Task.Run(async () =>
            {
                await WriteAsync((ushort)operation, id, payload).ConfigureAwait(false);
                return await PluginFrames.ReadAsync(_fromHost, PluginFrames.MaxResponse, op => op == expected || op == PluginFrames.ErrorResponse, CancellationToken.None).ConfigureAwait(false);
            }, CancellationToken.None);

            using var timeout = new CancellationTokenSource(deadline);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            var waitAll = Task.Delay(Timeout.Infinite, linked.Token);
            if (await Task.WhenAny(exchange, waitAll).ConfigureAwait(false) != exchange)
            {
                if (!timeout.IsCancellationRequested)
                {
                    // The caller cancelled: ask the plugin to stop, give it a moment, then end the process.
                    try
                    {
                        await WriteAsync((ushort)PluginOperation.Cancel, 0, PluginFrames.Serialize(new CancelRequest(id))).ConfigureAwait(false);
                    }
                    catch (IOException)
                    {
                    }

                    if (await Task.WhenAny(exchange, Task.Delay(_deadlines.CancelGrace, CancellationToken.None)).ConfigureAwait(false) != exchange)
                    {
                        Kill();
                    }

                    Observe(exchange);
                    throw new OperationCanceledException(ct);
                }

                Kill();
                Observe(exchange);
                throw new PluginHostException(PluginFailureKind.TimedOut, operation.ToString());
            }

            (ushort Operation, uint RequestId, byte[] Payload)? frame;
            try
            {
                frame = await exchange.ConfigureAwait(false);
            }
            catch (InvalidDataException ex)
            {
                Kill();
                throw new PluginHostException(PluginFailureKind.ProtocolViolation, "frame", ex);
            }
            catch (IOException ex)
            {
                Kill();
                throw new PluginHostException(Volatile.Read(ref _killed) != 0 ? PluginFailureKind.Crashed : PluginFailureKind.Crashed, "pipe", ex);
            }

            if (frame is not { } f)
            {
                Kill();
                throw new PluginHostException(PluginFailureKind.Crashed, ExitDetail());
            }

            if (f.RequestId != id)
            {
                Kill();
                throw new PluginHostException(PluginFailureKind.ProtocolViolation, "request-id");
            }

            if (f.Operation == PluginFrames.ErrorResponse)
            {
                var error = Parse<ErrorResponse>(f.Payload);
                throw error.Code switch
                {
                    PluginErrorCode.Cancelled => new OperationCanceledException(ct),
                    PluginErrorCode.LoadFailed => new PluginHostException(PluginFailureKind.LoadFailed, "load"),
                    PluginErrorCode.InvalidRequest => new PluginHostException(PluginFailureKind.ProtocolViolation, "invalid-request"),
                    _ => new PluginHostException(PluginFailureKind.PluginError, PluginService_Redact(error.ExceptionType)),
                };
            }

            return f.Payload;
        }
        finally
        {
            _call.Release();
        }
    }

    private static string PluginService_Redact(string? exceptionType)
    {
        // Only the exception type's simple name is kept (no message: it may contain anything the plugin saw).
        var name = exceptionType?.Split('.', '+').LastOrDefault() ?? "exception";
        var chars = name.Where(char.IsAsciiLetterOrDigit).Take(48).ToArray();
        return chars.Length == 0 ? "exception" : new string(chars);
    }

    private string ExitDetail()
    {
        _ = PluginNative.WaitForSingleObject(_process, 2000);
        PluginNative.GetExitCodeProcess(_process, out var code);
        return "exit-0x" + code.ToString("X", System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task WriteAsync(ushort operation, uint id, byte[] payload)
    {
        await _write.WaitAsync().ConfigureAwait(false);
        try
        {
            await PluginFrames.WriteAsync(_toHost, operation, id, payload, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _write.Release();
        }
    }

    private static void Observe(Task task) => _ = task.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);

    public void Kill()
    {
        if (Interlocked.Exchange(ref _killed, 1) == 0)
        {
            PluginNative.TerminateProcess(_process, KilledExitCode);
        }
    }

    /// <summary>Normal end: Shutdown (the plugin's DisposeAsync runs), at most 2 s, then the process is ended in any case.</summary>
    public async ValueTask DisposeAsync()
    {
        if (IsAlive && await _call.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false))
        {
            try
            {
                var shutdown = Task.Run(async () =>
                {
                    await WriteAsync((ushort)PluginOperation.Shutdown, unchecked(++_nextId), PluginFrames.Serialize(new EmptyMessage())).ConfigureAwait(false);
                    _ = await PluginFrames.ReadAsync(_fromHost, 1024, _ => true, CancellationToken.None).ConfigureAwait(false);
                });
                if (await Task.WhenAny(shutdown, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false) != shutdown)
                {
                    Kill();
                }

                Observe(shutdown);
                _ = PluginNative.WaitForSingleObject(_process, 1000);
            }
            finally
            {
                _call.Release();
            }
        }

        Kill();

        // Check #2: TerminateProcess returns before the process is gone; its loaded files (the plugin's own DLLs) stay in use until
        // the teardown finishes. Wait for it (bounded), so a removal right after a run does not find its files still held.
        _ = PluginNative.WaitForSingleObject(_process, 5000);
        _toHost.Dispose();
        _fromHost.Dispose();
        _process.Dispose();
        _call.Dispose();
        _write.Dispose();
    }

    private static string EnvironmentBlock(long memoryLimit)
    {
        // The profile variables (USERPROFILE, LOCALAPPDATA, APPDATA, TEMP, TMP) are needed: without them CreateProcess for the AppContainer
        // failed with ERROR_ENVVAR_NOT_FOUND (203). They are names only; none of those folders is granted to the container.
        string[] keep = ["SystemRoot", "windir", "SystemDrive", "USERPROFILE", "LOCALAPPDATA", "APPDATA", "TEMP", "TMP", "NUMBER_OF_PROCESSORS", "PROCESSOR_ARCHITECTURE", "ProgramFiles", "ProgramW6432", "CommonProgramFiles", "DOTNET_ROOT"];
        var values = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in keep)
        {
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } value)
            {
                values[name] = value;
            }
        }

        values["PATH"] = Environment.GetEnvironmentVariable("SystemRoot") is { } root ? Path.Combine(root, "System32") : string.Empty;
        values["DOTNET_EnableDiagnostics"] = "0"; // no debugger, profiler or EventPipe endpoint
        values["DOTNET_gcServer"] = "0";
        values["DOTNET_GCHeapHardLimit"] = (memoryLimit * 3 / 4).ToString("X", System.Globalization.CultureInfo.InvariantCulture);
        var sb = new StringBuilder();
        foreach (var (name, value) in values)
        {
            sb.Append(name).Append('=').Append(value).Append('\0');
        }

        return sb.Append('\0').ToString();
    }
}
