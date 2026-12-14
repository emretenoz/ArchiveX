using System.Text.Json;
using System.Text.Json.Serialization;
using ArchiveX.Application.Settings;

namespace ArchiveX.Application.Tests;

/// <summary>
/// Phase 20 completion (ADR-169): workspaces live in the settings file without a schema change. A hand-edited file may hold anything, so
/// reading keeps only well-formed workspaces and never lets one point the active workspace at nothing.
/// </summary>
public sealed class WorkspaceRulesTests
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) },
    };

    private static WorkspaceDefinition Workspace(string name, string start = "AllFiles", params string[] hidden) =>
        new() { Id = Guid.NewGuid(), Name = name, StartPage = start, HiddenSections = hidden };

    [Fact]
    public void An_older_settings_file_loads_with_no_workspaces()
    {
        var loaded = JsonSerializer.Deserialize<AppSettings>("""{ "SchemaVersion": 1, "Theme": "Dark" }""", Options)!;
        var settings = WorkspaceRules.Normalize(loaded);

        Assert.Empty(settings.Workspaces);
        Assert.Null(settings.ActiveWorkspaceId);
        Assert.Equal(AppSettings.CurrentSchemaVersion, settings.SchemaVersion);
    }

    [Fact]
    public void Workspaces_round_trip_through_the_settings_file()
    {
        var work = Workspace("Fotoğraf işi", "Duplicates", "Plugins", "DeviceSync") with { LibraryLayout = LibraryLayout.Grid };
        var original = new AppSettings { AdvancedFeaturesEnabled = true, Workspaces = [work], ActiveWorkspaceId = work.Id };

        var json = JsonSerializer.Serialize(original, Options);
        var read = WorkspaceRules.Normalize(JsonSerializer.Deserialize<AppSettings>(json, Options)!);

        var single = Assert.Single(read.Workspaces);
        Assert.Equal(work.Id, single.Id);
        Assert.Equal("Fotoğraf işi", single.Name);
        Assert.Equal("Duplicates", single.StartPage);
        Assert.Equal(["Plugins", "DeviceSync"], single.HiddenSections);
        Assert.Equal(LibraryLayout.Grid, single.LibraryLayout);
        Assert.Equal(work.Id, read.ActiveWorkspaceId);
        Assert.Contains("\"Grid\"", json, StringComparison.Ordinal); // layouts are written as names, like the rest of the file
    }

    [Fact]
    public void Malformed_workspaces_are_dropped_and_the_rest_kept_in_order()
    {
        var good = Workspace("Ana");
        var duplicateId = Workspace("Aynı kimlik") with { Id = good.Id };
        var settings = new AppSettings
        {
            Workspaces =
            [
                good,
                duplicateId,
                Workspace("  "),
                Workspace("ANA"), // same name, other case
                Workspace(new string('a', WorkspaceDefinition.MaxNameLength + 1)),
                Workspace("Bozuk sayfa", "../etc"),
                Workspace("Boş kimlik") with { Id = Guid.Empty },
                Workspace("  Sonuncu  ", "Tags", "Plugins", "Plugins", "bad key", "Trash"),
            ],
        };

        var normalized = WorkspaceRules.Normalize(settings);

        Assert.Equal(["Ana", "Sonuncu"], normalized.Workspaces.Select(w => w.Name));
        Assert.Equal(["Plugins", "Trash"], normalized.Workspaces[1].HiddenSections);
    }

    [Fact]
    public void Nulls_and_undefined_layouts_from_a_hand_edited_file_are_tolerated()
    {
        const string json = """
            {
              "SchemaVersion": 1,
              "Workspaces": [ null, { "Id": "6f2c1d6e-8a52-4a8e-9c1e-3d0f5b6a7c80", "Name": "El ile", "StartPage": "Tags", "HiddenSections": null } ],
              "ActiveWorkspaceId": "11111111-2222-3333-4444-555555555555"
            }
            """;
        var normalized = WorkspaceRules.Normalize(JsonSerializer.Deserialize<AppSettings>(json, Options)!);

        var single = Assert.Single(normalized.Workspaces);
        Assert.Empty(single.HiddenSections);
        Assert.Null(single.LibraryLayout);
        Assert.Null(normalized.ActiveWorkspaceId); // pointed at a workspace that does not exist

        var nullList = JsonSerializer.Deserialize<AppSettings>("""{ "Workspaces": null }""", Options)!;
        Assert.Empty(WorkspaceRules.Normalize(nullList).Workspaces);
    }

    [Fact]
    public void At_most_ten_workspaces_are_kept()
    {
        var settings = new AppSettings { Workspaces = [.. Enumerable.Range(1, 14).Select(i => Workspace($"Alan {i}"))] };

        Assert.Equal(WorkspaceRules.MaxWorkspaces, WorkspaceRules.Normalize(settings).Workspaces.Count);
    }

    [Theory]
    [InlineData("Yeni", true)]
    [InlineData("  Yeni  ", true)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("Var", false)]
    [InlineData("VAR", false)]
    [InlineData("Satır\nsonu", false)]
    public void Names_must_be_present_unique_and_plain(string name, bool usable) =>
        Assert.Equal(usable, WorkspaceRules.IsUsableName(name, [Workspace("Var")]));

    [Fact]
    public void Settings_with_equal_workspaces_in_different_lists_are_equal()
    {
        var id = Guid.NewGuid();
        AppSettings Make() => new()
        {
            Workspaces = new List<WorkspaceDefinition>
            {
                new() { Id = id, Name = "Ana", StartPage = "Library", HiddenSections = new List<string> { "Media", "Plugins" } },
            },
            ActiveWorkspaceId = id,
        };

        var a = Make();
        var b = Make();
        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.Equal(new AppSettings(), new AppSettings { Workspaces = new List<WorkspaceDefinition>() });
        Assert.NotEqual(a, b with { Workspaces = [b.Workspaces[0] with { HiddenSections = ["Media"] }] });
        Assert.NotEqual(a, b with { ActiveWorkspaceId = null });
    }
}
