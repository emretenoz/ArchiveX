using ArchiveX.Application.FileOperations;
using ArchiveX.Application.Workflows;
using ArchiveX.Domain.FileOperations;
using ArchiveX.Infrastructure.Paths;
using ArchiveX.Infrastructure.Workflows;
using ArchiveX.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArchiveX.Infrastructure.Tests;

/// <summary>Phase 20 (ADR-153): stored presets survive a restart; an invalid or edited file is set aside, never overwritten or trusted.</summary>
public sealed class JsonWorkflowPresetStoreTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
    private readonly TestDirectory _dir = new();
    private readonly JsonWorkflowPresetStore _store;

    public JsonWorkflowPresetStoreTests() => _store = new JsonWorkflowPresetStore(new AppPaths(_dir.Path), new FakeClock(Now), NullLogger<JsonWorkflowPresetStore>.Instance);

    public void Dispose() => _dir.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Presets_round_trip_through_the_file_and_a_new_store_instance()
    {
        Assert.Empty((await _store.LoadAsync(Ct)).Presets);
        var preset = new OperationPreset
        {
            Id = Guid.NewGuid(), Name = "Gezi", Kind = PresetKind.Rename, Policy = ConflictPolicy.KeepBoth,
            Rename = new RenameSpec { Template = "Gezi {n:3}", CultureName = "tr-TR", Case = NameCase.Title },
        };
        await _store.SaveAsync(new WorkflowConfiguration([preset]), Ct);
        await _store.SaveAsync(new WorkflowConfiguration([preset, preset with { Id = Guid.NewGuid(), Name = "İkinci" }]), Ct);

        var reopened = new JsonWorkflowPresetStore(new AppPaths(_dir.Path), new FakeClock(Now), NullLogger<JsonWorkflowPresetStore>.Instance);
        var loaded = await reopened.LoadAsync(Ct);
        Assert.Equal(2, loaded.Presets.Count);
        Assert.Equal(preset, loaded.Presets[0]);
        Assert.True(File.Exists(_store.FilePath + ".bak"));
        Assert.False(File.Exists(_store.FilePath + ".tmp"));
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("""{ "format": "archivex.workflows", "version": 99, "presets": [] }""")]
    [InlineData("""{ "format": "archivex.workflows", "version": 1, "presets": [], "command": "format c:" }""")]
    public async Task An_invalid_file_is_moved_aside_and_nothing_is_offered(string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_store.FilePath)!);
        await File.WriteAllTextAsync(_store.FilePath, content, Ct);

        Assert.Empty((await _store.LoadAsync(Ct)).Presets);

        Assert.False(File.Exists(_store.FilePath));
        var aside = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(_store.FilePath)!, "workflows.json.corrupt-*"));
        Assert.Equal(content, await File.ReadAllTextAsync(aside, Ct)); // preserved for the user, unchanged
    }
}
