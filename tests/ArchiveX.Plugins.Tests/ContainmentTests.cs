using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using ArchiveX.Application.Plugins;
using ArchiveX.Domain.Jobs;
using ArchiveX.Plugin;
using Microsoft.Win32.SafeHandles;

namespace ArchiveX.Plugins.Tests;

/// <summary>
/// OS-enforced restrictions of the plugin host, observed from outside (the token and job are read with Windows APIs) and from inside (the
/// fault plugin probes what Windows lets it do and reports it as a label). Probes target only files and folders these tests created.
/// </summary>
[Collection(PluginProcessGroup.Name)]
public sealed class ContainmentTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<string> ProbeAsync(PluginLab lab, string mode, string argument)
    {
        await lab.SetModeAsync(mode, argument);
        var job = await lab.ClassifyAsync(PluginLab.FaultId);
        Assert.Equal(JobState.Completed, job.State);
        var item = (await lab.PluginCatalog.ReadItemsAsync(PluginItemScope.All, null, 1, false, Ct))[0];
        return (await lab.LabelsOfAsync(item.Id)).Single(l => l.PluginId == PluginLab.FaultId).Label;
    }

    private static async Task<PluginLab> FaultLabAsync()
    {
        var lab = await PluginLab.CreateAsync();
        await lab.AddItemsAsync(1);
        await lab.InstallFaultAsync("ok");
        return lab;
    }

    [Fact]
    public async Task The_host_runs_in_an_AppContainer_at_low_integrity_inside_a_job()
    {
        using var lab = await FaultLabAsync();
        await lab.SetModeAsync("hang-cooperative");
        await using var session = await lab.Plugins.OpenSessionAsync(PluginLab.FaultId, PluginExtensionTypes.MetadataClassifier, [PluginPermissions.ReadItems, PluginPermissions.WriteLabels], Ct);
        var restrictions = session.Restrictions!;
        Assert.True(restrictions.AppContainer && restrictions.NoCapabilities && restrictions.InJob && restrictions.ChildProcessesBlocked);

        using var process = Native.OpenProcess(Native.ProcessQueryLimitedInformation, false, session.ProcessId!.Value);
        Assert.False(process.IsInvalid);
        Assert.True(Native.IsProcessInJob(process, 0, out var inJob) && inJob);
        Assert.True(Native.OpenProcessToken(process, Native.TokenQuery, out var token));
        using (token)
        {
            Assert.True(Native.GetTokenInformation(token, Native.TokenIsAppContainer, out var isAppContainer, sizeof(int), out _));
            Assert.Equal(1, isAppContainer);
            var buffer = Marshal.AllocHGlobal(64);
            try
            {
                Assert.True(Native.GetTokenInformation(token, Native.TokenIntegrityLevel, buffer, 64, out _));
                var sid = Marshal.ReadIntPtr(buffer);
                var count = Marshal.ReadByte(Native.GetSidSubAuthorityCount(sid));
                var rid = Marshal.ReadInt32(Native.GetSidSubAuthority(sid, count - 1));
                Assert.True(rid <= 0x1000, $"integrity RID 0x{rid:X}"); // Low (0x1000) or below
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }

    [Fact]
    public async Task The_plugin_cannot_read_user_files_the_catalog_or_other_data_folders()
    {
        using var lab = await FaultLabAsync();
        var userFile = lab.Directory.Combine("user", "private.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(userFile)!);
        await File.WriteAllTextAsync(userFile, "synthetic personal content", Ct);
        Assert.StartsWith("probe:denied:UnauthorizedAccess", await ProbeAsync(lab, "read-file", userFile), StringComparison.Ordinal);
        Assert.StartsWith("probe:denied:UnauthorizedAccess", await ProbeAsync(lab, "read-file", lab.Library.Paths.DatabaseFile), StringComparison.Ordinal);
        Assert.StartsWith("probe:denied:UnauthorizedAccess", await ProbeAsync(lab, "list-folder", lab.Library.Paths.Root), StringComparison.Ordinal);
        Assert.StartsWith("probe:denied:UnauthorizedAccess", await ProbeAsync(lab, "read-file", lab.Layout.RegistryFile), StringComparison.Ordinal);

        // Another plugin's data folder (cross-plugin isolation is per AppContainer SID).
        await lab.InstallAndEnableClassifierAsync();
        Assert.Equal(JobState.Completed, (await lab.ClassifyAsync(PluginLab.ClassifierId)).State);
        var other = Path.Combine(lab.Layout.DataFolder(PluginLab.ClassifierId), "classifier-state.json");
        Assert.True(File.Exists(other));
        Assert.StartsWith("probe:denied:UnauthorizedAccess", await ProbeAsync(lab, "read-file", other), StringComparison.Ordinal);

        // Its own data folder works.
        await File.WriteAllTextAsync(Path.Combine(lab.Layout.DataFolder(PluginLab.FaultId), "own.txt"), "x", Ct);
        Assert.Equal("probe:ok", await ProbeAsync(lab, "read-file", Path.Combine(lab.Layout.DataFolder(PluginLab.FaultId), "own.txt")));
    }

    [Fact]
    public async Task The_plugin_cannot_write_outside_its_data_folder()
    {
        using var lab = await FaultLabAsync();
        var target = lab.Directory.Combine("written-by-plugin.txt");
        Assert.StartsWith("probe:denied:UnauthorizedAccess", await ProbeAsync(lab, "write-file", target), StringComparison.Ordinal);
        Assert.False(File.Exists(target));
        var packageFile = Path.Combine(lab.Layout.PluginPackagesFolder(PluginLab.FaultId), "x.txt");
        Assert.StartsWith("probe:denied:", await ProbeAsync(lab, "write-file", packageFile), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_plugin_has_no_network_access()
    {
        using var lab = await FaultLabAsync();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var accepted = false;
        var accept = listener.AcceptTcpClientAsync(Ct).AsTask().ContinueWith(t => accepted = t.IsCompletedSuccessfully, TaskScheduler.Default);
        var label = await ProbeAsync(lab, "connect", port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.StartsWith("probe:denied:Socket", label, StringComparison.Ordinal);
        await Task.WhenAny(accept, Task.Delay(500, Ct));
        Assert.False(accepted);
    }

    [Fact]
    public async Task The_plugin_cannot_start_processes()
    {
        using var lab = await FaultLabAsync();
        Assert.StartsWith("probe:denied:", await ProbeAsync(lab, "child-process", string.Empty), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Grants_reach_the_plugin_exactly_as_approved()
    {
        using var lab = await FaultLabAsync();
        async Task<string[]> GrantLabelsAsync()
        {
            await lab.SetModeAsync("echo-grants");
            Assert.Equal(JobState.Completed, (await lab.ClassifyAsync(PluginLab.FaultId)).State);
            var item = (await lab.PluginCatalog.ReadItemsAsync(PluginItemScope.All, null, 1, false, Ct))[0];
            return (await lab.LabelsOfAsync(item.Id)).Select(l => l.Label).Order().ToArray();
        }

        var labels = await GrantLabelsAsync();
        Assert.Equal(["grant:catalog.items.read", "grant:export.write", "grant:labels.write"], labels);
        Assert.Equal("tags:none", await ProbeAsync(lab, "echo-tags", string.Empty));
    }

    [Fact]
    public async Task An_undeclared_extension_is_refused_at_the_boundary_and_recorded()
    {
        using var lab = await PluginLab.CreateAsync();
        await lab.AddItemsAsync(1);
        await lab.InstallAndEnableClassifierAsync();
        var export = lab.Library.Get<PluginExportService>();
        var refused = await Assert.ThrowsAsync<PluginPermissionException>(() => export.ExportAsync(PluginLab.ClassifierId, PluginItemScope.All, lab.Directory.Combine("x.csv"), null, Ct));
        Assert.Equal(PluginRefusal.ExtensionNotDeclared, refused.Reason);
        Assert.Contains((await lab.Plugins.GetAsync(PluginLab.ClassifierId, Ct))!.Record.Failures, f => f.Kind == PluginFailureKind.PermissionDenied);
        Assert.False(File.Exists(lab.Directory.Combine("x.csv")));
    }

    [Fact]
    public async Task A_declared_but_ungranted_permission_is_refused_at_the_boundary()
    {
        using var lab = await PluginLab.CreateAsync();
        await lab.AddItemsAsync(1);
        await lab.InstallAsync(PluginLab.ExporterPackage);
        // Enabling without a required permission is refused.
        var (result, _) = await lab.Plugins.EnableAsync(PluginLab.ExporterId, [PluginPermissions.ReadItems], Ct);
        Assert.Equal(PluginEnableResult.Refused, result);
        // A tampered registry that drops a required grant from an enabled plugin cannot make the call happen.
        await lab.EnableAsync(PluginLab.ExporterId, PluginPermissions.ReadItems, PluginPermissions.WriteExport);
        var store = lab.Library.Get<IPluginRegistryStore>();
        var registry = await store.LoadAsync(Ct);
        await store.SaveAsync(registry.With(registry.Find(PluginLab.ExporterId)! with { Granted = [PluginPermissions.ReadItems] }), Ct);
        var refused = await Assert.ThrowsAsync<PluginPermissionException>(() =>
            lab.Library.Get<PluginExportService>().ExportAsync(PluginLab.ExporterId, PluginItemScope.All, lab.Directory.Combine("y.csv"), null, Ct));
        Assert.Equal(PluginRefusal.PermissionNotGranted, refused.Reason);
    }

    [Fact]
    public async Task Disabling_during_a_call_ends_the_host_and_refuses_the_rest()
    {
        using var lab = await FaultLabAsync();
        await lab.SetModeAsync("hang-cooperative");
        var session = await lab.Plugins.OpenSessionAsync(PluginLab.FaultId, PluginExtensionTypes.MetadataClassifier, [PluginPermissions.ReadItems, PluginPermissions.WriteLabels], Ct);
        await using (session)
        {
            var items = await lab.PluginCatalog.ReadItemsAsync(PluginItemScope.All, null, 1, false, Ct);
            var call = session.ClassifyAsync(items, Ct);
            using var host = Process.GetProcessById(session.ProcessId!.Value);
            await Task.Delay(300, Ct);
            var watch = Stopwatch.StartNew();
            await lab.Plugins.DisableAsync(PluginLab.FaultId, Ct);
            var refused = await Assert.ThrowsAsync<PluginPermissionException>(() => call);
            Assert.Equal(PluginRefusal.NotEnabled, refused.Reason);
            Assert.True(host.WaitForExit(5_000));
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10));
            await Assert.ThrowsAsync<PluginPermissionException>(() => session.ClassifyAsync(items, Ct));
        }
    }

    private static class Native
    {
        public const uint ProcessQueryLimitedInformation = 0x1000;
        public const uint TokenQuery = 0x0008;
        public const int TokenIntegrityLevel = 25;
        public const int TokenIsAppContainer = 29;

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsProcessInJob(SafeProcessHandle process, nint job, [MarshalAs(UnmanagedType.Bool)] out bool result);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetTokenInformation(SafeAccessTokenHandle token, int infoClass, out int value, int length, out int returned);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetTokenInformation(SafeAccessTokenHandle token, int infoClass, nint buffer, int length, out int returned);

        [DllImport("advapi32.dll")]
        public static extern nint GetSidSubAuthorityCount(nint sid);

        [DllImport("advapi32.dll")]
        public static extern nint GetSidSubAuthority(nint sid, int index);
    }
}
