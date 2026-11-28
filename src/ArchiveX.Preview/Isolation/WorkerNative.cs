using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ArchiveX.Preview.Isolation;

/// <summary>Win32 APIs for starting and containing the decoder worker (Phase 13.1). Windows only.</summary>
internal static class NativeMethods
{
    public const uint StartfUseStdHandles = 0x100;
    public const uint ExtendedStartupInfoPresent = 0x0008_0000;
    public const uint CreateUnicodeEnvironment = 0x0000_0400;
    public const uint DuplicateSameAccess = 0x2;
    public const uint HandleFlagInherit = 0x1;
    public const uint GenericRead = 0x8000_0000;
    public const uint Synchronize = 0x0010_0000;
    public const uint FileReadAttributes = 0x0080;
    public const uint FileReadData = 0x0001;

    public static readonly nint ProcThreadAttributeHandleList = 0x0002_0002;
    public static readonly nint ProcThreadAttributeChildProcessPolicy = 0x0002_000E;
    public static readonly nint ProcThreadAttributeJobList = 0x0002_000D;
    public static readonly nint ProcThreadAttributeMitigationPolicy = 0x0002_0007;

    public const int ChildProcessRestricted = 0x01;

    // PROCESS_CREATION_MITIGATION_POLICY_* (first DWORD64)
    public const ulong MitigationExtensionPointDisable = 0x1UL << 32;
    public const ulong MitigationImageLoadNoRemote = 0x1UL << 52;

    public const int JobObjectExtendedLimitInformation = 9;
    public const int JobObjectBasicUiRestrictions = 4;
    public const uint JobLimitProcessMemory = 0x0000_0100;
    public const uint JobLimitDieOnUnhandledException = 0x0000_0400;
    public const uint JobLimitKillOnJobClose = 0x0000_2000;
    public const uint JobLimitActiveProcess = 0x0000_0008;
    // JOB_OBJECT_UILIMIT_*: clipboard (read 0x2, write 0x4), system parameters 0x8, display settings 0x10, global atoms 0x20, logoff 0x80.
    // DESKTOP (0x40) and HANDLES (0x1) are not set: with them user32 cannot initialize (the worker died with 0xC0000142).
    public const uint UiLimits = 0x2 | 0x4 | 0x8 | 0x10 | 0x20 | 0x80;

    public const int TokenIntegrityLevel = 25;
    public const uint SeGroupIntegrity = 0x20;
    public const int WinLowLabelSid = 66;
    public const uint TokenDuplicate = 0x0002, TokenQuery = 0x0008, TokenAssignPrimary = 0x0001, TokenAdjustDefault = 0x0080;
    public const int SecurityImpersonation = 2;
    public const int TokenPrimary = 1;

    [StructLayout(LayoutKind.Sequential)]
    public struct SecurityAttributes
    {
        public int Length;
        public nint SecurityDescriptor;
        public int InheritHandle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct StartupInfo
    {
        public int Cb;
        public nint Reserved;
        public nint Desktop;
        public nint Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute;
        public uint Flags;
        public short ShowWindow;
        public short Reserved2Count;
        public nint Reserved2;
        public nint StdInput;
        public nint StdOutput;
        public nint StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct StartupInfoEx
    {
        public StartupInfo StartupInfo;
        public nint AttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ProcessInformation
    {
        public nint Process;
        public nint Thread;
        public int ProcessId;
        public int ThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct JobBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct IoCounters
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct JobExtendedLimitInformation
    {
        public JobBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SidAndAttributes
    {
        public nint Sid;
        public uint Attributes;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CreatePipe(out SafeFileHandle readPipe, out SafeFileHandle writePipe, ref SecurityAttributes attributes, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetHandleInformation(SafeHandle handle, uint mask, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool UpdateProcThreadAttribute(nint list, uint flags, nint attribute, nint value, nint size, nint previous, nint returnSize);

    [DllImport("kernel32.dll")]
    public static extern void DeleteProcThreadAttributeList(nint list);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CreateProcessW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CreateProcess(string? application, char[] commandLine, nint processAttributes, nint threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags, nint environment, string? directory, ref StartupInfoEx startup, out ProcessInformation info);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CreateProcessAsUserW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CreateProcessAsUser(SafeAccessTokenHandle token, string? application, char[] commandLine, nint processAttributes,
        nint threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags, nint environment, string? directory, ref StartupInfoEx startup,
        out ProcessInformation info);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CreateJobObjectW")]
    public static extern SafeFileHandle CreateJobObject(nint attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref JobExtendedLimitInformation info, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref uint uiRestrictions, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool QueryInformationJobObject(SafeFileHandle job, int infoClass, out JobExtendedLimitInformation info, int length, nint returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DuplicateHandle(nint sourceProcess, SafeHandle sourceHandle, SafeProcessHandle targetProcess, out nint targetHandle,
        uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint options);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DuplicateHandle(SafeProcessHandle sourceProcess, nint sourceHandle, nint targetProcess, out nint targetHandle,
        uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint options);

    [DllImport("kernel32.dll")]
    public static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern uint ResumeThread(nint thread);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CloseHandle(nint handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint exitCode);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool OpenProcessToken(nint process, uint access, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DuplicateTokenEx(SafeAccessTokenHandle existing, uint access, nint attributes, int impersonationLevel, int tokenType,
        out SafeAccessTokenHandle newToken);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetTokenInformation(SafeAccessTokenHandle token, int infoClass, ref SidAndAttributes info, int length);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CreateWellKnownSid(int sidType, nint domainSid, nint sid, ref int size);

    [DllImport("advapi32.dll")]
    public static extern int GetLengthSid(nint sid);

    /// <summary>WER_FAULT_REPORTING_FLAG_NOHEAP: a crash report of this process leaves the heap out of its dump.</summary>
    public const uint WerNoHeap = 0x1;

    /// <summary>WER_FAULT_REPORTING_FLAG_QUEUE: a crash report of this process is queued instead of being processed while it waits.</summary>
    public const uint WerQueue = 0x2;

    /// <summary>Per-process Windows Error Reporting options (this process only; no system or user setting changes).</summary>
    [DllImport("kernel32.dll")]
    public static extern int WerSetFlags(uint flags);

    public static Win32Exception LastError(string what) => new(Marshal.GetLastPInvokeError(), what);
}
