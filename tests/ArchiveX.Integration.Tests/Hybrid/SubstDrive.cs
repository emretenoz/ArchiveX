using System.Runtime.InteropServices;

namespace ArchiveX.Integration.Tests.Hybrid;

/// <summary>
/// Phase 15 test helper: a <c>subst</c>-style drive letter (DefineDosDevice) pointing at a disposable folder under %TEMP%. The mapping
/// lives in this logon session only (not system-wide), uses a letter no drive has, refuses targets outside the test folder and is
/// removed on dispose. This is how drive-letter changes and "same folder under two path forms" are tested without touching a real
/// device.
/// </summary>
internal sealed class SubstDrive : IDisposable
{
    private const uint RemoveDefinition = 0x2;
    private const uint ExactMatchOnRemove = 0x4;

    private readonly string _device;
    private readonly string _target;
    private bool _removed;

    private SubstDrive(char letter, string target)
    {
        Letter = letter;
        _device = letter + ":";
        _target = target;
    }

    public char Letter { get; }

    public string Root => Letter + @":\";

    public static string? SkipReason { get; private set; }

    /// <summary>Maps a free letter to <paramref name="target"/>, or returns null (with <see cref="SkipReason"/>) when none is free.</summary>
    public static SubstDrive? Create(string target, char? avoid = null)
    {
        var full = Path.GetFullPath(target);
        var testRoot = Path.Combine(Path.GetTempPath(), "ArchiveX.Tests");
        if (!full.StartsWith(testRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("SubstDrive only maps folders below %TEMP%\\ArchiveX.Tests.");
        }

        var used = new HashSet<char>(DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])));
        for (var c = 'Z'; c >= 'M'; c--)
        {
            if (used.Contains(c) || c == avoid)
            {
                continue;
            }

            if (DefineDosDevice(0, c + ":", full))
            {
                return new SubstDrive(c, full);
            }
        }

        SkipReason = "No free drive letter could be mapped with DefineDosDevice in this session.";
        return null;
    }

    /// <summary>Removes the mapping now (the "drive" disappears).</summary>
    public void Remove()
    {
        if (!_removed)
        {
            _removed = true;
            DefineDosDevice(RemoveDefinition | ExactMatchOnRemove, _device, _target);
        }
    }

    public void Dispose() => Remove();

    [DllImport("kernel32.dll", EntryPoint = "DefineDosDeviceW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DefineDosDevice(uint flags, string deviceName, string? targetPath);
}
