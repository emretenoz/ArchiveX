using ArchiveX.App.Services;
using ArchiveX.App.ViewModels;
using ArchiveX.Application.Sources;
using ArchiveX.Domain.Search;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace ArchiveX.App.Views;

/// <summary>ADR-165: edits what one referenced folder leaves out. Nothing is saved here; the caller saves the result.</summary>
internal static class ExclusionsDialog
{
    private static readonly (SystemExclusions Bit, string Key)[] SystemChoices =
    [
        (SystemExclusions.Windows, "Exclusions_Windows"),
        (SystemExclusions.ProgramFiles, "Exclusions_ProgramFiles"),
        (SystemExclusions.ProgramData, "Exclusions_ProgramData"),
        (SystemExclusions.AppData, "Exclusions_AppData"),
    ];

    /// <param name="adding">True before a folder is added: the same choices, confirmed with "Add".</param>
    public static async Task<ExclusionSettings?> ShowAsync(XamlRoot xamlRoot, ILocalizer l, ExclusionEditor editor, Func<Task<string?>> pickRelative,
        bool adding = false)
    {
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(Text(l.GetString("Exclusions_Own")));
        panel.Children.Add(Text(l.GetString("Exclusions_SystemHeader"), "BodyStrongTextBlockStyle"));
        var checks = SystemChoices.Select(c => (c.Bit, Box: new CheckBox { Content = l.GetString(c.Key), IsChecked = editor.Defaults.HasFlag(c.Bit) })).ToList();
        foreach (var (_, box) in checks)
        {
            panel.Children.Add(box);
        }

        panel.Children.Add(Text(l.GetString("Exclusions_FoldersHeader"), "BodyStrongTextBlockStyle"));
        var entries = editor.Folders.ToList();
        var list = new StackPanel { Spacing = 6 };
        panel.Children.Add(list);

        void Rebuild()
        {
            list.Children.Clear();
            if (entries.Count == 0)
            {
                list.Children.Add(Text(l.GetString("Exclusions_None")));
            }

            foreach (var entry in entries.ToList())
            {
                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var texts = new StackPanel();
                var name = UntrustedText.ForDisplay(entry.RelativePath, 300);
                texts.Children.Add(Text(name));
                if (entry.State != ExclusionFolderState.Ok)
                {
                    texts.Children.Add(Text(l.GetString("Exclusions_State" + entry.State), "CaptionTextBlockStyle"));
                }

                if (entry.State == ExclusionFolderState.Changed)
                {
                    var confirm = new Button { Content = l.GetString("Exclusions_ConfirmButton") };
                    confirm.Click += (_, _) =>
                    {
                        entries[entries.IndexOf(entry)] = entry with { FileId = null, State = ExclusionFolderState.Ok };
                        Rebuild();
                    };
                    texts.Children.Add(confirm);
                }

                row.Children.Add(texts);
                var remove = new Button { Content = l.GetString("Exclusions_RemoveButton"), VerticalAlignment = VerticalAlignment.Top };
                AutomationProperties.SetName(remove, l.Format("Exclusions_RemoveName", name));
                remove.Click += (_, _) =>
                {
                    entries.Remove(entry);
                    Rebuild();
                };
                Grid.SetColumn(remove, 1);
                row.Children.Add(remove);
                list.Children.Add(row);
            }
        }

        var add = new Button { Content = l.GetString("Exclusions_AddButton") };
        add.Click += async (_, _) =>
        {
            add.IsEnabled = false;
            try
            {
                if (await pickRelative() is { } relative && !entries.Any(e => string.Equals(e.RelativePath, relative, StringComparison.OrdinalIgnoreCase)))
                {
                    entries.Add(new ExclusionEntry(relative, null, ExclusionFolderState.Ok));
                    Rebuild();
                }
            }
            finally
            {
                add.IsEnabled = true;
            }
        };
        panel.Children.Add(add);
        Rebuild();

        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = l.Format(adding ? "Exclusions_AddTitle" : "Exclusions_Title", editor.Name),
            Content = new ScrollViewer { Content = panel, MaxHeight = 480 },
            PrimaryButtonText = l.GetString(adding ? "Exclusions_Add" : "Exclusions_Save"),
            CloseButtonText = l.GetString("Common_Cancel"),
            DefaultButton = ContentDialogButton.Close,
        };
        if (await Dialogs.ShowAsync(dialog) != ContentDialogResult.Primary)
        {
            return null;
        }

        var defaults = checks.Where(c => c.Box.IsChecked == true).Aggregate(SystemExclusions.None, (all, c) => all | c.Bit);
        return new ExclusionSettings(defaults, [.. entries.Select(e => new ExcludedFolder(e.RelativePath, e.FileId))]);
    }

    private static TextBlock Text(string text, string? style = null)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        if (style is not null)
        {
            block.Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources[style];
        }

        return block;
    }
}
