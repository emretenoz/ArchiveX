using ArchiveX.App.Services;
using ArchiveX.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace ArchiveX.App.Views;

/// <summary>What the user answered in a file-operation preview.</summary>
public enum PreviewChoice
{
    Cancel = 0,
    Approve = 1,
    KeepBoth = 2,
}

/// <summary>
/// Phase 19 dialogs (ADR-143): the preview of a plan (consequences in words first, then counts and rows) and the comparison of two
/// items. The approve button is never the default: Enter or Escape on an unread dialog cancels. Everything is reachable by keyboard
/// and has an accessible name; text comes from the resources (en-US, tr-TR).
/// </summary>
public static class FileOperationDialogs
{
    public static async Task<PreviewChoice> ShowPreviewAsync(XamlRoot root, ILocalizer l, FileOperationPreview preview)
    {
        ArgumentNullException.ThrowIfNull(preview);
        var panel = new StackPanel { Spacing = 8, MaxWidth = 640 };
        foreach (var line in preview.Lines)
        {
            panel.Children.Add(new TextBlock { Text = line, TextWrapping = TextWrapping.Wrap });
        }

        var counts = new TextBlock { Text = preview.CountsText, TextWrapping = TextWrapping.Wrap, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        AutomationProperties.SetHeadingLevel(counts, AutomationHeadingLevel.Level2);
        panel.Children.Add(counts);
        var list = new ListView { SelectionMode = ListViewSelectionMode.None, MaxHeight = 280 };
        foreach (var row in preview.Rows)
        {
            list.Items.Add(Row(row.AutomationName, row.IsProblem, row.Name, row.Action, row.Detail));
        }

        AutomationProperties.SetName(list, l.GetString("FileOp_PreviewRowsName"));
        panel.Children.Add(list);
        if (preview.MoreRowsText.Length > 0)
        {
            panel.Children.Add(new TextBlock { Text = preview.MoreRowsText, TextWrapping = TextWrapping.Wrap });
        }

        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = preview.Title,
            Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            PrimaryButtonText = preview.PrimaryText,
            IsPrimaryButtonEnabled = preview.CanApprove,
            SecondaryButtonText = preview.HasConflicts ? l.GetString("FileOp_KeepBoth") : string.Empty,
            CloseButtonText = l.GetString("Common_Cancel"),
            DefaultButton = ContentDialogButton.Close,
        };
        return await Dialogs.ShowAsync(dialog) switch
        {
            ContentDialogResult.Primary => PreviewChoice.Approve,
            ContentDialogResult.Secondary => PreviewChoice.KeepBoth,
            _ => PreviewChoice.Cancel,
        };
    }

    /// <summary>Shows previews until the user approves or cancels; "Keep both" replans. Returns the started message, or null.</summary>
    public static async Task<(bool Started, string Message)?> ReviewAndApproveAsync(XamlRoot root, ILocalizer l, FileOperationLauncher launcher, PlanAttempt attempt)
    {
        ArgumentNullException.ThrowIfNull(launcher);
        ArgumentNullException.ThrowIfNull(attempt);
        while (true)
        {
            if (attempt.Preview is not { } preview)
            {
                await Dialogs.ShowErrorAsync(root, l, attempt.Error ?? l.GetString("FileOp_Problem_None"));
                return null;
            }

            switch (await ShowPreviewAsync(root, l, preview))
            {
                case PreviewChoice.Approve:
                    return await launcher.ApproveAsync(preview);
                case PreviewChoice.KeepBoth:
                    attempt = await launcher.ReplanKeepingBothAsync(preview);
                    continue;
                default:
                    await launcher.DiscardAsync(preview);
                    return null;
            }
        }
    }

    /// <summary>A focusable list row of three texts; its spoken name is the whole row. Problems and differences are also bold.</summary>
    private static ListViewItem Row(string automationName, bool emphasize, string first, string second, string third)
    {
        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
        var weight = emphasize ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
        string[] texts = [first, second, third];
        for (var i = 0; i < texts.Length; i++)
        {
            var text = new TextBlock { Text = texts[i], TextWrapping = TextWrapping.Wrap, FontWeight = weight };
            Grid.SetColumn(text, i);
            grid.Children.Add(text);
        }

        var item = new ListViewItem { Content = grid, IsTabStop = true };
        AutomationProperties.SetName(item, automationName);
        return item;
    }

    public static Task ShowComparisonAsync(XamlRoot root, ILocalizer l, IReadOnlyList<ComparisonRowView> rows, string verdict)
    {
        var panel = new StackPanel { Spacing = 8, MaxWidth = 720 };
        var heading = new TextBlock { Text = verdict, TextWrapping = TextWrapping.Wrap, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
        panel.Children.Add(heading);
        var list = new ListView { SelectionMode = ListViewSelectionMode.None };
        foreach (var row in rows)
        {
            list.Items.Add(Row(row.AutomationName + (row.Differs ? ", " + l.GetString("FileOp_Compare_Differs") : string.Empty), row.Differs, row.Field, row.First, row.Second));
        }

        AutomationProperties.SetName(list, l.GetString("FileOp_CompareRowsName"));
        panel.Children.Add(list);
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = l.GetString("FileOp_CompareTitle"),
            Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            CloseButtonText = l.GetString("Common_Ok"),
            DefaultButton = ContentDialogButton.Close,
        };
        return Dialogs.ShowAsync(dialog);
    }
}
