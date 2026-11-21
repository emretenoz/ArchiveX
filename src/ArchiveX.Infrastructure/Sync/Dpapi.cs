using System.ComponentModel;
using System.Runtime.InteropServices;

namespace ArchiveX.Infrastructure.Sync;

/// <summary>
/// Windows Data Protection API for the current user (CryptProtectData / CryptUnprotectData). Used for the device folder's secrets
/// (identity binding, LAN key pair): a copy of the data folder taken to another Windows account or computer cannot unprotect them,
/// which is how a copied identity is recognised without any hardware fingerprint (ADR-119). No custom cryptography.
/// </summary>
internal static class Dpapi
{
    private const int UiForbidden = 0x1;

    private static readonly byte[] Entropy = "ArchiveX.Device.v1"u8.ToArray();

    public static byte[] Protect(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return Run(data, protect: true) ?? throw new Win32Exception(Marshal.GetLastPInvokeError(), "The data could not be protected.");
    }

    /// <summary>Null when the data cannot be unprotected (another user or computer, or damaged).</summary>
    public static byte[]? TryUnprotect(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return Run(data, protect: false);
    }

    private static byte[]? Run(byte[] data, bool protect)
    {
        var input = GCHandle.Alloc(data, GCHandleType.Pinned);
        var entropy = GCHandle.Alloc(Entropy, GCHandleType.Pinned);
        var outBlob = default(DataBlob);
        try
        {
            var inBlob = new DataBlob { Size = data.Length, Data = input.AddrOfPinnedObject() };
            var entropyBlob = new DataBlob { Size = Entropy.Length, Data = entropy.AddrOfPinnedObject() };
            var ok = protect
                ? CryptProtectData(ref inBlob, null, ref entropyBlob, 0, 0, UiForbidden, ref outBlob)
                : CryptUnprotectData(ref inBlob, 0, ref entropyBlob, 0, 0, UiForbidden, ref outBlob);
            if (!ok)
            {
                return null;
            }

            var result = new byte[outBlob.Size];
            Marshal.Copy(outBlob.Data, result, 0, outBlob.Size);
            return result;
        }
        finally
        {
            if (outBlob.Data != 0)
            {
                Marshal.Copy(new byte[outBlob.Size], 0, outBlob.Data, outBlob.Size);
                LocalFree(outBlob.Data);
            }

            input.Free();
            entropy.Free();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public nint Data;
    }

    [DllImport("crypt32.dll", EntryPoint = "CryptProtectData", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DataBlob dataIn, string? description, ref DataBlob entropy, nint reserved, nint prompt, int flags, ref DataBlob dataOut);

    [DllImport("crypt32.dll", EntryPoint = "CryptUnprotectData", SetLastError = true, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DataBlob dataIn, nint description, ref DataBlob entropy, nint reserved, nint prompt, int flags, ref DataBlob dataOut);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint LocalFree(nint memory);
}
