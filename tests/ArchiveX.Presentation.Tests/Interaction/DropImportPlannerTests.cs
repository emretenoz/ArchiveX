using System.Diagnostics;
using ArchiveX.App.Services;
using ArchiveX.Tests.Support;

namespace ArchiveX.Presentation.Tests.Interaction;

/// <summary>Drag and drop from File Explorer: what is imported, registered or refused (nothing is done by the planner).</summary>
public sealed class DropImportPlannerTests : IDisposable
{
    private readonly TestDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    private string File(string name, string content = "x")
    {
        var path = _dir.Combine(name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void Files_are_imported_folders_are_offered_for_registration()
    {
        var a = File("a.jpg");
        var b = File("sub\\b.pdf");
        var folder = _dir.Combine("sub");

        var plan = DropImportPlanner.Plan([a, b, folder]);

        Assert.Equal([a, b], plan.Files);
        Assert.Equal([folder], plan.Folders);
        Assert.Empty(plan.Rejected);
        Assert.False(plan.IsEmpty);
    }

    // Final re-audit §4 (CHECK2-022 residual): a file name ending in a no-break space is a different file; it is imported as it is.
    [Fact]
    public void A_file_name_ending_in_a_no_break_space_is_kept_exactly()
    {
        var plain = File("not.txt", "plain");
        var nbsp = File("not.txt ", "nbsp");

        var plan = DropImportPlanner.Plan([nbsp]);

        Assert.Equal([nbsp], plan.Files);
        Assert.NotEqual(plain, plan.Files[0]);
        Assert.Empty(plan.Rejected);
    }

    [Fact]
    public void Missing_duplicate_and_non_path_entries_are_refused_with_a_reason()
    {
        var a = File("a.jpg");

        var plan = DropImportPlanner.Plan([a, a.ToUpperInvariant(), _dir.Combine("gone.jpg"), "relative.txt", @"\\.\PhysicalDrive0", a + ":stream", ""]);

        Assert.Equal([a], plan.Files);
        Assert.Contains(plan.Rejected, r => r.Reason == DropRejection.Duplicate);
        Assert.Contains(plan.Rejected, r => r.Reason == DropRejection.Missing);
        Assert.Equal(4, plan.Rejected.Count(r => r.Reason == DropRejection.NotAPath));
    }

    [Fact]
    public void A_junction_is_refused_not_followed()
    {
        var target = _dir.Combine("target");
        Directory.CreateDirectory(target);
        File("target\\inside.jpg");
        var link = _dir.Combine("link");
        using (var mklink = Process.Start(new ProcessStartInfo("cmd.exe") { ArgumentList = { "/c", "mklink", "/J", link, target }, CreateNoWindow = true, UseShellExecute = false }))
        {
            mklink!.WaitForExit();
        }

        Assert.True(Directory.Exists(link), "junction creation failed");

        var plan = DropImportPlanner.Plan([link]);

        Assert.Empty(plan.Folders);
        Assert.Equal(DropRejection.Link, Assert.Single(plan.Rejected).Reason);
    }

    [Fact]
    public void A_drop_larger_than_the_limit_is_cut_and_reported()
    {
        var a = File("a.jpg");
        var many = Enumerable.Repeat(a, DropImportPlanner.MaxEntries + 3).Select((p, i) => i == 0 ? p : _dir.Combine($"n{i}.jpg"));

        var plan = DropImportPlanner.Plan(many);

        Assert.Equal(3, plan.Rejected.Count(r => r.Reason == DropRejection.TooMany));
    }

    [Fact]
    public void Nothing_dropped_is_an_empty_plan()
    {
        var plan = DropImportPlanner.Plan([]);

        Assert.True(plan.IsEmpty);
        Assert.Empty(plan.Rejected);
    }
}
