using ArchiveX.Application.Automation;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Jobs;
using ArchiveX.Domain.Automation;
using ArchiveX.Domain.Jobs;
using ArchiveX.Domain.Search;
using ArchiveX.Integration.Tests.Hybrid;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;
using static ArchiveX.Integration.Tests.Automation.AutomationKit;

namespace ArchiveX.Integration.Tests.Automation;

/// <summary>
/// Criterion 3 and the safety boundary: no rule action can touch a file, hostile or malformed stored rules never run, and the
/// automation code has no file, process, shell or URL capability at all.
/// </summary>
public class AutomationSecurityTests
{
    private static void InsertRule(AutomationKit kit, string definition, int triggers = 0, string name = "kötü")
    {
        kit.Exec("""
            INSERT INTO AutomationRules (id, name, is_enabled, sort_order, triggers, definition_json, version, created_utc, modified_utc, enabled_utc)
            VALUES ($id, $n, 1, 1, $t, $d, 1, 1, 1, 1)
            """, ("$id", Guid.CreateVersion7().ToString("D")), ("$n", name), ("$t", triggers), ("$d", definition));
    }

    private const string GoodWhere = """{\"version\":2,\"sort\":0,\"where\":{\"term\":{\"field\":2,\"cmp\":1,\"text\":\"txt\"}}}""";

    [Theory]
    [InlineData("{\"version\":1,\"where\":\"" + GoodWhere + "\",\"actions\":[{\"kind\":7}]}")]                                     // no such action
    [InlineData("{\"version\":1,\"where\":\"" + GoodWhere + "\",\"actions\":[{\"kind\":99,\"target\":\"00000000-0000-0000-0000-000000000001\"}]}")]
    [InlineData("{\"version\":1,\"where\":\"" + GoodWhere + "\",\"actions\":[{\"kind\":5,\"command\":\"calc.exe\"}]}")]          // unknown property
    [InlineData("{\"version\":1,\"where\":\"" + GoodWhere + "\",\"actions\":[{\"kind\":1,\"target\":\"C:\\\\Windows\\\\System32\"}]}")] // a path is not a target
    [InlineData("{\"version\":2,\"where\":\"" + GoodWhere + "\",\"actions\":[{\"kind\":5}]}")]                                     // newer format
    [InlineData("{\"version\":1,\"where\":\"DROP TABLE LibraryItems\",\"actions\":[{\"kind\":5}]}")]                              // not a stored filter
    [InlineData("{\"version\":1,\"where\":\"" + GoodWhere + "\",\"actions\":[]}")]
    [InlineData("{\"version\":1,\"actions\":[{\"kind\":5}]}")]
    [InlineData("not json at all")]
    [InlineData("{\"version\":1,\"where\":\"{\\\"version\\\":2,\\\"where\\\":{\\\"term\\\":{\\\"field\\\":77,\\\"cmp\\\":1,\\\"text\\\":\\\"x\\\"}}}\",\"actions\":[{\"kind\":5}]}")] // unknown field
    public async Task A_hostile_or_malformed_stored_rule_is_shown_as_invalid_and_never_runs(string definition)
    {
        await using var kit = await CreateAsync();
        await kit.AddItemsAsync(3, i => $"h{i}.txt");
        InsertRule(kit, definition, triggers: 3);
        var snapshot = kit.Snapshot();

        var stored = Assert.Single(await kit.Service.ListRulesAsync(Ct));
        Assert.False(stored.IsValid);
        Assert.NotNull(stored.Error);
        Assert.Null(stored.Rule);
        Assert.Equal(AutomationStartStatus.NothingToRun, (await kit.Service.RunAsync(null, null, Ct)).Status);
        Assert.Equal(AutomationStartStatus.NothingToRun, (await kit.Service.RunAsync([stored.Id], null, Ct)).Status);
        Assert.Equal(AutomationStartStatus.NothingToRun, (await kit.Service.PreviewAsync([stored.Id], Ct)).Status);
        Assert.Equal(0, await kit.Service.CatchUpTriggersAsync(Ct));
        Assert.Equal(snapshot, kit.Snapshot());
    }

