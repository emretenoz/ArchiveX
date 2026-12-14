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
    public static async Task<PreviewChoice> ShowPreviewAsync(XamlRoot root, ILocalizer l, FileOperationPreview preview, string? stepHeading = null)
    {
        ArgumentNullException.ThrowIfNull(preview);
        var panel = new StackPanel { Spacing = 8, MaxWidth = 640 };
        if (stepHeading is not null)
        {
            // ADR-168: a workflow step's preview says which step it is before anything else.
            var heading = new TextBlock { Text = stepHeading, TextWrapping = TextWrapping.Wrap, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
            AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
            AutomationProperties.SetAutomationId(heading, "WorkflowStepHeading");
            panel.Children.Add(heading);
        }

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

        // Phase 20 (ADR-154): with power tools on, an operation without a reversal path needs an explicit acknowledgement; the
        // approve button stays disabled until the box is ticked (Space on the focused box ticks it).
        CheckBox? acknowledge = null;
        if (preview.RequiresAcknowledgement)
        {
            acknowledge = new CheckBox { Content = new TextBlock { Text = preview.AcknowledgementText, TextWrapping = TextWrapping.Wrap }, Margin = new Thickness(0, 4, 0, 0) };
            AutomationProperties.SetName(acknowledge, preview.AcknowledgementText);
            AutomationProperties.SetAutomationId(acknowledge, "AcknowledgeIrreversible");
            panel.Children.Add(acknowledge);
        }

        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = preview.Title,
            Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            PrimaryButtonText = preview.PrimaryText,
            IsPrimaryButtonEnabled = preview.CanApprove && acknowledge is null,
            SecondaryButtonText = preview.HasConflicts ? l.GetString("FileOp_KeepBoth") : string.Empty,
            CloseButtonText = l.GetString("Common_Cancel"),
            DefaultButton = ContentDialogButton.Close,
        };
        if (acknowledge is not null)
        {
            acknowledge.Checked += (_, _) => dialog.IsPrimaryButtonEnabled = preview.CanApprove;
            acknowledge.Unchecked += (_, _) => dialog.IsPrimaryButtonEnabled = false;
        }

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

    /// <summary>
    /// Phase 20 completion (ADR-167), power tools only: where a copy or move goes. Returns null when cancelled; otherwise either the
    /// chosen preset, or no preset (the caller then shows the folder picker) and an optional name to save the picked folder under.
    /// Nothing is planned here; the preview and approval follow as usual. The default button is Cancel.
    /// </summary>
    public static async Task<(PresetRow? Preset, string? SaveName)?> ChooseTransferDestinationAsync(XamlRoot root, ILocalizer l, TransferPresetsViewModel vm)
    {
        ArgumentNullException.ThrowIfNull(vm);
        var panel = new StackPanel { Spacing = 10, MaxWidth = 560 };
        panel.Children.Add(new TextBlock { Text = l.GetString("TransferPreset_Explanation"), TextWrapping = TextWrapping.Wrap });

        var presets = new ComboBox { Header = l.GetString("TransferPreset_PresetLabel"), MinWidth = 320, PlaceholderText = l.GetString("TransferPreset_PresetNone") };
        foreach (var p in vm.Presets)
        {
            var item = new ComboBoxItem { Content = p.Name + " — " + p.Description, Tag = p };
            AutomationProperties.SetName(item, p.AutomationName);
            presets.Items.Add(item);
        }

        presets.IsEnabled = vm.HasPresets;
        AutomationProperties.SetAutomationId(presets, "TransferPreset");
        panel.Children.Add(presets);
        if (!vm.HasPresets)
        {
            panel.Children.Add(new TextBlock { Text = l.GetString("TransferPreset_NoPresets"), TextWrapping = TextWrapping.Wrap, Opacity = 0.85 });
        }

        var saveName = new TextBox { Header = l.GetString("TransferPreset_SaveNameLabel"), MaxLength = 100 };
        AutomationProperties.SetAutomationId(saveName, "TransferPresetSaveName");
        panel.Children.Add(saveName);

        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = vm.Title,
            Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            PrimaryButtonText = l.GetString("TransferPreset_UsePreset"),
            SecondaryButtonText = l.GetString("TransferPreset_ChooseFolder"),
            CloseButtonText = l.GetString("Common_Cancel"),
            DefaultButton = ContentDialogButton.Close,
            IsPrimaryButtonEnabled = false,
        };
        presets.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = presets.SelectedItem is ComboBoxItem { Tag: PresetRow };

        return await Dialogs.ShowAsync(dialog) switch
        {
            ContentDialogResult.Primary when presets.SelectedItem is ComboBoxItem { Tag: PresetRow row } => (row, null),
            ContentDialogResult.Secondary => (null, string.IsNullOrWhiteSpace(saveName.Text) ? null : saveName.Text.Trim()),
            _ => null,
        };
    }

    /// <summary>Phase 20 completion (ADR-168): which workflow to run on the selected items. Returns null when cancelled.</summary>
    public static async Task<PresetRow?> ChooseWorkflowAsync(XamlRoot root, ILocalizer l, WorkflowsViewModel vm)
    {
        ArgumentNullException.ThrowIfNull(vm);
        var panel = new StackPanel { Spacing = 10, MaxWidth = 560 };
        panel.Children.Add(new TextBlock { Text = l.GetString("Workflow_ChooseExplanation"), TextWrapping = TextWrapping.Wrap });
        var workflows = new ComboBox { Header = l.GetString("Workflow_ChooseLabel"), MinWidth = 320, PlaceholderText = l.GetString("Workflow_ChooseNone"), IsEnabled = vm.HasWorkflows };
        foreach (var w in vm.Workflows)
        {
            var item = new ComboBoxItem { Content = new TextBlock { Text = w.Name + "\n" + w.Description, TextWrapping = TextWrapping.Wrap }, Tag = w };
            AutomationProperties.SetName(item, w.AutomationName);
            workflows.Items.Add(item);
        }

        AutomationProperties.SetAutomationId(workflows, "WorkflowChoice");
        panel.Children.Add(workflows);
        if (!vm.HasWorkflows)
        {
            panel.Children.Add(new TextBlock { Text = l.GetString("Workflow_ChooseEmpty"), TextWrapping = TextWrapping.Wrap });
        }

        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = l.GetString("Workflow_ChooseTitle"),
            Content = panel,
            PrimaryButtonText = l.GetString("Workflow_ChooseStart"),
            CloseButtonText = l.GetString("Common_Cancel"),
            DefaultButton = ContentDialogButton.Close,
            IsPrimaryButtonEnabled = false,
        };
        workflows.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = workflows.SelectedItem is ComboBoxItem { Tag: PresetRow };
        return await Dialogs.ShowAsync(dialog) == ContentDialogResult.Primary && workflows.SelectedItem is ComboBoxItem { Tag: PresetRow row } ? row : null;
    }

    /// <summary>
    /// Phase 20 completion (ADR-168): builds a workflow from existing presets and saves it inside the dialog (a window shows one dialog at a
    /// time). Returns true when a workflow was saved. Nothing runs from here.
    /// </summary>
    public static async Task<bool> ShowWorkflowBuilderAsync(XamlRoot root, ILocalizer l, WorkflowsViewModel vm)
    {
        ArgumentNullException.ThrowIfNull(vm);
        var saved = false;
        var panel = new StackPanel { Spacing = 10, MaxWidth = 600 };
        panel.Children.Add(new TextBlock { Text = l.GetString("Workflow_BuilderExplanation"), TextWrapping = TextWrapping.Wrap });

        var choiceRow = new Grid { ColumnSpacing = 8 };
        choiceRow.ColumnDefinitions.Add(new ColumnDefinition());
        choiceRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var choices = new ComboBox { Header = l.GetString("Workflow_BuilderChoiceLabel"), HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var c in vm.StepChoices)
        {
            var item = new ComboBoxItem { Content = c.Name + " — " + c.Description, Tag = c };
            AutomationProperties.SetName(item, c.AutomationName);
            choices.Items.Add(item);
        }

        AutomationProperties.SetAutomationId(choices, "WorkflowStepChoice");
        var add = new Button { Content = l.GetString("Workflow_BuilderAddStep"), VerticalAlignment = VerticalAlignment.Bottom, IsEnabled = false };
        Grid.SetColumn(add, 1);
        choiceRow.Children.Add(choices);
        choiceRow.Children.Add(add);
        panel.Children.Add(choiceRow);
        if (vm.StepChoices.Count == 0)
        {
            panel.Children.Add(new TextBlock { Text = l.GetString("Workflow_BuilderNoChoices"), TextWrapping = TextWrapping.Wrap });
        }

        var stepsHeader = new TextBlock { Text = l.GetString("Workflow_BuilderStepsLabel"), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        AutomationProperties.SetHeadingLevel(stepsHeader, AutomationHeadingLevel.Level2);
        panel.Children.Add(stepsHeader);
        var steps = new StackPanel { Spacing = 4 };
        panel.Children.Add(steps);
        var validation = new TextBlock { TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetLiveSetting(validation, AutomationLiveSetting.Polite);
        panel.Children.Add(validation);
        var name = new TextBox { Header = l.GetString("Workflow_BuilderNameLabel"), MaxLength = 100 };
        AutomationProperties.SetAutomationId(name, "WorkflowName");
        panel.Children.Add(name);
        var message = new TextBlock { TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetLiveSetting(message, AutomationLiveSetting.Polite);
        panel.Children.Add(message);

        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = l.GetString("Workflow_BuilderTitle"),
            Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            PrimaryButtonText = l.GetString("Workflow_BuilderSave"),
            CloseButtonText = l.GetString("Common_Close"),
            DefaultButton = ContentDialogButton.Close,
        };

        void Refresh()
        {
            steps.Children.Clear();
            for (var i = 0; i < vm.Steps.Count; i++)
            {
                var index = i;
                var number = (i + 1).ToString(System.Globalization.CultureInfo.CurrentCulture);
                var row = new Grid { ColumnSpacing = 6 };
                row.ColumnDefinitions.Add(new ColumnDefinition());
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.Children.Add(new TextBlock { Text = number + ". " + vm.Steps[i].Name + " — " + vm.Steps[i].Description, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
                var up = new Button { Content = new FontIcon { Glyph = "\uE70E", FontSize = 12 }, IsEnabled = i > 0 };
                AutomationProperties.SetName(up, l.Format("Workflow_BuilderMoveUp", number));
                ToolTipService.SetToolTip(up, l.Format("Workflow_BuilderMoveUp", number));
                up.Click += (_, _) => { vm.MoveStepUp(index); Refresh(); };
                var remove = new Button { Content = new FontIcon { Glyph = "\uE711", FontSize = 12 } };
                AutomationProperties.SetName(remove, l.Format("Workflow_BuilderRemoveStep", number));
                ToolTipService.SetToolTip(remove, l.Format("Workflow_BuilderRemoveStep", number));
                remove.Click += (_, _) => { vm.RemoveStep(index); Refresh(); };
                Grid.SetColumn(up, 1);
                Grid.SetColumn(remove, 2);
                row.Children.Add(up);
                row.Children.Add(remove);
                steps.Children.Add(row);
            }

            validation.Text = vm.ValidationText;
            message.Text = vm.Message;
            add.IsEnabled = vm.CanAddStep && choices.SelectedItem is ComboBoxItem { Tag: PresetRow };
            dialog.IsPrimaryButtonEnabled = vm.IsValid && !string.IsNullOrWhiteSpace(name.Text);
        }

        choices.SelectionChanged += (_, _) => Refresh();
        name.TextChanged += (_, _) => Refresh();
        add.Click += (_, _) =>
        {
            if (choices.SelectedItem is ComboBoxItem { Tag: PresetRow row })
            {
                vm.AddStep(row);
                Refresh();
            }
        };
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            try
            {
                saved |= await vm.SaveAsync(name.Text);
                if (!saved)
                {
                    args.Cancel = true; // keep the dialog open with the reason shown
                }
            }
            finally
            {
                Refresh();
                deferral.Complete();
            }
        };
        Refresh();
        await Dialogs.ShowAsync(dialog);
        return saved;
    }

    /// <summary>
    /// Phase 20 completion (ADR-169): names the current arrangement — start page, hidden sections, library layout — and saves it as a
    /// workspace inside the dialog. Saving does not switch to it. Returns true when a workspace was saved.
    /// </summary>
    public static async Task<bool> ShowWorkspaceEditorAsync(XamlRoot root, ILocalizer l, WorkspacesViewModel vm)
    {
        ArgumentNullException.ThrowIfNull(vm);
        var saved = false;
        var panel = new StackPanel { Spacing = 10, MaxWidth = 560 };
        panel.Children.Add(new TextBlock { Text = l.GetString("Workspace_EditorExplanation"), TextWrapping = TextWrapping.Wrap });
        var name = new TextBox { Header = l.GetString("Workspace_NameLabel"), MaxLength = WorkspacesViewModel.MaxNameLength };
        AutomationProperties.SetAutomationId(name, "WorkspaceName");
        panel.Children.Add(name);

        var start = new ComboBox { Header = l.GetString("Workspace_StartLabel"), HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var option in vm.StartPages)
        {
            start.Items.Add(new ComboBoxItem { Content = option.Label });
        }

        start.SelectedIndex = vm.NewStartPageIndex;
        AutomationProperties.SetAutomationId(start, "WorkspaceStartPage");
        panel.Children.Add(start);

        var layout = new ComboBox { Header = l.GetString("Workspace_LayoutLabel"), HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var choice in vm.LayoutChoices)
        {
            layout.Items.Add(new ComboBoxItem { Content = choice });
        }

        layout.SelectedIndex = vm.NewLayoutIndex;
        AutomationProperties.SetAutomationId(layout, "WorkspaceLayout");
        panel.Children.Add(layout);

        var hiddenHeader = new TextBlock { Text = l.GetString("Workspace_HiddenLabel"), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        AutomationProperties.SetHeadingLevel(hiddenHeader, AutomationHeadingLevel.Level2);
        panel.Children.Add(hiddenHeader);
        panel.Children.Add(new TextBlock { Text = l.GetString("Workspace_HiddenNote"), TextWrapping = TextWrapping.Wrap });
        var sections = new StackPanel { Spacing = 0 };
        foreach (var section in vm.Sections)
        {
            var box = new CheckBox { Content = section.Label, IsChecked = section.IsHidden, Tag = section };
            sections.Children.Add(box);
        }

        panel.Children.Add(sections);
        var validation = new TextBlock { TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetLiveSetting(validation, AutomationLiveSetting.Polite);
        panel.Children.Add(validation);

        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = l.GetString("Workspace_EditorTitle"),
            Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            PrimaryButtonText = l.GetString("Workspace_EditorSave"),
            CloseButtonText = l.GetString("Common_Close"),
            DefaultButton = ContentDialogButton.Close,
        };

        void Refresh()
        {
            vm.NewName = name.Text;
            vm.NewStartPageIndex = start.SelectedIndex;
            vm.NewLayoutIndex = Math.Max(0, layout.SelectedIndex);
            foreach (var box in sections.Children.OfType<CheckBox>())
            {
                ((WorkspaceSectionOption)box.Tag).IsHidden = box.IsChecked == true;
            }

            dialog.IsPrimaryButtonEnabled = vm.Validate();
            validation.Text = string.IsNullOrWhiteSpace(name.Text) ? string.Empty : vm.Validation; // no complaint before anything is typed
        }

        name.TextChanged += (_, _) => Refresh();
        start.SelectionChanged += (_, _) => Refresh();
        layout.SelectionChanged += (_, _) => Refresh();
        foreach (var box in sections.Children.OfType<CheckBox>())
        {
            box.Checked += (_, _) => Refresh();
            box.Unchecked += (_, _) => Refresh();
        }

        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            try
            {
                Refresh();
                saved |= await vm.SaveAsync();
                if (!saved)
                {
                    args.Cancel = true; // keep the dialog open with the reason shown
                    validation.Text = vm.Validation;
                }
            }
            finally
            {
                deferral.Complete();
            }
        };
        Refresh();
        await Dialogs.ShowAsync(dialog);
        return saved;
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

    /// <summary>
    /// Phase 20 bulk rename: the naming rules. Returns true when the user asked for the preview (nothing has changed then; the preview
    /// dialog follows). The view model validates as the user types and shows an example; all text comes from the resources.
    /// </summary>
    public static async Task<bool> ShowRenameAsync(XamlRoot root, ILocalizer l, RenameDialogViewModel vm)
    {
        ArgumentNullException.ThrowIfNull(vm);
        await vm.LoadPresetsAsync();
        var panel = new StackPanel { Spacing = 10, MaxWidth = 640 };
        panel.Children.Add(new TextBlock { Text = l.GetString("Rename_Explanation"), TextWrapping = TextWrapping.Wrap });

        var presets = new ComboBox { Header = l.GetString("Rename_PresetLabel"), MinWidth = 320, PlaceholderText = l.GetString("Rename_PresetNone") };
        foreach (var p in vm.Presets)
        {
            var item = new ComboBoxItem { Content = p.Name, Tag = p };
            AutomationProperties.SetName(item, p.AutomationName);
            presets.Items.Add(item);
        }

        AutomationProperties.SetAutomationId(presets, "RenamePreset");
        panel.Children.Add(presets);

        var template = new TextBox { Header = l.GetString("Rename_TemplateLabel"), Text = vm.Template, MaxLength = 255 };
        AutomationProperties.SetAutomationId(template, "RenameTemplate");
        AutomationProperties.SetHelpText(template, vm.TokenHelp);
        panel.Children.Add(template);
        panel.Children.Add(new TextBlock { Text = vm.TokenHelp, TextWrapping = TextWrapping.Wrap, Opacity = 0.85 });
        var validation = new TextBlock { TextWrapping = TextWrapping.Wrap, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        AutomationProperties.SetLiveSetting(validation, AutomationLiveSetting.Polite);
        AutomationProperties.SetAutomationId(validation, "RenameValidation");
        panel.Children.Add(validation);
        var example = new TextBlock { TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetAutomationId(example, "RenameExample");
        panel.Children.Add(example);

        var findRow = new Grid { ColumnSpacing = 8 };
        findRow.ColumnDefinitions.Add(new ColumnDefinition());
        findRow.ColumnDefinitions.Add(new ColumnDefinition());
        var find = new TextBox { Header = l.GetString("Rename_FindLabel"), Text = vm.Find, MaxLength = 255 };
        var replace = new TextBox { Header = l.GetString("Rename_ReplaceLabel"), Text = vm.Replace, MaxLength = 255 };
        AutomationProperties.SetAutomationId(find, "RenameFind");
        AutomationProperties.SetAutomationId(replace, "RenameReplace");
        Grid.SetColumn(replace, 1);
        findRow.Children.Add(find);
        findRow.Children.Add(replace);
        panel.Children.Add(findRow);
        var matchCase = new CheckBox { Content = l.GetString("Rename_MatchCase"), IsChecked = vm.MatchCase };
        panel.Children.Add(matchCase);

        ComboBox Choice(string header, string id, int selected, params string[] keys)
        {
            var box = new ComboBox { Header = l.GetString(header), MinWidth = 240 };
            foreach (var k in keys)
            {
                box.Items.Add(l.GetString(k));
            }

            box.SelectedIndex = selected;
            AutomationProperties.SetAutomationId(box, id);
            return box;
        }

        var caseBox = Choice("Rename_CaseLabel", "RenameCase", vm.CaseIndex, "Rename_Case_Keep", "Rename_Case_Lower", "Rename_Case_Upper", "Rename_Case_Title");
        var extBox = Choice("Rename_ExtCaseLabel", "RenameExtensionCase", vm.ExtensionCaseIndex, "Rename_ExtCase_Keep", "Rename_ExtCase_Lower", "Rename_ExtCase_Upper");
        var orderBox = Choice("Rename_OrderLabel", "RenameOrder", vm.OrderIndex, "Rename_Order_Name", "Rename_Order_Modified", "Rename_Order_Taken");
        var counter = new NumberBox
        {
            Header = l.GetString("Rename_CounterLabel"), Value = vm.CounterStart, Minimum = 0, Maximum = 1_000_000_000, SmallChange = 1,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact, MinWidth = 160,
        };
        AutomationProperties.SetAutomationId(counter, "RenameCounter");
        var choices = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, ItemWidth = 300 };
        foreach (var c in new FrameworkElement[] { caseBox, extBox, orderBox, counter })
        {
            c.Margin = new Thickness(0, 0, 12, 8);
            choices.Children.Add(c);
        }

        panel.Children.Add(choices);
        var related = new CheckBox { Content = new TextBlock { Text = l.GetString("Rename_KeepRelated"), TextWrapping = TextWrapping.Wrap }, IsChecked = vm.KeepRelatedTogether };
        AutomationProperties.SetName(related, l.GetString("Rename_KeepRelated"));
        var keepBoth = new CheckBox { Content = new TextBlock { Text = l.GetString("Rename_KeepBoth"), TextWrapping = TextWrapping.Wrap }, IsChecked = vm.KeepBoth };
        AutomationProperties.SetName(keepBoth, l.GetString("Rename_KeepBoth"));
        panel.Children.Add(related);
        panel.Children.Add(keepBoth);

        // Saving a preset happens inside this dialog (a window shows one dialog at a time).
        var presetRow = new Grid { ColumnSpacing = 8 };
        presetRow.ColumnDefinitions.Add(new ColumnDefinition());
        presetRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var presetName = new TextBox { Header = l.GetString("Rename_PresetNameLabel"), MaxLength = 100 };
        var save = new Button { Content = l.GetString("Rename_SavePreset"), VerticalAlignment = VerticalAlignment.Bottom, IsEnabled = false };
        Grid.SetColumn(save, 1);
        presetRow.Children.Add(presetName);
        presetRow.Children.Add(save);
        panel.Children.Add(presetRow);
        var presetMessage = new TextBlock { TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetLiveSetting(presetMessage, AutomationLiveSetting.Polite);
        panel.Children.Add(presetMessage);

        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = l.GetString("Rename_Title"),
            Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            PrimaryButtonText = l.GetString("Rename_Preview"),
            CloseButtonText = l.GetString("Common_Cancel"),
            DefaultButton = ContentDialogButton.Close,
        };

        void Refresh()
        {
            validation.Text = vm.ValidationText;
            validation.Visibility = vm.ValidationText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            example.Text = vm.ExampleText;
            presetMessage.Text = vm.PresetMessage;
            dialog.IsPrimaryButtonEnabled = vm.IsValid;
            save.IsEnabled = vm.IsValid && !string.IsNullOrWhiteSpace(presetName.Text);
        }

        void Load()
        {
            template.Text = vm.Template;
            find.Text = vm.Find;
            replace.Text = vm.Replace;
            matchCase.IsChecked = vm.MatchCase;
            caseBox.SelectedIndex = vm.CaseIndex;
            extBox.SelectedIndex = vm.ExtensionCaseIndex;
            orderBox.SelectedIndex = vm.OrderIndex;
            counter.Value = vm.CounterStart;
            related.IsChecked = vm.KeepRelatedTogether;
            keepBoth.IsChecked = vm.KeepBoth;
            Refresh();
        }

        template.TextChanged += (_, _) => { vm.Template = template.Text; Refresh(); };
        find.TextChanged += (_, _) => { vm.Find = find.Text; Refresh(); };
        replace.TextChanged += (_, _) => { vm.Replace = replace.Text; Refresh(); };
        matchCase.Click += (_, _) => { vm.MatchCase = matchCase.IsChecked == true; Refresh(); };
        caseBox.SelectionChanged += (_, _) => { vm.CaseIndex = Math.Max(0, caseBox.SelectedIndex); Refresh(); };
        extBox.SelectionChanged += (_, _) => { vm.ExtensionCaseIndex = Math.Max(0, extBox.SelectedIndex); Refresh(); };
        orderBox.SelectionChanged += (_, _) => vm.OrderIndex = Math.Max(0, orderBox.SelectedIndex);
        counter.ValueChanged += (_, _) => { vm.CounterStart = double.IsNaN(counter.Value) ? 1 : counter.Value; Refresh(); };
        related.Click += (_, _) => vm.KeepRelatedTogether = related.IsChecked == true;
        keepBoth.Click += (_, _) => vm.KeepBoth = keepBoth.IsChecked == true;
        presetName.TextChanged += (_, _) => Refresh();
        presets.SelectionChanged += (_, _) =>
        {
            if (presets.SelectedItem is ComboBoxItem { Tag: PresetRow row })
            {
                vm.Apply(row.Preset);
                Load();
            }
        };
        save.Click += async (_, _) =>
        {
            if (await vm.SaveAsPresetAsync(presetName.Text))
            {
                presetName.Text = string.Empty;
            }

            Refresh();
        };
        Refresh();
        return await Dialogs.ShowAsync(dialog) == ContentDialogResult.Primary && vm.IsValid;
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
