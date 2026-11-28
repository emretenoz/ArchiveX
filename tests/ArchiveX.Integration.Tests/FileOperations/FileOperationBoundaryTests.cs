using ArchiveX.Application.FileOperations;
using ArchiveX.Storage.FileOperations;

namespace ArchiveX.Integration.Tests.FileOperations;

/// <summary>
/// Phase 19 security boundaries (ADR-148): file operations are reachable only from the UI's explicit plan/approve flow. Plugins, the
/// plugin host, automation rules and device sync gain no file-system privilege from Phase 19, and the Windows primitives offer no
/// overwrite, recursive delete or permanent delete of a file ArchiveX did not create.
/// </summary>
[Collection(FileOperationTestGroup.Name)]
public class FileOperationBoundaryTests
{
    private static readonly string[] Tokens =
    [
        "IFileOperationService", "FileOperationService", "FileOperationPlanner", "FileOperationExecutor", "IFileOperationFileSystem",
        "WindowsFileOperationFileSystem", "IFileOperationStore", "FileOperationJobs", "JobKind.FileOperation",
        // Phase 20 (ADR-151 … ADR-154): rename, undo and presets are UI-only as well; plugin metadata and rules cannot reach them.
        "FileOperationKind.Rename", "FileOperationKind.Undo", "RenameSpec", "RenameTemplate", "WorkflowPresetService", "IWorkflowPresetStore",
        "OperationPreset", "WorkflowConfiguration",
    ];

    private static IEnumerable<string> SourceFiles(params string[] relativeFolders) =>
        relativeFolders.SelectMany(f => Directory.EnumerateFiles(Path.Combine(RepositoryLayout.Root, f), "*.cs", SearchOption.AllDirectories))
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal));

    [Fact]
    public void Plugins_automation_and_sync_cannot_reach_file_operations()
    {
        var files = SourceFiles(
            Path.Combine("src", "ArchiveX.Plugin.Abstractions"),
            Path.Combine("src", "ArchiveX.PluginHost"),
            Path.Combine("src", "ArchiveX.Application", "Plugins"),
            Path.Combine("src", "ArchiveX.Infrastructure", "Plugins"),
            Path.Combine("src", "ArchiveX.Application", "Automation"),
            Path.Combine("src", "ArchiveX.Domain", "Automation"),
            Path.Combine("src", "ArchiveX.Application", "Sync"),
            Path.Combine("src", "ArchiveX.Infrastructure", "Sync"),
            "samples").ToList();
        Assert.NotEmpty(files);
        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            foreach (var token in Tokens)
            {
                Assert.False(text.Contains(token, StringComparison.Ordinal), $"{Path.GetRelativePath(RepositoryLayout.Root, file)} references {token}");
            }
        }
    }

    [Fact]
    public void Automation_rules_still_have_only_metadata_actions()
    {
        // Phase 14 boundary unchanged: Phases 19 and 20 add no rule action (rules cannot rename, move or delete files; ADR-154).
        Assert.Equal(6, Enum.GetValues<Domain.Automation.AutomationActionKind>().Length);
    }

    [Fact]
    public void The_file_system_contract_has_no_overwrite_and_no_unrestricted_delete()
    {
        var members = typeof(IFileOperationFileSystem).GetMethods().Select(m => m.Name).Order().ToArray();
        Assert.Equal(["CanRecycle", "CreateStaging", "DeleteOwnFile", "GetVolume", "MoveNoReplace", "OpenSource", "Probe", "Recycle"], members);
        var text = File.ReadAllText(Path.Combine(RepositoryLayout.Root, "src", "ArchiveX.Storage", "FileOperations", "WindowsFileOperationFileSystem.cs"));
        foreach (var forbidden in new[] { "File.Delete", "Directory.Delete", "File.Copy", "File.Move", "File.Replace", "FileMode.Create,", "FileMode.Create)", "MoveFileEx", "ReplaceIfExists = 1", "Marshal.WriteByte(buffer, 0, 1" })
        {
            Assert.False(text.Contains(forbidden, StringComparison.Ordinal), "WindowsFileOperationFileSystem uses " + forbidden);
        }
    }

    [Fact]
    public async Task The_only_job_that_changes_files_waits_for_the_user_and_is_never_retried_automatically()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var traits = s.Library.Get<IEnumerable<Application.Jobs.IJobHandler>>().Single(h => h.Kind == Domain.Jobs.JobKind.FileOperation).Traits;
        Assert.Equal(Application.Jobs.ResumePolicy.UserDecision, traits.Resume);
        Assert.Equal(1, traits.DefaultMaxAttempts);
        Assert.Equal(1, FileOperationJobs.Execute(Guid.NewGuid(), [], "x").MaxAttempts);
    }

    [Fact]
    public void The_real_recycle_bin_check_refuses_network_long_and_removable_paths()
    {
        var fs = new WindowsFileOperationFileSystem();
        Assert.False(fs.CanRecycle(@"\\localhost\C$\Windows\win.ini"));
        Assert.False(fs.CanRecycle(@"C:\" + new string('a', 300)));
    }
}
