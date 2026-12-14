using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace ArchiveX.Integration.Tests;

/// <summary>Keeps the English and Turkish resource files complete and consistent.</summary>
public partial class LocalizationResourceTests
{
    private static readonly string StringsRoot = Path.Combine(RepositoryLayout.Root, "src", "ArchiveX.App", "Strings");

    private static Dictionary<string, string> Load(string language) =>
        XDocument.Load(Path.Combine(StringsRoot, language, "Resources.resw"))
            .Root!.Elements("data")
            .ToDictionary(e => e.Attribute("name")!.Value, e => e.Element("value")?.Value ?? string.Empty, StringComparer.Ordinal);

    /// <summary>Phase 16 transfer-plan exclusion reasons (TransferPlanner) as used in resource keys.</summary>
    private static readonly string[] PluginRunEnds = ["Completed", "Failed", "Cancelled"];

    private static readonly string[] PluginExtensionTypes = [ArchiveX.Plugin.PluginExtensionTypes.MetadataClassifier, ArchiveX.Plugin.PluginExtensionTypes.MetadataExporter];

    private static readonly string[] PermissionSuffixes = ["_Title", "_Text"];

    private static readonly string[] SyncExclusionReasons = ["notfound", "metadataonly", "missing", "offline", "linkorplaceholder", "unreadable"];

    [Fact]
    public void English_and_Turkish_have_identical_keys()
    {
        var en = Load("en-US");
        var tr = Load("tr-TR");

        Assert.Empty(en.Keys.Except(tr.Keys));
        Assert.Empty(tr.Keys.Except(en.Keys));
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("tr-TR")]
    public void No_value_is_empty(string language)
    {
        var empty = Load(language).Where(kv => string.IsNullOrWhiteSpace(kv.Value)).Select(kv => kv.Key);
        Assert.Empty(empty);
    }

    [Fact]
    public void Format_placeholders_match_between_languages()
    {
        var en = Load("en-US");
        var tr = Load("tr-TR");

        foreach (var (key, value) in en)
        {
            var enPlaceholders = Placeholders().Matches(value).Select(m => m.Value).Order(StringComparer.Ordinal);
            var trPlaceholders = Placeholders().Matches(tr[key]).Select(m => m.Value).Order(StringComparer.Ordinal);
            Assert.True(enPlaceholders.SequenceEqual(trPlaceholders), $"Placeholder mismatch in '{key}'.");
        }
    }

    [Fact]
    public void Every_xUid_in_xaml_has_at_least_one_resource_entry()
    {
        var keys = Load("en-US").Keys.Select(k => k.Split('.')[0]).ToHashSet(StringComparer.Ordinal);
        var xamlFiles = Directory.GetFiles(Path.Combine(RepositoryLayout.Root, "src", "ArchiveX.App"), "*.xaml", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                     && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal));

        var missing = xamlFiles
            .SelectMany(f => XUid().Matches(File.ReadAllText(f)).Select(m => m.Groups[1].Value))
            .Where(uid => !keys.Contains(uid))
            .Distinct()
            .ToArray();

