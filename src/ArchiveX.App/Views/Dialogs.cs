using ArchiveX.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace ArchiveX.App.Views;

/// <summary>Small reusable dialogs (name prompts, tag editor, confirmations).</summary>
internal static class Dialogs
{
    /// <summary>Tag colors that stay readable on light and dark backgrounds.</summary>
    public static readonly string[] TagColors =
        ["#E74856", "#F7630C", "#FFB900", "#16C60C", "#0E8C96", "#0078D4", "#8764B8", "#E3008C", "#7A7574"];

    /// <summary>Phase 18: spoken names for <see cref="TagColors"/> (same order); a screen reader read "#E74856" before.</summary>
    private static readonly string[] TagColorKeys =
        ["Tags_ColorRed", "Tags_ColorOrange", "Tags_ColorYellow", "Tags_ColorGreen", "Tags_ColorTeal", "Tags_ColorBlue", "Tags_ColorPurple", "Tags_ColorPink", "Tags_ColorGray"];

    /// <summary>
    /// Shows a dialog unless one is already open. A window can show only one <see cref="ContentDialog"/> at a time: a second
    /// <c>ShowAsync</c> throws, and the click handlers that end up here are <c>async void</c>, so a double click on "Restore"
    /// (whose validation takes a while before its dialog appears) or a shortcut pressed while a dialog was open ended the
    /// process. The second request is answered like "Cancel". UI thread only.
    /// </summary>
    public static Task<ContentDialogResult> ShowAsync(ContentDialog dialog) =>
        DialogGate.Main.RunAsync(async () =>
        {
            // Check #2 (CHECK2-013): remember where keyboard focus was, so it can be put back if closing the dialog leaves none.
            var before = dialog.XamlRoot is { } root ? FocusManager.GetFocusedElement(root) as Control : null;
            try
            {
                return await dialog.ShowAsync();
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                return ContentDialogResult.None; // the window is closing, or a dialog this helper does not know about is open
            }
            finally
            {
                if (before is { IsLoaded: true } && dialog.XamlRoot is { } after && FocusManager.GetFocusedElement(after) is null)
                {
                    before.Focus(FocusState.Programmatic);
                }
            }
        }, ContentDialogResult.None);

