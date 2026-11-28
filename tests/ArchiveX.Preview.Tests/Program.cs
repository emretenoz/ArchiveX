using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ArchiveX.Preview.Tests;

/// <summary>
/// Entry point of the Preview test host (replaces xUnit's generated one; ADR-149).
/// </summary>
/// <remarks>
/// When the in-process PDF renderer was used, Windows.Data.Pdf.dll's process-detach code can create a
/// Direct3D device under the loader lock during <c>ExitProcess</c>; DXGI then raises 0x87A and the host
/// ends with exit code 2170 after every test passed (docs/PROGRESS.md, "Preview test-host teardown
/// crash"). In that case only, the host ends itself with <c>TerminateProcess</c> once the test run has
/// finished and its output is flushed, which skips the DLL unload and keeps the run's exit code.
/// </remarks>
internal static class Program
{
    public static int Main(string[] args)
    {
        int exitCode = args.Any(arg => arg is "--server" or "--internal-msbuild-node")
            ? Xunit.MicrosoftTestingPlatform.TestPlatformTestFramework
                .RunAsync(args, SelfRegisteredExtensions.AddSelfRegisteredExtensions).GetAwaiter().GetResult()
            : Xunit.Runner.InProc.SystemConsole.ConsoleRunner.Run(args).GetAwaiter().GetResult();

        if (WindowsPdfLoaded())
        {
            Console.Out.Flush();
            Console.Error.Flush();
            _ = NativeMethods.TerminateProcess(NativeMethods.GetCurrentProcess(), unchecked((uint)exitCode));
        }

        return exitCode;
    }

    private static bool WindowsPdfLoaded()
    {
        using var self = Process.GetCurrentProcess();
        foreach (ProcessModule module in self.Modules)
        {
            using (module)
            {
                if (string.Equals(module.ModuleName, "Windows.Data.Pdf.dll", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static class NativeMethods
    {
        [DllImport("kernel32.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern nint GetCurrentProcess();

        [DllImport("kernel32.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int TerminateProcess(nint process, uint exitCode);
    }
}
