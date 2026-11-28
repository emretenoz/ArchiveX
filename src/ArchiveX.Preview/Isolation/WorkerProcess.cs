using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ArchiveX.Preview.Isolation;

/// <summary>How the worker process is restricted (what was actually applied, for diagnostics and tests).</summary>
public sealed record WorkerRestrictions(bool LowIntegrity, bool ChildProcessesBlocked, bool InJob, bool MitigationsApplied);

/// <summary>
/// The job object all decoder workers of one ArchiveX process run in: they die when ArchiveX closes its handle (also when ArchiveX
/// crashes — Windows closes the handle), may not exceed a per-process memory limit, never show error dialogs and have no access to
/// the user's desktop UI objects (clipboard, other windows, display settings, logoff).
/// </summary>
internal sealed class WorkerJob : IDisposable
{
    public WorkerJob(long processMemoryLimit, int maxProcesses)
    {
        Handle = NativeMethods.CreateJobObject(0, null);
        if (Handle.IsInvalid)
        {
            throw NativeMethods.LastError("CreateJobObject");
        }

        var info = new NativeMethods.JobExtendedLimitInformation
        {
            BasicLimitInformation = new NativeMethods.JobBasicLimitInformation
            {
                LimitFlags = NativeMethods.JobLimitKillOnJobClose | NativeMethods.JobLimitDieOnUnhandledException
                    | NativeMethods.JobLimitProcessMemory | NativeMethods.JobLimitActiveProcess,
                ActiveProcessLimit = (uint)maxProcesses,
            },
            ProcessMemoryLimit = (nuint)processMemoryLimit,
        };
        if (!NativeMethods.SetInformationJobObject(Handle, NativeMethods.JobObjectExtendedLimitInformation, ref info, Marshal.SizeOf<NativeMethods.JobExtendedLimitInformation>()))
        {
            throw NativeMethods.LastError("SetInformationJobObject(limits)");
        }

        var ui = NativeMethods.UiLimits;
        UiRestricted = NativeMethods.SetInformationJobObject(Handle, NativeMethods.JobObjectBasicUiRestrictions, ref ui, sizeof(uint));
        if (!UiRestricted)
        {
            // Check #2 (CHECK2-028): hardening fails closed — a job without its UI limits is not used for untrusted decoders.
            var error = NativeMethods.LastError("SetInformationJobObject(ui)");
            Handle.Dispose();
            throw error;
        }
    }

    public SafeFileHandle Handle { get; }

    public bool UiRestricted { get; }

    public long PeakProcessMemory =>
        NativeMethods.QueryInformationJobObject(Handle, NativeMethods.JobObjectExtendedLimitInformation, out var info, Marshal.SizeOf<NativeMethods.JobExtendedLimitInformation>(), 0)
            ? (long)info.PeakProcessMemoryUsed
            : -1;

    public void Dispose() => Handle.Dispose();
}

/// <summary>
/// One running decoder worker. Started suspended, placed in the <see cref="WorkerJob"/>, then resumed; it inherits exactly three
/// handles (both ends of its anonymous pipes and a NUL error stream) and nothing else, so no other process can talk to it or
/// pretend to be it. Child processes are blocked; integrity is lowered to Low when Windows allows it. A request is answered or the
/// process is ended: a native decoder that hangs cannot be cancelled any other way.
/// </summary>
internal sealed class WorkerProcess : IDisposable
{
    private readonly SafeProcessHandle _process;
    private readonly FileStream _toWorker;
    private readonly FileStream _fromWorker;
    private uint _nextId;
    private int _killed;

    private WorkerProcess(SafeProcessHandle process, int id, FileStream toWorker, FileStream fromWorker, WorkerRestrictions restrictions)
    {
        _process = process;
        ProcessId = id;
        _toWorker = toWorker;
        _fromWorker = fromWorker;
        Restrictions = restrictions;
    }

    public int ProcessId { get; }

