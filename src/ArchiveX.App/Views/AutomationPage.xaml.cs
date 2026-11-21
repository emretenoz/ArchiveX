using ArchiveX.App.Services;
using ArchiveX.App.ViewModels;
using ArchiveX.Domain.Automation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;

namespace ArchiveX.App.Views;

/// <summary>
/// Automation (Phase 14): rules, dry-run preview, history with undo, folder watching and scheduled scans. The rule editor shows
/// conditions, actions and triggers separately; a new rule is saved disabled unless "Enabled" is ticked on purpose.
/// </summary>
public sealed partial class AutomationPage : Page
{
    private static readonly AutomationActionKind[] Kinds = Enum.GetValues<AutomationActionKind>();

    private readonly ILocalizer _l;
    private bool _loading;

    public AutomationPage()
    {
        ViewModel = App.Services.GetRequiredService<AutomationViewModel>();
        _l = App.Services.GetRequiredService<ILocalizer>();
        InitializeComponent();
    }

    public AutomationViewModel ViewModel { get; }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _loading = true;
        await ViewModel.LoadAsync();
        _loading = false;
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        ViewModel.Dispose();
    }

    private async void OnRefreshInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        await ViewModel.LoadAsync();
    }

    private void OnNewInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (!Dialogs.IsOpen)
        {
            OnNewClick(sender, new RoutedEventArgs());
        }
    }

    // ------------------------------------------------------------------ rules

    private async void OnNewClick(object sender, RoutedEventArgs e) => await EditRuleAsync(null, null);

    private async void OnEditClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedRule is { IsValid: true } row && await ViewModel.GetEditorInputAsync(row.Id) is { } input)
        {
            await EditRuleAsync(row.Id, input);
        }
    }

    private void OnRulesDoubleTapped(object sender, DoubleTappedRoutedEventArgs e) => OnEditClick(sender, e);

    private async void OnToggleClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedRule is not { IsValid: true } row)
        {
            return;
        }

        if (!row.IsEnabled && !await Dialogs.ConfirmAsync(XamlRoot, _l, _l.GetString("Automation_EnableTitle"), _l.Format("Automation_EnableText", row.Name, row.TriggersText), _l.GetString("Automation_EnableConfirm")))
        {
            return;
        }

        await ViewModel.SetEnabledAsync(row.Id, !row.IsEnabled);
    }

    private async void OnUpClick(object sender, RoutedEventArgs e) => await ViewModel.MoveSelectedAsync(-1);

    private async void OnDownClick(object sender, RoutedEventArgs e) => await ViewModel.MoveSelectedAsync(1);

    private async void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedRule is { } row
            && await Dialogs.ConfirmConsequentialAsync(XamlRoot, _l, _l.GetString("Automation_DeleteTitle"), _l.Format("Automation_DeleteConfirmText", row.Name), _l.GetString("Automation_DeleteConfirm")))
        {
            await ViewModel.DeleteSelectedAsync();
        }
    }

    private async void OnPreviewClick(object sender, RoutedEventArgs e) => await ViewModel.PreviewAsync(all: false);

    private async void OnPreviewAllClick(object sender, RoutedEventArgs e) => await ViewModel.PreviewAsync(all: true);

    private async void OnRunClick(object sender, RoutedEventArgs e) => await ConfirmRunAsync(all: false);

    private async void OnRunAllClick(object sender, RoutedEventArgs e) => await ConfirmRunAsync(all: true);

    private async Task ConfirmRunAsync(bool all)
    {
        if (await Dialogs.ConfirmAsync(XamlRoot, _l, _l.GetString("Automation_RunTitle"), _l.GetString(all ? "Automation_RunAllConfirmText" : "Automation_RunConfirmText"), _l.GetString("Automation_RunText/Text")))
        {
            await ViewModel.RunNowAsync(all);
        }
    }

    private async void OnMoreClick(object sender, RoutedEventArgs e) => await ViewModel.LoadMorePreviewAsync();

    private async void OnApplyClick(object sender, RoutedEventArgs e)
    {
        if (await Dialogs.ConfirmAsync(XamlRoot, _l, _l.GetString("Automation_ApplyTitle"), _l.GetString("Automation_ApplyConfirmText"), _l.GetString("Automation_ApplyText/Text")))
        {
            await ViewModel.ApplyPreviewAsync();
        }
    }

    // ------------------------------------------------------------------ history

    private async void OnShowRunClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedRun is { } row)
        {
            await ViewModel.ShowPreviewAsync(row.Id);
        }
    }

    private async void OnRevertClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedRun is { CanRevert: true }
            && await Dialogs.ConfirmConsequentialAsync(XamlRoot, _l, _l.GetString("Automation_RevertTitle"), _l.GetString("Automation_RevertConfirmText"), _l.GetString("Automation_RevertText/Text")))
        {
            await ViewModel.RevertSelectedAsync();
        }
    }

    private async void OnCancelClick(object sender, RoutedEventArgs e) => await ViewModel.CancelSelectedAsync();

    // ------------------------------------------------------------------ watching and schedules

    private async void OnWatchToggled(object sender, RoutedEventArgs e)
    {
        if (!_loading && WatchSwitch.IsOn != ViewModel.WatchingEnabled)
        {
            await ViewModel.SetWatchingAsync(WatchSwitch.IsOn);
        }
    }

    private async void OnNewScheduleClick(object sender, RoutedEventArgs e) => await EditScheduleAsync(null, null);

    private async void OnEditScheduleClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedSchedule is { } row && await ViewModel.GetScheduleInputAsync(row.Id) is { } input)
        {
            await EditScheduleAsync(row.Id, input);
        }
    }

    private async void OnDeleteScheduleClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedSchedule is { } row
            && await Dialogs.ConfirmConsequentialAsync(XamlRoot, _l, _l.GetString("Automation_DeleteScheduleTitle"), row.Text, _l.GetString("Automation_DeleteConfirm")))
        {
            await ViewModel.DeleteSelectedScheduleAsync();
        }
    }

    // ------------------------------------------------------------------ rule editor

    private sealed class ActionLine
    {
        public required ComboBox Kind { get; init; }

        public required ComboBox Target { get; init; }

        public required Grid Row { get; init; }
    }

    private async Task EditRuleAsync(Guid? id, RuleEditorInput? input)
    {
        var name = new TextBox { Header = _l.GetString("Automation_NameHeader"), Text = input?.Name ?? string.Empty, MaxLength = AutomationRule.MaxNameLength };
        var description = new TextBox { Header = _l.GetString("Automation_DescriptionHeader"), Text = input?.Description ?? string.Empty, MaxLength = AutomationRule.MaxDescriptionLength, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap };
        var condition = new TextBox
        {
            PlaceholderText = _l.GetString("Automation_ConditionPlaceholder"),
            Text = input?.ConditionText ?? string.Empty,
            AcceptsReturn = false,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"),
        };
        AutomationProperties.SetName(condition, _l.GetString("Automation_ConditionHeader"));
        var conditionHelp = new TextBlock { Text = _l.GetString("Automation_ConditionHelp"), TextWrapping = TextWrapping.Wrap, Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["MutedBodyStyle"] };
        var actionsPanel = new StackPanel { Spacing = 8 };
        var lines = new List<ActionLine>();
        var addAction = new Button { Content = _l.GetString("Automation_AddAction") };
        var afterImport = new CheckBox { Content = _l.GetString("Automation_TriggerImportOption"), IsChecked = input?.AfterImport == true };
        var afterScan = new CheckBox { Content = _l.GetString("Automation_TriggerScanOption"), IsChecked = input?.AfterScan == true };
        var enabled = new CheckBox { Content = _l.GetString("Automation_EnabledOption"), IsChecked = input?.IsEnabled == true };
        var safety = new TextBlock { Text = _l.GetString("Automation_SafetyText"), TextWrapping = TextWrapping.Wrap, Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["MutedBodyStyle"] };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = (Microsoft.UI.Xaml.Media.Brush)Microsoft.UI.Xaml.Application.Current.Resources["SystemFillColorCriticalBrush"], Visibility = Visibility.Collapsed };

        void AddLine(ActionDraft? draft)
        {
            if (lines.Count >= AutomationRule.MaxActions)
            {
                return;
            }

            var kind = new ComboBox { MinWidth = 220 };
            AutomationProperties.SetName(kind, _l.GetString("Automation_ActionKindHeader"));
            foreach (var k in Kinds)
            {
                kind.Items.Add(new ComboBoxItem { Content = ViewModel.ActionKindText(k), Tag = k });
            }

            var target = new ComboBox { MinWidth = 200 };
            AutomationProperties.SetName(target, _l.GetString("Automation_ActionTargetHeader"));
            var remove = new Button { Content = new FontIcon { Glyph = "", FontSize = 12 } };
            AutomationProperties.SetName(remove, _l.GetString("Automation_RemoveAction"));
            ToolTipService.SetToolTip(remove, _l.GetString("Automation_RemoveAction"));
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(target, 1);
            Grid.SetColumn(remove, 2);
            row.Children.Add(kind);
            row.Children.Add(target);
            row.Children.Add(remove);
            var line = new ActionLine { Kind = kind, Target = target, Row = row };

            void FillTargets(Guid? selected)
            {
                target.Items.Clear();
                var k = kind.SelectedItem is ComboBoxItem { Tag: AutomationActionKind ak } ? ak : AutomationActionKind.AddTag;
                var slot = AutomationAction.SlotOf(k);
                target.IsEnabled = slot != AutomationSlotKind.Favorite;
                var options = slot switch
                {
                    AutomationSlotKind.Tag => ViewModel.TagOptions,
                    AutomationSlotKind.Collection => ViewModel.CollectionOptions,
                    _ => [],
                };
                foreach (var option in options)
                {
                    target.Items.Add(new ComboBoxItem { Content = option.Label, Tag = option.Id });
                }

                target.PlaceholderText = slot == AutomationSlotKind.Favorite ? string.Empty : _l.GetString(options.Count == 0 ? "Automation_NoTargets" : "Automation_ChooseTarget");
                target.SelectedItem = target.Items.OfType<ComboBoxItem>().FirstOrDefault(i => i.Tag is Guid g && g == selected);
            }

            kind.SelectionChanged += (_, _) => FillTargets(null);
            kind.SelectedIndex = Math.Max(0, Array.IndexOf(Kinds, draft?.Kind ?? AutomationActionKind.AddTag));
            FillTargets(draft?.TargetId);
            remove.Click += (_, _) =>
            {
                lines.Remove(line);
                actionsPanel.Children.Remove(row);
                addAction.IsEnabled = true;
            };
            lines.Add(line);
            actionsPanel.Children.Add(row);
            addAction.IsEnabled = lines.Count < AutomationRule.MaxActions;
        }

        foreach (var action in input?.Actions ?? [new ActionDraft(AutomationActionKind.AddTag, null)])
        {
            AddLine(action);
        }

        addAction.Click += (_, _) => AddLine(null);

        var panel = new StackPanel { Spacing = 12, Width = 600 };
        panel.Children.Add(name);
        panel.Children.Add(description);
        panel.Children.Add(Header("Automation_ConditionSection"));
        panel.Children.Add(condition);
        panel.Children.Add(conditionHelp);
        panel.Children.Add(Header("Automation_ActionsSection"));
        panel.Children.Add(actionsPanel);
        panel.Children.Add(addAction);
        panel.Children.Add(Header("Automation_TriggersSection"));
        panel.Children.Add(new TextBlock { Text = _l.GetString("Automation_TriggersHelp"), TextWrapping = TextWrapping.Wrap, Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["MutedBodyStyle"] });
        panel.Children.Add(afterImport);
        panel.Children.Add(afterScan);
        panel.Children.Add(enabled);
        panel.Children.Add(safety);
        panel.Children.Add(error);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = _l.GetString(id is null ? "Automation_NewTitle" : "Automation_EditTitle"),
            Content = new ScrollViewer { Content = panel, MaxHeight = 560 },
            PrimaryButtonText = _l.GetString("Common_Save"),
            CloseButtonText = _l.GetString("Common_Cancel"),
            DefaultButton = ContentDialogButton.Primary,
        };
        dialog.Resources["ContentDialogMaxWidth"] = 720.0; // the editor needs more than the default 548 px (walk finding: clipped right edge)
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            try
            {
                var result = new RuleEditorInput(name.Text, description.Text, condition.Text,
                    lines.Select(l => new ActionDraft(l.Kind.SelectedItem is ComboBoxItem { Tag: AutomationActionKind k } ? k : AutomationActionKind.AddTag,
                        l.Target.SelectedItem is ComboBoxItem { Tag: Guid g } ? g : null)).ToList(),
                    afterImport.IsChecked == true, afterScan.IsChecked == true, enabled.IsChecked == true);
                var problem = await ViewModel.SaveRuleAsync(id, result);
                if (problem is not null)
                {
                    args.Cancel = true; // keep the dialog and the user's input
                    error.Text = problem;
                    error.Visibility = Visibility.Visible;
                }
            }
            finally
            {
                deferral.Complete();
            }
        };
        await Dialogs.ShowAsync(dialog);
    }

    private TextBlock Header(string key) => new() { Text = _l.GetString(key), Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["BodyStrongTextBlockStyle"] };

    // ------------------------------------------------------------------ schedule editor

    private async Task EditScheduleAsync(Guid? id, ScheduleInput? input)
    {
        var kind = new ComboBox { Header = _l.GetString("Automation_ScheduleKindHeader"), MinWidth = 260 };
        foreach (var k in Enum.GetValues<ScanScheduleKind>())
        {
            kind.Items.Add(new ComboBoxItem { Content = _l.GetString("Automation_ScheduleKind_" + k), Tag = k });
        }

        var interval = new NumberBox
        {
            Header = _l.GetString("Automation_IntervalHeader"),
            Minimum = ScanSchedule.MinIntervalMinutes,
            Maximum = ScanSchedule.MaxIntervalMinutes,
            SmallChange = 15,
            Value = input?.IntervalMinutes ?? 60,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
        };
        var time = new TimePicker { Header = _l.GetString("Automation_TimeHeader"), Time = TimeSpan.FromMinutes(input?.TimeOfDayMinutes ?? 3 * 60), ClockIdentifier = "24HourClock" };
        var days = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        var dayBoxes = new List<(CheckBox Box, DayOfWeek Day)>();
        var names = System.Globalization.CultureInfo.CurrentCulture.DateTimeFormat.AbbreviatedDayNames;
        foreach (var day in new[] { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday })
        {
            var box = new CheckBox { Content = names[(int)day], MinWidth = 64, IsChecked = ((input?.Days ?? ScheduleDays.All) & (ScheduleDays)(1 << (int)day)) != 0 };
            dayBoxes.Add((box, day));
            days.Children.Add(box);
        }

        var source = new ComboBox { Header = _l.GetString("Automation_FolderHeader"), MinWidth = 260 };
        foreach (var option in ViewModel.SourceOptions)
        {
            source.Items.Add(new ComboBoxItem { Content = option.Label, Tag = option.Id });
        }

        source.SelectedItem = source.Items.OfType<ComboBoxItem>().FirstOrDefault(i => Equals(i.Tag, input?.SourceId)) ?? source.Items.FirstOrDefault();
        var enabled = new CheckBox { Content = _l.GetString("Automation_ScheduleEnabledOption"), IsChecked = input?.IsEnabled == true };
        var help = new TextBlock { Text = _l.GetString("Automation_ScheduleHelp"), TextWrapping = TextWrapping.Wrap, Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["MutedBodyStyle"] };

        void Update()
        {
            var k = kind.SelectedItem is ComboBoxItem { Tag: ScanScheduleKind sk } ? sk : ScanScheduleKind.Interval;
            interval.Visibility = k == ScanScheduleKind.Interval ? Visibility.Visible : Visibility.Collapsed;
            time.Visibility = k is ScanScheduleKind.Daily or ScanScheduleKind.Weekly ? Visibility.Visible : Visibility.Collapsed;
            days.Visibility = k == ScanScheduleKind.Weekly ? Visibility.Visible : Visibility.Collapsed;
        }

        kind.SelectionChanged += (_, _) => Update();
        kind.SelectedIndex = (int)(input?.Kind ?? ScanScheduleKind.Daily);
        Update();

        var panel = new StackPanel { Spacing = 12, MinWidth = 420 };
        panel.Children.Add(kind);
        panel.Children.Add(interval);
        panel.Children.Add(time);
        panel.Children.Add(days);
        panel.Children.Add(source);
        panel.Children.Add(enabled);
        panel.Children.Add(help);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = _l.GetString(id is null ? "Automation_NewScheduleTitle" : "Automation_EditScheduleTitle"),
            Content = new ScrollViewer { Content = panel, MaxHeight = 560 },
            PrimaryButtonText = _l.GetString("Common_Save"),
            CloseButtonText = _l.GetString("Common_Cancel"),
            DefaultButton = ContentDialogButton.Primary,
        };
        if (await Dialogs.ShowAsync(dialog) != ContentDialogResult.Primary)
        {
            return;
        }

        var selectedDays = dayBoxes.Where(d => d.Box.IsChecked == true).Aggregate(ScheduleDays.None, (acc, d) => acc | (ScheduleDays)(1 << (int)d.Day));
        await ViewModel.SaveScheduleAsync(id, new ScheduleInput(
            kind.SelectedItem is ComboBoxItem { Tag: ScanScheduleKind sk } ? sk : ScanScheduleKind.Daily,
            double.IsNaN(interval.Value) ? 60 : (int)interval.Value,
            (int)time.Time.TotalMinutes,
            selectedDays,
            source.SelectedItem is ComboBoxItem { Tag: Guid g } ? g : null,
            enabled.IsChecked == true));
    }
}
