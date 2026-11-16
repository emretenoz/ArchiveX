using System.Diagnostics;

namespace ArchiveX.Integration.Tests.Release;

/// <summary>Runs repository PowerShell scripts in a separate Windows PowerShell 5.1 process (what release machines have).</summary>
internal static class PowerShellRunner
{
    public static readonly string ScriptsRoot = Path.Combine(RepositoryLayout.Root, "scripts", "release");

    public sealed record Result(int ExitCode, string Output);

    public static Result RunScript(string scriptName, params string[] arguments)
    {
        var start = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(ScriptsRoot, scriptName) })
        {
            start.ArgumentList.Add(a);
        }

        foreach (var a in arguments)
        {
            start.ArgumentList.Add(a);
        }

        return Run(start);
    }

    /// <summary>Imports the release module and runs <paramref name="command"/>; a thrown error gives exit code 1.</summary>
    public static Result RunWithModule(string command)
    {
        var module = Path.Combine(ScriptsRoot, "ArchiveX.Release.psm1").Replace("'", "''", StringComparison.Ordinal);
        var script = $"$ErrorActionPreference='Stop'; try {{ Import-Module '{module}' -Force; {command}; exit 0 }} catch {{ Write-Output ('ERROR: ' + $_.Exception.Message); exit 1 }}";
        var start = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", script })
        {
            start.ArgumentList.Add(a);
        }

        return Run(start);
    }

    private static Result Run(ProcessStartInfo start)
    {
        using var process = Process.Start(start) ?? throw new InvalidOperationException("powershell.exe did not start.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(TimeSpan.FromMinutes(3)))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("PowerShell script did not finish within 3 minutes.");
        }

        return new Result(process.ExitCode, stdout.Result + stderr.Result);
    }
}
