using System.Text.RegularExpressions;

namespace ArchiveX.Integration.Tests.Accessibility;

/// <summary>
/// Check #2 (CHECK2-013): a confirmation never starts on, or answers Enter with, its action button. Delete followed by Enter deleted a
/// tag in the audit's live pass. WinUI dialogs cannot be shown in a test host, so this pins the source: the shared confirmation helper
/// defaults to Cancel, and the only dialogs that keep Enter on their primary button are the listed Save/Move forms.
/// </summary>
public partial class DialogSafetyTests
{
    private static readonly string Views = Path.Combine(RepositoryLayout.Root, "src", "ArchiveX.App", "Views");

    /// <summary>Form dialogs (nothing is deleted or sent; the result can be edited back) that may keep Enter on Save/Move.</summary>
    private static readonly string[] FormDialogs =
    [
        "AutomationPage.xaml.cs:Automation_NewTitle",
        "AutomationPage.xaml.cs:Automation_NewScheduleTitle",
        "CollectionsPage.xaml.cs:Collections_MoveTitle",
        "LibraryPage.xaml.cs:EditDetails_Title",
        "Dialogs.cs:Create", // text and tag prompts (name entry); confirmations override it below
    ];

    [GeneratedRegex(@"static async Task<bool> ConfirmAsync\([^)]*\)\s*\{(?<body>.*?)\n    \}", RegexOptions.Singleline)]
    private static partial Regex ConfirmBody();

    [Fact]
    public void The_shared_confirmation_defaults_to_cancel()
    {
        var source = File.ReadAllText(Path.Combine(Views, "Dialogs.cs"));
        var body = ConfirmBody().Match(source);
        Assert.True(body.Success, "Dialogs.ConfirmAsync not found");
        Assert.Contains("DefaultButton = ContentDialogButton.Close", body.Groups["body"].Value, StringComparison.Ordinal);
        Assert.Contains("ConfirmConsequentialAsync(XamlRoot root, ILocalizer l, string title, string content, string primary) =>\n        ConfirmAsync(",
            source.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
    }

    [Fact]
    public void Only_form_dialogs_keep_enter_on_their_primary_button()
    {
        var found = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Views, "*.cs"))
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                if (!lines[i].Contains("DefaultButton = ContentDialogButton.Primary", StringComparison.Ordinal)
                    || lines[i].Contains("consequential ? ContentDialogButton.Close", StringComparison.Ordinal))
                {
                    continue;
                }

                var window = string.Join("\n", lines[Math.Max(0, i - 12)..(i + 1)]);
                var name = Path.GetFileName(file);
                var allowed = FormDialogs.Any(entry =>
                    entry.StartsWith(name + ":", StringComparison.Ordinal) && window.Contains(entry[(name.Length + 1)..], StringComparison.Ordinal));
                if (!allowed)
                {
                    found.Add($"{name}:{i + 1}");
                }
            }
        }

        Assert.True(found.Count == 0, "Dialogs that confirm with Enter on their action button: " + string.Join(", ", found));
    }

    [Fact]
    public void Every_plugin_dialog_is_consequential()
    {
        var source = File.ReadAllText(Path.Combine(Views, "PluginsPage.xaml.cs"));
        var calls = Regex.Matches(source, @"\bDialog\((?!string title)[^;]*").Select(m => m.Value).ToList();
        Assert.NotEmpty(calls);
        Assert.All(calls, call => Assert.Contains("consequential: true", call, StringComparison.Ordinal));
    }
}
