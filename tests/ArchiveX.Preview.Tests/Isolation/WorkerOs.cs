using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ArchiveX.Preview.Tests.Isolation;

/// <summary>Reads a worker process's real state from Windows (not from what the worker says about itself).</summary>
internal static class WorkerOs
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x0008;
    private const int TokenIntegrityLevel = 25;

    public const int LowIntegrityRid = 0x1000;
    public const int MediumIntegrityRid = 0x2000;

    public static int IntegrityRid(int processId)
    {
        using var process = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (process.IsInvalid || !OpenProcessToken(process, TokenQuery, out var token))
        {
            throw new InvalidOperationException("Cannot open the worker's token: " + Marshal.GetLastPInvokeError());
        }

        using (token)
        {
            _ = GetTokenInformation(token, TokenIntegrityLevel, 0, 0, out var size);
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (!GetTokenInformation(token, TokenIntegrityLevel, buffer, size, out _))
                {
                    throw new InvalidOperationException("GetTokenInformation failed: " + Marshal.GetLastPInvokeError());
                }

                var sid = Marshal.ReadIntPtr(buffer);
                var count = Marshal.ReadByte(GetSidSubAuthorityCount(sid));
                return Marshal.ReadInt32(GetSidSubAuthority(sid, (uint)(count - 1)));
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }

    public static bool InAnyJob(int processId)
    {
        using var process = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        return IsProcessInJob(process, 0, out var result) && result;
    }

    public static bool IsRunning(int processId)
    {
        try
        {
            using var p = Process.GetProcessById(processId);
            return !p.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public static async Task<bool> ExitsWithinAsync(int processId, TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            if (!IsRunning(processId))
            {
                return true;
            }

            await Task.Delay(50);
        }

        return !IsRunning(processId);
    }

    /// <summary>Child processes of <paramref name="processId"/> (Toolhelp snapshot).</summary>
    public static int[] ChildrenOf(int processId) =>
        Process.GetProcesses().Where(p =>
        {
            try
            {
                return ParentOf(p.Id) == processId;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }).Select(p => p.Id).ToArray();

    private static int ParentOf(int processId)
    {
        using var process = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (process.IsInvalid)
        {
            throw new InvalidOperationException();
        }

        var info = new ProcessBasicInformation();
        return NtQueryInformationProcess(process, 0, ref info, Marshal.SizeOf<ProcessBasicInformation>(), out _) == 0
            ? (int)info.InheritedFromUniqueProcessId
            : throw new InvalidOperationException();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessBasicInformation
    {
        public nint ExitStatus;
        public nint PebBaseAddress;
        public nint AffinityMask;
        public nint BasePriority;
        public nint UniqueProcessId;
        public nint InheritedFromUniqueProcessId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int processId);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int infoClass, nint info, int length, out int returnLength);

    [DllImport("advapi32.dll")]
    private static extern nint GetSidSubAuthorityCount(nint sid);

    [DllImport("advapi32.dll")]
    private static extern nint GetSidSubAuthority(nint sid, uint index);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessInJob(SafeProcessHandle process, nint job, [MarshalAs(UnmanagedType.Bool)] out bool result);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(SafeProcessHandle process, int infoClass, ref ProcessBasicInformation info, int length, out int returnLength);
}