    public WorkerRestrictions Restrictions { get; }

    public SafeProcessHandle ProcessHandle => _process;

    public DateTime LastUsedUtc { get; set; } = DateTime.UtcNow;

    public bool IsAlive => Volatile.Read(ref _killed) == 0 && NativeMethods.GetExitCodeProcess(_process, out var code) && code == 259; // STILL_ACTIVE

    public static async Task<WorkerProcess> StartAsync(string executable, WorkerJob job, bool lowIntegrity, TimeSpan startTimeout)
    {
        var inheritable = new NativeMethods.SecurityAttributes { Length = Marshal.SizeOf<NativeMethods.SecurityAttributes>(), InheritHandle = 1 };
        if (!NativeMethods.CreatePipe(out var childIn, out var parentOut, ref inheritable, 0)
            || !NativeMethods.CreatePipe(out var parentIn, out var childOut, ref inheritable, 0))
        {
            throw NativeMethods.LastError("CreatePipe");
        }

        // Only the child's ends may be inherited; the parent's ends stay private.
        NativeMethods.SetHandleInformation(parentOut, NativeMethods.HandleFlagInherit, 0);
        NativeMethods.SetHandleInformation(parentIn, NativeMethods.HandleFlagInherit, 0);
        var nul = File.OpenHandle("NUL", FileMode.Open, FileAccess.Write);
        NativeMethods.SetHandleInformation(nul, NativeMethods.HandleFlagInherit, NativeMethods.HandleFlagInherit);

        var handles = new[] { childIn.DangerousGetHandle(), childOut.DangerousGetHandle(), nul.DangerousGetHandle() };
        var handleList = GCHandle.Alloc(handles, GCHandleType.Pinned);
        var childPolicy = Marshal.AllocHGlobal(sizeof(int));
        var mitigation = Marshal.AllocHGlobal(sizeof(ulong));
        var environment = Marshal.StringToHGlobalUni(EnvironmentBlock());
        nint attributes = 0;
        SafeAccessTokenHandle? token = null;
        try
        {
            Marshal.WriteInt32(childPolicy, NativeMethods.ChildProcessRestricted);
            Marshal.WriteInt64(mitigation, (long)(NativeMethods.MitigationExtensionPointDisable | NativeMethods.MitigationImageLoadNoRemote));
            nint size = 0;
            NativeMethods.InitializeProcThreadAttributeList(0, 3, 0, ref size);
            attributes = Marshal.AllocHGlobal(size);
            if (!NativeMethods.InitializeProcThreadAttributeList(attributes, 3, 0, ref size)
                || !NativeMethods.UpdateProcThreadAttribute(attributes, 0, NativeMethods.ProcThreadAttributeHandleList, handleList.AddrOfPinnedObject(), nint.Size * handles.Length, 0, 0))
            {
                throw NativeMethods.LastError("ProcThreadAttributeList");
            }

            var childBlocked = NativeMethods.UpdateProcThreadAttribute(attributes, 0, NativeMethods.ProcThreadAttributeChildProcessPolicy, childPolicy, sizeof(int), 0, 0);
            var mitigated = NativeMethods.UpdateProcThreadAttribute(attributes, 0, NativeMethods.ProcThreadAttributeMitigationPolicy, mitigation, sizeof(ulong), 0, 0);
            if (!childBlocked || !mitigated)
            {
                // Check #2 (CHECK2-028): the child-process block and the mitigation policy are not optional for an untrusted decoder.
                throw NativeMethods.LastError(childBlocked ? "ProcThreadAttributeMitigationPolicy" : "ProcThreadAttributeChildProcessPolicy");
            }

            var startup = new NativeMethods.StartupInfoEx
            {
                StartupInfo = new NativeMethods.StartupInfo
                {
                    Cb = Marshal.SizeOf<NativeMethods.StartupInfoEx>(),
                    Flags = NativeMethods.StartfUseStdHandles,
                    StdInput = childIn.DangerousGetHandle(),
                    StdOutput = childOut.DangerousGetHandle(),
                    StdError = nul.DangerousGetHandle(),
                },
                AttributeList = attributes,
            };
            const uint CreateSuspended = 0x4;
            // DETACHED_PROCESS: no console, so Windows starts no conhost.exe for the worker (a console host is a child process, which the
            // child-process policy refuses: with CREATE_NO_WINDOW the worker died with 0xC0000142). Standard handles are the pipes.
            const uint DetachedProcess = 0x8;
            var flags = CreateSuspended | NativeMethods.ExtendedStartupInfoPresent | DetachedProcess | NativeMethods.CreateUnicodeEnvironment;
            var commandText = "\"" + executable + "\" --archivex-media-worker" + (char)0;
            var directory = Path.GetDirectoryName(executable);
            NativeMethods.ProcessInformation info;
            var low = false;
            if (lowIntegrity)
            {
                // Check #2 (CHECK2-012): low integrity is the barrier between a decoder and the user's files. It used to fall back to the
                // user's own level without a word; now a worker that cannot be lowered is not started (thumbnails and media facts then
                // report "decoder unavailable", which is retried later and never cached as "not supported").
                token = (SimulateLowIntegrityFailure ? null : LowIntegrityToken())
                    ?? throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), "The decoder worker could not be given low integrity; it was not started.");
                if (!NativeMethods.CreateProcessAsUser(token, executable, commandText.ToCharArray(), 0, 0, true, flags, environment, directory, ref startup, out info))
                {
                    throw NativeMethods.LastError("CreateProcessAsUser(" + Path.GetFileName(executable) + ", low integrity)");
                }

                low = true;
            }
            else if (!NativeMethods.CreateProcess(executable, commandText.ToCharArray(), 0, 0, true, flags, environment, directory,
                         ref startup, out info))
            {
                throw NativeMethods.LastError("CreateProcess(" + Path.GetFileName(executable) + ")");
            }