    [Fact]
    public async Task The_schema_refuses_unknown_action_kinds_and_oversized_definitions()
    {
        await using var kit = await CreateAsync();
        Assert.Throws<SqliteException>(() => InsertRule(kit, new string('x', 65_537)));
        Assert.Throws<SqliteException>(() => kit.Exec("INSERT INTO AutomationRuns (id, mode, trigger_kind, rules_json, created_utc) VALUES ('r', 2, 0, '[]', 1)"));
        kit.Exec("INSERT INTO AutomationRuns (id, mode, trigger_kind, rules_json, created_utc) VALUES ('r', 1, 0, '[]', 1)");
        Assert.Throws<SqliteException>(() => kit.Exec("INSERT INTO AutomationChanges (run_id, seq, item_id, rule_id, action, before_value, after_value, state) VALUES ('r', 1, 'i', 'x', 7, 0, 1, 1)"));
        Assert.Throws<SqliteException>(() => kit.Exec("INSERT INTO AutomationChanges (run_id, seq, item_id, rule_id, action, before_value, after_value, state) VALUES ('r', 1, 'i', 'x', 1, 0, 2, 1)"));
    }

    [Fact]
    public async Task A_run_with_unreadable_frozen_rules_fails_without_changing_anything()
    {
        await using var kit = await CreateAsync();
        await kit.AddItemsAsync(3, i => $"h{i}.txt");
        var runId = Guid.CreateVersion7();
        kit.Exec("INSERT INTO AutomationRuns (id, mode, trigger_kind, rules_json, created_utc) VALUES ($id, 1, 0, $r, 1)",
            ("$id", runId.ToString("D")), ("$r", "[{\"id\":\"" + Guid.NewGuid() + "\",\"name\":\"x\",\"version\":1,\"definition\":\"{\\\"version\\\":1,\\\"actions\\\":[{\\\"kind\\\":42}]}\"}]"));
        var snapshot = kit.Snapshot();

        var job = await kit.Scheduler.EnqueueAsync(new JobRequest(JobKind.AutomationRun, JobPriority.User) { PayloadJson = JobJson.Serialize(new AutomationRunPayload(runId)) }, Ct);
        var settled = await kit.Scheduler.WaitAsync(job.Job.Id);

        Assert.Equal(JobState.Failed, settled.State);
        Assert.Equal(snapshot, kit.Snapshot());
    }

    [Fact]
    public async Task Text_in_names_and_conditions_is_data_not_sql()
    {
        await using var kit = await CreateAsync();
        await kit.AddItemsAsync(3, i => $"normal{i}.txt");
        var odd = await kit.Library.AddReferencedAsync("x') OR 1=1 --.txt");
        var tag = await kit.Library.Tags.CreateAsync("'); DROP TABLE ItemTags; --", null, Ct);
        var rule = await kit.RuleAsync("'; DELETE FROM LibraryItems; --", NameContains("') OR 1=1 --"), actions: new AutomationAction(AutomationActionKind.AddTag, tag.Id));

        var run = await kit.RunAsync(null, rule.Id);

        Assert.Equal(1, run.Changes);
        Assert.Equal(odd.Id, Assert.Single(await kit.ChangesAsync(run.Id)).ItemId);
        Assert.Equal(4, kit.Scalar("SELECT count(*) FROM LibraryItems"));
        Assert.Equal("'; DELETE FROM LibraryItems; --", Assert.Single(run.Rules).Name);
    }

