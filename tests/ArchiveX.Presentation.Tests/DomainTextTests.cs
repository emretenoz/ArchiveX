using ArchiveX.App.Services;
using ArchiveX.Presentation.Tests.Support;

namespace ArchiveX.Presentation.Tests;

/// <summary>Check #2 (CHECK2-015): English application messages never reach the Turkish UI bare.</summary>
public class DomainTextTests
{
    [Fact]
    public void Every_mapped_message_has_its_english_text_and_a_different_turkish_text()
    {
        var en = new ResourceFileLocalizer("en-US");
        var tr = new ResourceFileLocalizer("tr-TR");
        foreach (var message in DomainText.Messages)
        {
            var key = DomainText.KeyOf(message);
            Assert.Equal(message, en.GetString(key));
            Assert.False(string.IsNullOrWhiteSpace(tr.GetString(key)), key);
            Assert.NotEqual(message, tr.GetString(key));
        }
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("tr-TR")]
    public void Approve_sync_apply_and_plugin_update_errors_are_shown_in_the_ui_language(string language)
    {
        var l = new ResourceFileLocalizer(language);
        Exception[] errors =
        [
            new InvalidOperationException("The plan was already approved or discarded."),
            new InvalidOperationException("Every conflict needs a decision before the import can be applied."),
            new InvalidOperationException("Only a newer version can replace the installed one."),
#pragma warning disable CA2208 // the parameter name of the real throw site
            new ArgumentException("A plugin export can only be saved as a plain data file (for example .csv, .json or .txt).", "destination"),
#pragma warning restore CA2208
        ];
        foreach (var error in errors)
        {
            var text = ErrorText.Describe(error, l);
            Assert.DoesNotContain("(Parameter", text, StringComparison.Ordinal);
            if (language == "tr-TR")
            {
                Assert.DoesNotContain(DomainText.MessageOf(error), text, StringComparison.Ordinal);
            }
            else
            {
                Assert.Equal(DomainText.MessageOf(error), text);
            }
        }
    }

    [Fact]
    public void An_unmapped_message_gets_a_turkish_frame_and_stays_unchanged_in_english()
    {
        Assert.Equal("Something new.", ErrorText.Describe(new InvalidOperationException("Something new."), new ResourceFileLocalizer("en-US")));
        var tr = ErrorText.Describe(new InvalidOperationException("Something new."), new ResourceFileLocalizer("tr-TR"));
        Assert.StartsWith("İşlem tamamlanamadı", tr, StringComparison.Ordinal);
    }
    [Fact]
    public void Every_mapped_message_still_exists_in_the_source()
    {
        var source = string.Concat(Directory.EnumerateFiles(Path.Combine(Repository.Root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !f.EndsWith("DomainText.cs", StringComparison.Ordinal))
            .Select(File.ReadAllText));
        Assert.All(DomainText.Messages, m => Assert.Contains(m, source, StringComparison.Ordinal));
    }
}
