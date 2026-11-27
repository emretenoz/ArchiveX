using ArchiveX.App.ViewModels;
using ArchiveX.Application.Activity;
using ArchiveX.Domain.Jobs;
using ArchiveX.Presentation.Tests.Support;

namespace ArchiveX.Presentation.Tests;

/// <summary>
/// Phase 15 walk finding: an activity kind containing '-' ("recovery.unclean-shutdown", written after every unexpected end since
/// Phase 10) had no resource under its derived name, and MRT throws for a missing name — the Activity page ended the app. Every kind
/// ArchiveX writes must resolve to a text in both languages.
/// </summary>
public class ActivityKindTextTests
{
    public static TheoryData<string, int> Kinds() => new()
    {
        { "recovery.unclean-shutdown", 0 },
        { "source.checked", 2 }, { "source.reconnected", 2 }, { "source.offline", 2 }, { "source.unreachable", 2 },
        { "source.accessdenied", 2 }, { "source.foldermissing", 2 }, { "source.identitymismatch", 2 }, { "source.state", 2 },
        { "source.relocated", 3 }, { "source.relocationcompleted", 2 }, { "source.removedwithitems", 1 }, { "source.removalcompleted", 3 },
        { "source.restored", 1 }, { "scan.disconnected", 6 }, { "scan.identitymismatch", 6 }, { "scan.sourceinaccessible", 6 },
        { "scan.sourceremoved", 6 },
        { "fileop.finished", 8 }, { "fileop.rolledback", 8 }, // Phase 19
    };

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Every_activity_kind_has_a_text_in_both_languages(string kind, int arguments)
    {
        foreach (var language in new[] { "en-US", "tr-TR" })
        {
            using var host = await PresentationHost.CreateAsync(language: language);
            var entry = new ActivityEntry(1, DateTimeOffset.UnixEpoch, ActivityCategory.Source, ActivityResult.Info, kind, "fallback message", null, null,
                Enumerable.Range(0, arguments).Select(i => "Arşiv" + i).ToList(), null);

            var text = ReliabilityText.Activity(entry, host.Localizer); // the test localizer throws for a missing key

            Assert.NotEqual("fallback message", text);
            Assert.DoesNotContain("[", text, StringComparison.Ordinal);
        }
    }
}