    /// <summary>Criterion 3: runs and undos of every action kind leave every file byte, time and attribute exactly as it was.</summary>
    [Fact]
    public async Task Rules_and_undo_never_touch_a_file()
    {
        await using var kit = await CreateAsync(null, s =>
        {
            ArchiveX.Indexing.DependencyInjection.AddArchiveXIndexing(s);
            ArchiveX.Storage.DependencyInjection.AddArchiveXStorage(s);
        });
        var folder = kit.Library.Directory.Combine("Kişisel");
        for (var i = 0; i < 12; i++)
        {
            HybridFixture.WriteFile(Path.Combine(folder, i % 2 == 0 ? $"belge{i}.pdf" : $"alt\\resim{i}.jpg"), 200 + i, i);
        }

        var source = await kit.Library.Get<Application.Sources.ISourceService>().RegisterAsync(folder, null, Ct);
        Assert.Equal(JobState.Completed, (await kit.Scheduler.WaitAsync((await kit.Scheduler.EnqueueAsync(JobRequests.Scan(source.Id, "k"), Ct)).Job.Id)).State);
        var importFile = kit.Library.Directory.Combine("gelen", "kasa.pdf");
        HybridFixture.WriteFile(importFile, 500, 77);
        Assert.Equal(JobState.Completed, (await kit.Scheduler.WaitAsync((await kit.Scheduler.EnqueueAsync(JobRequests.Import([new ImportBatchFile(importFile)], "1"), Ct)).Job.Id)).State);
        var tag = await kit.Library.Tags.CreateAsync("T", null, Ct);
        var collection = await kit.Library.Collections.CreateAsync("C", null, null, Ct);
        var everything = SearchExpression.Any(Ext("pdf"), Ext("jpg"));
        var add = await kit.RuleAsync("ekle", everything, actions:
            [new AutomationAction(AutomationActionKind.AddTag, tag.Id), new AutomationAction(AutomationActionKind.AddToCollection, collection.Id), new AutomationAction(AutomationActionKind.SetFavorite)]);
        var remove = await kit.RuleAsync("kaldır", everything, actions:
            [new AutomationAction(AutomationActionKind.RemoveTag, tag.Id), new AutomationAction(AutomationActionKind.RemoveFromCollection, collection.Id), new AutomationAction(AutomationActionKind.ClearFavorite)]);
        var before = FileSnapshot(kit.Library.Directory.Path);

        var first = await kit.RunAsync(null, add.Id);
        var second = await kit.RunAsync(null, remove.Id);
        await kit.RevertAsync(second.Id);
        await kit.RevertAsync(first.Id);
        await kit.PreviewAsync(add.Id);

        Assert.Equal(13 * 3, first.Changes);
        Assert.Equal(13 * 3, second.Changes);
        var after = FileSnapshot(kit.Library.Directory.Path);
        Assert.Equal(before.Where(f => !IsDatabaseOrLog(f.Path)), after.Where(f => !IsDatabaseOrLog(f.Path))); // originals, vault, staging, cache
    }

    private static bool IsDatabaseOrLog(string path) =>
        path.Contains(@"\library\", StringComparison.OrdinalIgnoreCase) || path.Contains(@"\logs\", StringComparison.OrdinalIgnoreCase);

    // Database and log files are not compared and are not even looked at: SQLite may delete the -wal/-shm files between the listing and
    // the stat (a race the Phase 17 release run hit as FileNotFoundException).
    private static List<(string Path, long Size, DateTime Written, DateTime Created, FileAttributes Attributes, string Hash)> FileSnapshot(string root) =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Where(p => !IsDatabaseOrLog(p)).Order(StringComparer.OrdinalIgnoreCase).Select(p =>
        {
            var info = new FileInfo(p);
            return (p, info.Length, info.LastWriteTimeUtc, info.CreationTimeUtc, info.Attributes,
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(p))));
        }).ToList();

    /// <summary>The automation code has no capability beyond the catalog: no file, directory, process, shell or URL API.</summary>
    [Fact]
    public void Automation_code_has_no_file_process_or_network_capability()
    {
        var root = RepositoryLayout.Root;
        string[] files =
        [
            .. Directory.GetFiles(Path.Combine(root, "src", "ArchiveX.Domain", "Automation"), "*.cs"),
            Path.Combine(root, "src", "ArchiveX.Application", "Automation", "AutomationContracts.cs"),
            Path.Combine(root, "src", "ArchiveX.Application", "Automation", "AutomationService.cs"),
            Path.Combine(root, "src", "ArchiveX.Application", "Automation", "AutomationJobHandlers.cs"),
            Path.Combine(root, "src", "ArchiveX.Application", "Automation", "AutomationMonitor.cs"),
            Path.Combine(root, "src", "ArchiveX.Infrastructure", "Catalog", "SqliteAutomationStore.cs"),
            Path.Combine(root, "src", "ArchiveX.Infrastructure", "Catalog", "AutomationJson.cs"),
        ];
        string[] forbidden =
        [
            "File.", "Directory.", "FileInfo", "DirectoryInfo", "FileStream", "Process.Start", "ProcessStartInfo", "Diagnostics.Process", "ShellExecute", "Launcher", "HttpClient", "WebClient",
            "Uri(", "Assembly.Load", "Activator.", "Type.GetType", "SafeFileSystem", "PRAGMA", "ATTACH", "load_extension",
        ];
        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            foreach (var token in forbidden)
            {
                Assert.False(text.Contains(token, StringComparison.Ordinal), $"{Path.GetFileName(file)} uses {token}");
            }
        }
    }
}
