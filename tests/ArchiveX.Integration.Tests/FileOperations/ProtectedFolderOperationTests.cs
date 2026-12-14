using ArchiveX.Application.FileOperations;
using ArchiveX.Domain.FileOperations;
using ArchiveX.Tests.Support;

namespace ArchiveX.Integration.Tests.FileOperations;

/// <summary>ADR-165: files in system folders (here: folders of the test) are never moved, renamed or removed.</summary>
[Collection(FileOperationTestGroup.Name)]
public sealed class ProtectedFolderOperationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(FileOperationSetup Setup, string System, string Normal)> CreateAsync()
    {
        var s = await FileOperationSetup.CreateAsync();
        var system = FileOperationSetup.Write(Path.Combine(s.A, "system", "Windows", "kernel.bin"), 4096, 1);
        var normal = FileOperationSetup.Write(Path.Combine(s.A, "photos", "a.bin"), 4096, 2);
        // The user chose to include the system folders in the scan; their files stay protected.
        await s.Sources.SetExclusionSettingsAsync(s.SourceA.Id, ArchiveX.Application.Sources.ExclusionSettings.None, Ct);
        await s.ScanAsync(s.SourceA);
        return (s, system, normal);
    }

    [Fact]
    public async Task Moving_a_system_file_away_is_refused_and_copying_it_is_not()
    {
        var (s, system, _) = await CreateAsync();
        using var setup = s;
        var targets = await s.TargetsAsync(system);

        var move = await s.Service.PlanAsync(new FileOperationRequest(FileOperationKind.Move, targets) { Destination = s.B }, Ct);
        var copy = await s.RunAsync(new FileOperationRequest(FileOperationKind.Copy, targets) { Destination = s.B });

        Assert.Equal(OperationIssue.ProtectedLocation, Assert.Single(move.Items).Issue);
        OperationAssert.Outcome(Assert.Single(copy.Rows), OperationItemOutcome.Succeeded);
        Assert.True(File.Exists(system));
    }

    [Fact]
    public async Task A_system_folder_is_never_a_destination()
    {
        var (s, system, normal) = await CreateAsync();
        using var setup = s;
        var targets = await s.TargetsAsync(normal);

        foreach (var kind in new[] { FileOperationKind.Copy, FileOperationKind.Move })
        {
            var error = await Assert.ThrowsAsync<FileOperationPlanException>(
                () => s.Service.PlanAsync(new FileOperationRequest(kind, targets) { Destination = Path.GetDirectoryName(system)! }, Ct));
            Assert.Equal(PlanProblem.DestinationProtected, error.Problem);
        }
    }

    [Fact]
    public async Task A_folder_swapped_for_a_junction_into_a_system_folder_is_refused_when_the_operation_runs()
    {
        var (s, system, normal) = await CreateAsync();
        using var setup = s;
        var folder = Path.Combine(s.B, "target");
        Directory.CreateDirectory(folder);
        var plan = await s.Service.PlanAsync(new FileOperationRequest(FileOperationKind.Move, await s.TargetsAsync(normal)) { Destination = folder }, Ct);
        Directory.Delete(folder);
        FileLinks.CreateJunction(folder, Path.GetDirectoryName(system)!);

        Assert.True(await s.Store.ApproveAsync(plan.Id, Ct));
        await s.Executor.RunAsync(plan.Id, null, null, Ct);

        Assert.True(File.Exists(normal));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(system)!, "a.bin")));
        Assert.NotEqual(OperationItemOutcome.Succeeded, Assert.Single(await s.AllRowsAsync(plan.Id)).Outcome);
    }
}