            var process = new SafeProcessHandle(info.Process, ownsHandle: true);
            if (!NativeMethods.AssignProcessToJobObject(job.Handle, process))
            {
                var error = NativeMethods.LastError("AssignProcessToJobObject");
                NativeMethods.TerminateProcess(process, 1);
                NativeMethods.CloseHandle(info.Thread);
                process.Dispose();
                throw error;
            }

            if (NativeMethods.ResumeThread(info.Thread) == uint.MaxValue)
            {
                NativeMethods.TerminateProcess(process, 1);
                NativeMethods.CloseHandle(info.Thread);
                process.Dispose();
                throw NativeMethods.LastError("ResumeThread");
            }

            NativeMethods.CloseHandle(info.Thread);

            var worker = new WorkerProcess(process, info.ProcessId,
                new FileStream(parentOut, FileAccess.Write, 1, isAsync: false),
                new FileStream(parentIn, FileAccess.Read, 1, isAsync: false),
                new WorkerRestrictions(low, childBlocked, InJob: true, mitigated));
            // The parent must not keep the child's pipe ends: otherwise a worker that dies is never seen as "ended" (no end of stream).
            childIn.Dispose();
            childOut.Dispose();
            try
            {
                await worker.HandshakeAsync(startTimeout).ConfigureAwait(false);
                return worker;
            }
            catch
            {
                worker.Kill();
                worker.Dispose();
                throw;
            }
        }
        finally
        {
            // The child has its own copies now (or never started); the parent's copies of the child ends are closed.
            childIn.Dispose();
            childOut.Dispose();
            nul.Dispose();
            token?.Dispose();
            if (attributes != 0)
            {
                NativeMethods.DeleteProcThreadAttributeList(attributes);
                Marshal.FreeHGlobal(attributes);
            }

            handleList.Free();
            Marshal.FreeHGlobal(childPolicy);
            Marshal.FreeHGlobal(mitigation);
            Marshal.FreeHGlobal(environment);
        }
    }

    /// <summary>The first frame must be Hello with this protocol version and the process id Windows gave the child.</summary>
    private async Task HandshakeAsync(TimeSpan timeout)
    {
        var read = Task.Run(() => WorkerProtocol.ReadFrameAsync(_fromWorker, 64, CancellationToken.None));
        if (await Task.WhenAny(read, Task.Delay(timeout)).ConfigureAwait(false) != read)
        {
            NativeMethods.GetExitCodeProcess(_process, out var state);
            throw new TimeoutException($"The decoder worker did not start in time (state 0x{state:X}).");
        }

        var received = await read.ConfigureAwait(false);
        if (received is not { } frame)
        {
            _ = NativeMethods.WaitForSingleObject(_process, 2000);
            NativeMethods.GetExitCodeProcess(_process, out var code);
            throw new WorkerCrashedException($"The decoder worker ended during start-up (exit 0x{code:X}).");
        }

        if (frame.Operation != (ushort)WorkerOperation.Hello || frame.Payload.Length != 8
            || BinaryPrimitives.ReadInt32LittleEndian(frame.Payload) != WorkerProtocol.Version
            || BinaryPrimitives.ReadInt32LittleEndian(frame.Payload.AsSpan(4)) != ProcessId)
        {
            throw new WorkerProtocolException("The decoder worker did not identify itself correctly.");
        }
    }

    /// <summary>
    /// Sends one request and waits for its answer until <paramref name="deadline"/>; after that (or a protocol violation) the
    /// process is ended. Returns the answer's operation and payload.
    /// </summary>
    public async Task<(ushort Operation, byte[] Payload)> SendAsync(ushort operation, byte[] payload, TimeSpan deadline, int maxResponse)
    {
        var id = unchecked(++_nextId);
        var exchange = Task.Run(async () =>
        {
            await WorkerProtocol.WriteFrameAsync(_toWorker, operation, id, payload, CancellationToken.None).ConfigureAwait(false);
            return await WorkerProtocol.ReadFrameAsync(_fromWorker, maxResponse, CancellationToken.None).ConfigureAwait(false);
        });
        if (await Task.WhenAny(exchange, Task.Delay(deadline)).ConfigureAwait(false) != exchange)
        {
            Kill();
            _ = exchange.ContinueWith(t => _ = t.Exception, TaskScheduler.Default); // observe the read that fails once the pipe breaks
            throw new TimeoutException("The decoder worker did not answer in time and was ended.");
        }

        (ushort Operation, uint RequestId, byte[] Payload)? frame;
        try
        {
            frame = await exchange.ConfigureAwait(false);
        }
        catch (IOException ex) when (ex is not WorkerProtocolException)
        {
            Kill();
            throw new WorkerCrashedException("The decoder worker ended while working on this file.", ex);
        }
        catch (WorkerProtocolException)
        {
            Kill();
            throw;
        }

        if (frame is not { } f)
        {
            Kill();
            throw new WorkerCrashedException("The decoder worker ended while working on this file.");
        }

        if (f.RequestId != id || (f.Operation != (operation | WorkerProtocol.ResponseFlag) && f.Operation != WorkerProtocol.ErrorResponse))
        {
            Kill();
            throw new WorkerProtocolException("The decoder worker answered a different request.");
        }

        LastUsedUtc = DateTime.UtcNow;
        return (f.Operation, f.Payload);
    }

    /// <summary>Duplicates a file handle into the worker (read access only); the worker closes its copy after the request.</summary>
    public long ShareFile(SafeFileHandle file)
    {
        if (!NativeMethods.DuplicateHandle(NativeMethods.GetCurrentProcess(), file, _process, out var target,
                NativeMethods.GenericRead | NativeMethods.Synchronize | NativeMethods.FileReadAttributes, false, 0))
        {
            throw NativeMethods.LastError("DuplicateHandle");
        }

        return target;
    }

    public void Kill()
    {
        if (Interlocked.Exchange(ref _killed, 1) == 0)
        {
            NativeMethods.TerminateProcess(_process, 0xDEC0);
        }
    }

    /// <summary>Closes the pipes (a healthy worker then exits by itself) and the process handle.</summary>
    public void Dispose()
    {
        _toWorker.Dispose();
        _fromWorker.Dispose();
        _process.Dispose();
    }

    /// <summary>A small, explicit environment: no ArchiveX settings, no diagnostics endpoint (no debugger or profiler attach).</summary>
    private static string EnvironmentBlock()
    {
        string[] keep = ["SystemRoot", "windir", "SystemDrive", "TEMP", "TMP", "PATH", "NUMBER_OF_PROCESSORS", "PROCESSOR_ARCHITECTURE",
            "USERPROFILE", "LOCALAPPDATA", "APPDATA", "ProgramData", "ProgramFiles", "ProgramFiles(x86)", "CommonProgramFiles", "DOTNET_ROOT"];
        var values = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in keep)
        {
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } value)
            {
                values[name] = value;
            }
        }

        values["DOTNET_EnableDiagnostics"] = "0";
        values["DOTNET_gcServer"] = "0";
        var sb = new StringBuilder();
        foreach (var (name, value) in values)
        {
            sb.Append(name).Append('=').Append(value).Append('\0');
        }

        return sb.Append('\0').ToString();
    }

    /// <summary>A primary copy of ArchiveX's own token with the Low mandatory label; null when Windows refuses.</summary>
    private static readonly AsyncLocal<bool> SimulateLowIntegrityFailureFlow = new();

    /// <summary>Test seam (CHECK2-012): in the calling async flow only, behave as if the low-integrity token could not be made.</summary>
    internal static bool SimulateLowIntegrityFailure
    {
        get => SimulateLowIntegrityFailureFlow.Value;
        set => SimulateLowIntegrityFailureFlow.Value = value;
    }

    private static SafeAccessTokenHandle? LowIntegrityToken()
    {
        if (!NativeMethods.OpenProcessToken(NativeMethods.GetCurrentProcess(),
                NativeMethods.TokenDuplicate | NativeMethods.TokenQuery | NativeMethods.TokenAssignPrimary | NativeMethods.TokenAdjustDefault, out var own))
        {
            return null;
        }

        using (own)
        {
            if (!NativeMethods.DuplicateTokenEx(own, NativeMethods.TokenDuplicate | NativeMethods.TokenQuery | NativeMethods.TokenAssignPrimary | NativeMethods.TokenAdjustDefault,
                    0, NativeMethods.SecurityImpersonation, NativeMethods.TokenPrimary, out var token))
            {
                return null;
            }

            var sidSize = 68;
            var sid = Marshal.AllocHGlobal(sidSize);
            try
            {
                if (!NativeMethods.CreateWellKnownSid(NativeMethods.WinLowLabelSid, 0, sid, ref sidSize))
                {
                    token.Dispose();
                    return null;
                }

                var label = new NativeMethods.SidAndAttributes { Sid = sid, Attributes = NativeMethods.SeGroupIntegrity };
                if (!NativeMethods.SetTokenInformation(token, NativeMethods.TokenIntegrityLevel, ref label,
                        Marshal.SizeOf<NativeMethods.SidAndAttributes>() + NativeMethods.GetLengthSid(sid)))
                {
                    token.Dispose();
                    return null;
                }

                return token;
            }
            finally
            {
                Marshal.FreeHGlobal(sid);
            }
        }
    }
}

/// <summary>The worker process ended (crashed, was killed by its job, or exited) before answering.</summary>
public sealed class WorkerCrashedException : IOException
{
    public WorkerCrashedException()
    {
    }

    public WorkerCrashedException(string message)
        : base(message)
    {
    }

    public WorkerCrashedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