    /// <summary>
    /// Check #2 (CHECK2-013): after a confirmed action removed the focused row, keyboard focus goes to the row now at the same position
    /// (or the last one), or to <paramref name="fallback"/> when the list is empty — never nowhere.
    /// </summary>
    public static void FocusAfterRemoval(ListViewBase list, int index, Control fallback)
    {
        ArgumentNullException.ThrowIfNull(list);
        ArgumentNullException.ThrowIfNull(fallback);
        list.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (list.Items.Count == 0)
            {
                fallback.Focus(FocusState.Keyboard);
                return;
            }

            var target = Math.Clamp(index, 0, list.Items.Count - 1);
            list.SelectedIndex = target;
            if (list.ContainerFromIndex(target) is Control row)
            {
                row.Focus(FocusState.Keyboard);
            }
            else
            {
                list.Focus(FocusState.Keyboard);
            }
        });
    }

    /// <summary>True while a dialog is shown (keyboard shortcuts do nothing then).</summary>
    public static bool IsOpen => DialogGate.Main.IsOpen;

    public static async Task<string?> PromptTextAsync(XamlRoot root, ILocalizer l, string title, string placeholder, string primary, string? initial = null)
    {
        var box = new TextBox { PlaceholderText = placeholder, Text = initial ?? string.Empty, MinWidth = 320, MaxLength = 200 };
        box.SelectAll();
        var dialog = Create(root, l, title, box, primary);
        box.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(box.Text);
        dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(box.Text);
        return await Dialogs.ShowAsync(dialog) == ContentDialogResult.Primary ? box.Text.Trim() : null;
    }

    /// <summary>Name plus color. Returns null when cancelled.</summary>
    public static async Task<(string Name, string? Color)?> PromptTagAsync(XamlRoot root, ILocalizer l, string title, string primary, string? initialName = null, string? initialColor = null)
    {
        var box = new TextBox
        {
            Header = l.GetString("Tags_NameHeader"),
            PlaceholderText = l.GetString("Tags_NamePlaceholder"),
            Text = initialName ?? string.Empty,
            MinWidth = 320,
            MaxLength = 100,
        };
        var colors = new RadioButtons { Header = l.GetString("Tags_ColorHeader"), MaxColumns = 10 };
        colors.Items.Add(ColorChoice(null, l.GetString("Tags_NoColor")));
        for (var i = 0; i < TagColors.Length; i++)
        {
            colors.Items.Add(ColorChoice(TagColors[i], l.GetString(TagColorKeys[i])));
        }

        colors.SelectedIndex = initialColor is null ? 0 : Math.Max(0, Array.IndexOf(TagColors, initialColor) + 1);

        var panel = new StackPanel { Spacing = 16 };
        panel.Children.Add(box);
        panel.Children.Add(colors);
        var dialog = Create(root, l, title, panel, primary);
        box.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(box.Text);
        dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(box.Text);
        if (await Dialogs.ShowAsync(dialog) != ContentDialogResult.Primary)
        {
            return null;
        }

        var color = colors.SelectedItem is FrameworkElement { Tag: string selectedHex } ? selectedHex : null;
        return (box.Text.Trim(), color);
    }

    /// <summary>
    /// A yes/no confirmation. Check #2 (CHECK2-013): every confirmation starts on "Cancel" and Enter means "Cancel" — a confirmation is
    /// asked because the action matters, and Delete followed by Enter deleted a tag before. The action needs a deliberate Tab or click.
    /// </summary>
    public static async Task<bool> ConfirmAsync(XamlRoot root, ILocalizer l, string title, string content, string primary)
    {
        var dialog = Create(root, l, title, new TextBlock { Text = content, TextWrapping = TextWrapping.Wrap, MaxWidth = 460 }, primary);
        dialog.DefaultButton = ContentDialogButton.Close;
        return await Dialogs.ShowAsync(dialog) == ContentDialogResult.Primary;
    }

    /// <summary>Confirmation for consequential actions (restore, cancel, clear): Enter and the highlighted button mean "Cancel".</summary>
    public static Task<bool> ConfirmConsequentialAsync(XamlRoot root, ILocalizer l, string title, string content, string primary) =>
        ConfirmAsync(root, l, title, content, primary);

    public static Task ShowErrorAsync(XamlRoot root, ILocalizer l, string message)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = l.GetString("Common_ErrorTitle"),
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 460 },
            CloseButtonText = l.GetString("Common_Ok"),
            DefaultButton = ContentDialogButton.Close,
        };
        return ShowAsync(dialog);
    }

    private static ContentDialog Create(XamlRoot root, ILocalizer l, string title, object content, string primary) => new()
    {
        XamlRoot = root,
        Title = title,
        Content = content,
        PrimaryButtonText = primary,
        CloseButtonText = l.GetString("Common_Cancel"),
        DefaultButton = ContentDialogButton.Primary,
    };

    /// <summary>
    /// One color option. Phase 18: an explicit <see cref="RadioButton"/> carries the spoken name — RadioButtons wraps any other item in a
    /// container of its own, which left the name on the inner ellipse and the radio buttons unnamed (Axe.Windows NameNotNull).
    /// </summary>
    private static RadioButton ColorChoice(string? hex, string name)
    {
        var choice = new RadioButton
        {
            Tag = hex,
            Content = hex is null
                ? new TextBlock { Text = name }
                : new Ellipse { Width = 18, Height = 18, Fill = new SolidColorBrush(HexColorToBrushConverter.Parse(hex)) },
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(choice, name);
        ToolTipService.SetToolTip(choice, name);
        return choice;
    }
}