        Assert.Empty(missing);
    }

    [Fact]
    public void Every_string_key_used_in_code_exists()
    {
        var keys = Load("en-US").Keys.ToHashSet(StringComparer.Ordinal);
        var code = Directory.GetFiles(Path.Combine(RepositoryLayout.Root, "src", "ArchiveX.App"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal));

        var used = code.SelectMany(f => CodeKey().Matches(File.ReadAllText(f)).Select(m => m.Groups[1].Value)).Distinct().ToList();

        Assert.NotEmpty(used);
        var missing = used.Where(k => !keys.Contains(k)).ToArray();
        Assert.True(missing.Length == 0, "Missing keys: " + string.Join(", ", missing));
    }

    [Fact]
    public void Every_enum_derived_key_exists()
    {
        var keys = Load("en-US").Keys.ToHashSet(StringComparer.Ordinal);
        var expected = Enum.GetNames<Domain.Library.AvailabilityStatus>().Select(n => "Availability_" + n)
            .Concat(Enum.GetNames<Domain.Jobs.JobState>().Select(n => "JobState_" + n))
            .Concat(Enum.GetNames<Application.Storage.ImportStage>().Select(n => "ImportStage_" + n))
            .Concat(Enum.GetNames<Application.Storage.ImportFailure>().Select(n => "ImportFailure_" + n))
            .Concat(Enum.GetNames<Domain.Jobs.JobKind>().Select(n => "JobKind_" + n))
            .Concat(Enum.GetNames<Domain.Automation.AutomationActionKind>().Select(n => "Automation_Action_" + n))
            .Concat(Enum.GetNames<Domain.Automation.AutomationChangeState>().Select(n => "Automation_ChangeState_" + n))
            .Concat(Enum.GetNames<Domain.Automation.AutomationRunState>().Select(n => "Automation_State_" + n))
            .Concat(Enum.GetNames<Domain.Automation.AutomationRunMode>().Select(n => "Automation_Mode_" + n))
            .Concat(Enum.GetNames<Domain.Automation.AutomationTriggerKind>().Select(n => "Automation_Trigger_" + n))
            .Concat(Enum.GetNames<Domain.Automation.ScanScheduleKind>().Select(n => "Automation_ScheduleKind_" + n))
            .Concat(Enum.GetNames<Application.Sync.ConflictField>().Select(n => "Sync_Field" + n))
            .Concat(Enum.GetNames<Application.Sync.ConflictKind>().Select(n => "Sync_Kind" + n))
            .Concat(Enum.GetNames<Application.Sync.ConflictResolution>().Select(n => "Sync_Resolution" + n))
            .Concat(Enum.GetNames<Application.Sync.SyncChangeKind>().Select(n => "Sync_Change" + n))
            .Concat(Enum.GetNames<Application.Sync.ImportState>().Select(n => "Sync_ImportState" + n))
            .Concat(Enum.GetNames<Application.Sync.LanState>().Select(n => "Sync_Lan" + n))
            .Concat(Enum.GetNames<Application.Sync.TransferState>().Select(n => "Sync_TransferState" + n))
            .Concat(Enum.GetNames<Application.Sync.TransferFileState>().Select(n => "Sync_FileState" + n))
            .Concat(Enum.GetNames<Application.Sync.SyncPhase>().Select(n => "Sync_Progress" + n))
            .Concat(SyncExclusionReasons.Select(n => "Sync_Exclusion_" + n))
            // Phase 18: every refused-package reason has its own sentence (the English exception text reached the Turkish UI).
            .Concat(Enum.GetNames<Application.Sync.PackageProblem>().Select(n => "Sync_Problem_" + n))
            // Phase 17: every plugin state, failure, refusal and package/manifest problem has a sentence (no raw codes in the UI).
            .Concat(Enum.GetNames<Application.Plugins.PluginStatus>().Select(n => "Plugins_Status_" + n))
            .Concat(Enum.GetNames<Application.Plugins.PluginFailureKind>().Select(n => "Plugins_Failure_" + n))
            .Concat(Enum.GetNames<Application.Plugins.PluginRefusal>().Select(n => "Plugins_Refusal_" + n))
            .Concat(Enum.GetNames<Application.Plugins.PackageError>().Select(n => "Plugins_Package_" + n))
            .Concat(Enum.GetNames<Application.Plugins.ManifestError>().Select(n => "Plugins_Manifest_" + n))
            .Concat(Enum.GetNames<Application.Plugins.PluginRemovalResult>().Select(n => "Plugins_Removed_" + n))
            .Concat(Enum.GetNames<Application.Plugins.CompatibilityState>().Where(n => n != "Compatible").Select(n => "Plugins_Compat_" + n))
            .Concat(PluginRunEnds.Select(n => "Plugins_Run" + n))
            .Concat(PluginExtensionTypes.Select(n => "Plugins_Extension_" + n))
            .Concat(Application.Plugins.PluginManifestParser.KnownPermissions.SelectMany(p => PermissionSuffixes.Select(s => "Plugins_Perm_" + p.Replace('.', '_') + s)))
            // Phase 19: every file-operation kind, action, outcome, issue, plan problem, comparison verdict and storage presence.
            .Concat(Enum.GetNames<Domain.FileOperations.FileOperationKind>().Select(n => "FileOp_Kind_" + n))
            .Concat(Enum.GetNames<Domain.FileOperations.OperationItemAction>().Select(n => "FileOp_Action_" + n))
            .Concat(Enum.GetNames<Domain.FileOperations.OperationItemOutcome>().Select(n => "FileOp_Outcome_" + n))
            .Concat(Enum.GetNames<Domain.FileOperations.OperationIssue>().Select(n => "FileOp_Issue_" + n))
            .Concat(Enum.GetNames<Application.FileOperations.PlanProblem>().Select(n => "FileOp_Problem_" + n))
            .Concat(Enum.GetNames<Application.FileOperations.ContentVerdict>().Select(n => "FileOp_Compare_" + n))
            .Concat(Enum.GetNames<Domain.Library.StoragePresence>().Select(n => "FileOp_Presence_" + n));

        var missing = expected.Where(k => !keys.Contains(k)).ToArray();
        Assert.True(missing.Length == 0, "Missing keys: " + string.Join(", ", missing));
    }

    [GeneratedRegex("""(?:GetString|Format)\("([A-Za-z0-9_]+)"[,)]""")]
    private static partial Regex CodeKey();

    [GeneratedRegex(@"\{\d+\}")]
    private static partial Regex Placeholders();

    [GeneratedRegex("x:Uid=\"([^\"]+)\"")]
    private static partial Regex XUid();
}
