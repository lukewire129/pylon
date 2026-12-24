using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Pylon.Core.Automation;
using Pylon.Core.Domain;
using Pylon.Core.Services;

namespace Pylon.Windows;

/// <summary>
/// Two-pane automation manager and editor for one bot: left side lists the bot's automations,
/// right side creates a new automation or edits/controls the selected one.
/// </summary>
public partial class AutomationEditorDialogWindow : Window
{
    private sealed record WorkspaceChoice(string? Path, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record AutomationListRow(AutomationInfo Info)
    {
        public string Name => Info.Definition.Name;
        public string Subtitle => Info.StatusText;
        public string StatusDotKey => !Info.Definition.IsValid ? "error"
            : Info.IsRunning ? "running"
            : Info.IsApproved ? "on"
            : "off";
    }

    private readonly BotAutomationService _automations;
    private readonly ProjectModel _bot;
    private readonly CheckBox[] _dayChecks;
    private static readonly DayOfWeek[] DayOrder =
        [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday];

    private AutomationInfo? _selectedInfo;
    private string? _previousName;
    private bool _suppressSelectionChange;
    private bool _anyChange;

    private AutomationEditorDialogWindow(Window owner, BotAutomationService automations, ProjectModel bot, AutomationInfo? existing)
    {
        InitializeComponent();
        Owner = owner;
        OwnedWindowPositioner.MatchOwnerBounds(this, owner);
        _automations = automations;
        _bot = bot;
        _dayChecks = [MonCheck, TueCheck, WedCheck, ThuCheck, FriCheck, SatCheck, SunCheck];
        BotText.Text = $"봇 '{bot.Name}'";

        RefreshList(selectName: existing?.Definition.Name, preserveCreateMode: existing is null);
        if (existing is null)
        {
            EnterCreateMode(focusName: false);
        }

        _automations.Changed += OnAutomationsChanged;
        Closed += (_, _) => _automations.Changed -= OnAutomationsChanged;
        Loaded += (_, _) =>
        {
            if (_selectedInfo is null)
            {
                NameTextBox.Focus();
                NameTextBox.SelectAll();
            }
        };
    }

    /// <summary>Shows the automation manager popup. True when any automation was saved or changed.</summary>
    public static bool Show(Window? owner, BotAutomationService automations, ProjectModel bot, AutomationInfo? existing = null)
    {
        if (owner is null)
        {
            return false;
        }

        var dialog = new AutomationEditorDialogWindow(owner, automations, bot, existing);
        dialog.ShowDialog();
        return dialog._anyChange;
    }

    private void OnAutomationsChanged()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!IsLoaded)
            {
                return;
            }

            var currentName = _selectedInfo?.Definition.Name;
            RefreshList(
                selectName: currentName,
                preserveCreateMode: currentName is null,
                reloadEditorForm: !HasUnsavedFormEdits());
            if (currentName is not null && _selectedInfo is not null)
            {
                UpdateExistingActions(_selectedInfo);
            }
        });
    }

    private void RefreshList(string? selectName, bool preserveCreateMode, bool reloadEditorForm = true)
    {
        IReadOnlyList<AutomationInfo> items;
        try
        {
            items = _automations.List(_bot.RootPath);
        }
        catch
        {
            items = [];
        }

        var rows = items.Select(i => new AutomationListRow(i)).ToList();
        ListHeaderText.Text = rows.Count == 0 ? "자동화 목록" : $"자동화 목록 ({rows.Count})";
        EmptyListText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        _suppressSelectionChange = true;
        try
        {
            AutomationListBox.ItemsSource = rows;
            if (!preserveCreateMode && !string.IsNullOrWhiteSpace(selectName))
            {
                var match = rows.FirstOrDefault(r => string.Equals(r.Name, selectName, StringComparison.OrdinalIgnoreCase));
                AutomationListBox.SelectedItem = match;
                if (match is not null)
                {
                    if (reloadEditorForm)
                    {
                        LoadIntoEditor(match.Info);
                    }
                    else
                    {
                        _selectedInfo = match.Info;
                        UpdateExistingActions(match.Info);
                    }
                }
                else
                {
                    EnterCreateMode(focusName: false);
                }
            }
            else if (preserveCreateMode)
            {
                AutomationListBox.SelectedItem = null;
            }
        }
        finally
        {
            _suppressSelectionChange = false;
        }
    }

    private bool HasUnsavedFormEdits()
    {
        if (_selectedInfo is not { Definition.IsValid: true } info)
        {
            return !string.IsNullOrWhiteSpace(NameTextBox.Text) || !string.IsNullOrWhiteSpace(PromptTextBox.Text);
        }

        var draft = AutomationDraft.From(info.Definition);
        if (!string.Equals(NameTextBox.Text.Trim(), draft.Name, StringComparison.Ordinal))
        {
            return true;
        }

        var currentPrompt = PromptTextBox.Text.Replace("\r\n", "\n").Trim();
        var savedPrompt = draft.Prompt.Replace("\r\n", "\n").Trim();
        if (!string.Equals(currentPrompt, savedPrompt, StringComparison.Ordinal))
        {
            return true;
        }

        var selectedPermission = PermissionCombo.SelectedIndex switch
        {
            0 => AutomationPermission.Read,
            2 => AutomationPermission.Full,
            _ => AutomationPermission.Edit
        };
        if (selectedPermission != draft.Permission)
        {
            return true;
        }

        var selectedWorkspace = (WorkspaceCombo.SelectedItem as WorkspaceChoice)?.Path;
        var sameWorkspace = (selectedWorkspace is null && draft.Workspace is null) ||
                            (selectedWorkspace is not null && draft.Workspace is not null &&
                             WorkspacePath.IsSame(selectedWorkspace, draft.Workspace));
        if (!sameWorkspace)
        {
            return true;
        }

        if (selectedWorkspace is null)
        {
            var savedTimeoutText = ((int)draft.Timeout.TotalMinutes).ToString(CultureInfo.InvariantCulture);
            if (!string.Equals(TimeoutTextBox.Text.Trim(), savedTimeoutText, StringComparison.Ordinal))
            {
                return true;
            }
        }

        if ((SwitchOnCheck.IsChecked == true) != info.IsApproved)
        {
            return true;
        }

        var selectedMissed = MissedPolicyCombo.SelectedIndex == 1 ? AutomationMissedPolicy.Skip : AutomationMissedPolicy.CatchUp;
        if (selectedMissed != info.Definition.MissedPolicy)
        {
            return true;
        }

        var currentScheduleText = BuildCurrentScheduleText();
        return !string.Equals(currentScheduleText, draft.Schedule.ToText(), StringComparison.OrdinalIgnoreCase);
    }

    private string? BuildCurrentScheduleText()
    {
        var time = TimeTextBox.Text.Trim();
        return ScheduleKindCombo.SelectedIndex switch
        {
            1 when int.TryParse(IntervalTextBox.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var amount) && amount > 0
                => $"every {amount}{(IntervalUnitCombo.SelectedIndex == 1 ? "h" : "m")}",
            1 => null,
            2 => $"daily {time}",
            3 => $"weekdays {time}",
            4 => $"weekends {time}",
            5 => $"{string.Join(",", DayOrder.Where((_, i) => _dayChecks[i].IsChecked == true).Select(d => d.ToString()[..3].ToLowerInvariant()))} {time}",
            _ => "manual"
        };
    }

    private void PopulateWorkspaces(string? selectedWorkspacePath)
    {
        var choices = new List<WorkspaceChoice> { new(null, "봇 폴더 (기본) — 화면 없이 혼자 실행") };
        choices.AddRange(_automations.Workspaces().Select(p => new WorkspaceChoice(p.RootPath, $"{p.Name} — {p.RootPath}")));
        if (selectedWorkspacePath is { } path && !choices.Any(c => c.Path is not null && WorkspacePath.IsSame(c.Path, path)))
        {
            choices.Add(new WorkspaceChoice(path, $"{path} (등록되지 않은 작업공간)"));
        }

        WorkspaceCombo.ItemsSource = choices;
        WorkspaceCombo.SelectedItem = selectedWorkspacePath is { } selected
            ? choices.First(c => c.Path is not null && WorkspacePath.IsSame(c.Path, selected))
            : choices[0];
    }

    private void EnterCreateMode(bool focusName)
    {
        _selectedInfo = null;
        _previousName = null;

        _suppressSelectionChange = true;
        try
        {
            AutomationListBox.SelectedItem = null;
        }
        finally
        {
            _suppressSelectionChange = false;
        }

        TitleText.Text = "새 자동화";
        ExistingActionsPanel.Visibility = Visibility.Collapsed;
        InvalidBanner.Visibility = Visibility.Collapsed;
        FormFieldsPanel.Visibility = Visibility.Visible;
        SaveButton.IsEnabled = true;
        SaveButton.Content = "저장";

        NameTextBox.Text = string.Empty;
        PromptTextBox.Text = string.Empty;
        PermissionCombo.SelectedIndex = 1;
        TimeoutTextBox.Text = ((int)AutomationFiles.DefaultTimeout.TotalMinutes).ToString(CultureInfo.InvariantCulture);
        SwitchOnCheck.IsChecked = true;
        MissedPolicyCombo.SelectedIndex = 0;
        ScheduleKindCombo.SelectedIndex = 2; // 매일
        TimeTextBox.Text = "09:00";
        IntervalTextBox.Text = "30";
        IntervalUnitCombo.SelectedIndex = 0;
        foreach (var check in _dayChecks)
        {
            check.IsChecked = false;
        }

        PopulateWorkspaces(null);
        UpdateSchedulePanels();
        UpdateWorkspaceHint();
        ClearMessages();

        if (focusName)
        {
            NameTextBox.Focus();
        }
    }

    private void LoadIntoEditor(AutomationInfo info)
    {
        _selectedInfo = info;
        ClearMessages();

        if (!info.Definition.IsValid)
        {
            _previousName = info.Definition.Name;
            TitleText.Text = $"오류 · {info.Definition.Name}";
            ExistingActionsPanel.Visibility = Visibility.Collapsed;
            InvalidBanner.Visibility = Visibility.Visible;
            InvalidReasonText.Text = info.Definition.Error ?? "자동화 파일을 읽을 수 없습니다.";
            FormFieldsPanel.Visibility = Visibility.Collapsed;
            SaveButton.IsEnabled = false;
            return;
        }

        var draft = AutomationDraft.From(info.Definition);
        _previousName = draft.Name;
        TitleText.Text = $"자동화 편집 · {draft.Name}";
        InvalidBanner.Visibility = Visibility.Collapsed;
        FormFieldsPanel.Visibility = Visibility.Visible;
        SaveButton.IsEnabled = true;
        SaveButton.Content = "저장";

        UpdateExistingActions(info);

        NameTextBox.Text = draft.Name;
        PromptTextBox.Text = draft.Prompt;
        PermissionCombo.SelectedIndex = (int)draft.Permission;
        TimeoutTextBox.Text = ((int)draft.Timeout.TotalMinutes).ToString(CultureInfo.InvariantCulture);
        SwitchOnCheck.IsChecked = info.IsApproved;
        MissedPolicyCombo.SelectedIndex = draft.MissedPolicy == AutomationMissedPolicy.Skip ? 1 : 0;
        PopulateWorkspaces(draft.Workspace);
        LoadSchedule(draft.Schedule);
        UpdateSchedulePanels();
        UpdateWorkspaceHint();
    }

    private void UpdateExistingActions(AutomationInfo info)
    {
        if (!info.Definition.IsValid)
        {
            ExistingActionsPanel.Visibility = Visibility.Collapsed;
            return;
        }

        ExistingActionsPanel.Visibility = Visibility.Visible;
        RunNowButton.IsEnabled = !info.IsRunning;
        RunNowButton.Content = info.IsRunning ? "실행 중…" : "지금 실행";
        DeferButton.IsEnabled = info.IsApproved && !info.IsRunning && info.Definition.Schedule.Kind != AutomationScheduleKind.Manual;
        DeferButton.Content = info.IsDeferred ? "미뤄짐…" : "미루기…";
        MigrateButton.IsEnabled = !info.IsRunning;
        ToggleApprovedButton.Content = info.IsApproved ? "끄기" : "켜기…";
    }

    private void OnAutomationSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelectionChange)
        {
            return;
        }

        if (AutomationListBox.SelectedItem is AutomationListRow row)
        {
            LoadIntoEditor(row.Info);
        }
    }

    private void OnNewAutomationClick(object sender, RoutedEventArgs e) => EnterCreateMode(focusName: true);

    private void OnRunNowClick(object sender, RoutedEventArgs e)
    {
        if (_selectedInfo is not { Definition.IsValid: true } info || info.IsRunning)
        {
            return;
        }

        ClearMessages();
        ShowFeedback($"'{info.Definition.Name}' 실행을 시작했습니다.");
        _anyChange = true;
        _ = Task.Run(() => _automations.RunNowAsync(_bot, info.Definition.Name));
    }

    private void OnDeferClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement anchor ||
            _selectedInfo is not { Definition.IsValid: true, IsApproved: true, IsRunning: false } info ||
            info.Definition.Schedule.Kind == AutomationScheduleKind.Manual)
        {
            return;
        }

        var menu = new ContextMenu
        {
            PlacementTarget = anchor,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom
        };

        void AddOption(string header, Func<DateTimeOffset?> action)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) =>
            {
                ClearMessages();
                var next = action();
                _anyChange = true;
                RefreshList(selectName: info.Definition.Name, preserveCreateMode: false);
                var nextText = next is { } dt ? dt.ToLocalTime().ToString("M/d HH:mm", CultureInfo.InvariantCulture) : "-";
                ShowFeedback($"'{info.Definition.Name}' 일정을 미뤘습니다. (다음 실행: {nextText})");
            };
            menu.Items.Add(item);
        }

        AddOption("오늘 건너뛰기 (내일부터)", () => _automations.DeferToday(info.Definition));
        AddOption("이번 회차만 건너뛰기", () => _automations.SkipNext(info.Definition));
        menu.Items.Add(new Separator());
        AddOption("1시간 뒤로 미루기", () => _automations.Snooze(info.Definition, TimeSpan.FromHours(1)));
        AddOption("3시간 뒤로 미루기", () => _automations.Snooze(info.Definition, TimeSpan.FromHours(3)));
        menu.Items.Add(new Separator());
        AddOption("3일 미루기", () => _automations.DeferDays(info.Definition, 3));
        AddOption("1주일 미루기", () => _automations.DeferDays(info.Definition, 7));

        var pullEarlierTarget = _automations.PreviewPullEarlier(info.Definition);
        if (pullEarlierTarget is not null || info.IsDeferred)
        {
            menu.Items.Add(new Separator());
            if (pullEarlierTarget is { } earlier)
            {
                var pullItem = new MenuItem
                {
                    Header = $"한 회차 앞당기기 ({earlier.ToLocalTime().ToString("M/d HH:mm", CultureInfo.InvariantCulture)})"
                };
                pullItem.Click += (_, _) =>
                {
                    ClearMessages();
                    var next = _automations.PullEarlier(info.Definition);
                    _anyChange = true;
                    RefreshList(selectName: info.Definition.Name, preserveCreateMode: false);
                    var nextText = next is { } dt ? dt.ToLocalTime().ToString("M/d HH:mm", CultureInfo.InvariantCulture) : "-";
                    ShowFeedback($"'{info.Definition.Name}' 일정을 앞당겼습니다. (다음 실행: {nextText})");
                };
                menu.Items.Add(pullItem);
            }

            if (info.IsDeferred)
            {
                var clearItem = new MenuItem { Header = "미루기 해제 (원래 일정대로)" };
                clearItem.Click += (_, _) =>
                {
                    ClearMessages();
                    _automations.ClearDeferral(info.Definition);
                    _anyChange = true;
                    RefreshList(selectName: info.Definition.Name, preserveCreateMode: false);
                    ShowFeedback($"'{info.Definition.Name}' 미루기를 해제했습니다.");
                };
                menu.Items.Add(clearItem);
            }
        }

        menu.IsOpen = true;
    }

    private void OnMigrateClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement anchor || _selectedInfo is not { IsRunning: false } info)
        {
            return;
        }

        var targets = _automations.OtherBots(_bot);
        var menu = new ContextMenu
        {
            PlacementTarget = anchor,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom
        };

        if (targets.Count == 0)
        {
            menu.Items.Add(new MenuItem { Header = "이관할 다른 고정 낙서장이 없습니다", IsEnabled = false });
        }
        else
        {
            foreach (var target in targets)
            {
                var dest = target;
                var item = new MenuItem { Header = $"'{dest.Name}'(으)로 이관…" };
                item.Click += (_, _) =>
                {
                    var definitionToMove = info.Definition;
                    if (HasUnsavedFormEdits())
                    {
                        var saveChoice = System.Windows.MessageBox.Show(
                            this,
                            $"저장하지 않은 변경 사항이 있습니다.\n\n변경 사항을 먼저 저장한 뒤 '{dest.Name}' 낙서장으로 이관할까요?\n('아니오'를 누르면 저장된 기존 설정 그대로 이관합니다.)",
                            "자동화 이관",
                            MessageBoxButton.YesNoCancel,
                            MessageBoxImage.Question,
                            MessageBoxResult.Yes);
                        if (saveChoice == MessageBoxResult.Cancel)
                        {
                            return;
                        }

                        if (saveChoice == MessageBoxResult.Yes)
                        {
                            var savedBeforeMove = TrySaveCurrentForm(showSuccessFeedback: false);
                            if (savedBeforeMove is null)
                            {
                                return;
                            }

                            definitionToMove = savedBeforeMove;
                        }
                    }
                    else if (System.Windows.MessageBox.Show(
                                 this,
                                 $"자동화 '{definitionToMove.Name}'과(와) 실행 이력을 '{dest.Name}' 낙서장으로 이관할까요?",
                                 "자동화 이관",
                                 MessageBoxButton.YesNo,
                                 MessageBoxImage.Question,
                                 MessageBoxResult.No) != MessageBoxResult.Yes)
                    {
                        return;
                    }

                    ClearMessages();
                    var (_, error) = _automations.Move(_bot, definitionToMove, dest);
                    if (error is not null)
                    {
                        ShowError(error);
                        return;
                    }

                    _anyChange = true;
                    var remaining = _automations.List(_bot.RootPath);
                    if (remaining.Count > 0)
                    {
                        RefreshList(selectName: remaining[0].Definition.Name, preserveCreateMode: false);
                    }
                    else
                    {
                        RefreshList(selectName: null, preserveCreateMode: true);
                        EnterCreateMode(focusName: false);
                    }

                    ShowFeedback($"'{definitionToMove.Name}' 자동화를 '{dest.Name}' 낙서장으로 이관했습니다. (설정·승인·실행 이력 유지)");
                };
                menu.Items.Add(item);
            }
        }

        menu.IsOpen = true;
    }

    private void OnToggleApprovedClick(object sender, RoutedEventArgs e)
    {
        if (_selectedInfo is not { Definition.IsValid: true } info)
        {
            return;
        }

        ClearMessages();
        if (info.IsApproved)
        {
            _automations.Disable(info.Definition);
            SwitchOnCheck.IsChecked = false;
            ShowFeedback($"'{info.Definition.Name}' 자동화를 껐습니다.");
            _anyChange = true;
        }
        else if (_automations.RequestApproval(_bot, info.Definition))
        {
            SwitchOnCheck.IsChecked = true;
            ShowFeedback($"'{info.Definition.Name}' 자동화를 켰습니다.");
            _anyChange = true;
        }

        RefreshList(selectName: info.Definition.Name, preserveCreateMode: false);
    }

    private void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if (_selectedInfo is not { } info)
        {
            return;
        }

        if (System.Windows.MessageBox.Show(
                this,
                $"자동화 '{info.Definition.Name}'을(를) 지울까요? 지난 실행 기록은 남습니다.",
                "자동화 삭제",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question,
                MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            return;
        }

        if (_automations.Delete(info.Definition) is { } error)
        {
            ShowError(error);
            return;
        }

        _anyChange = true;
        RefreshList(selectName: null, preserveCreateMode: true);
        EnterCreateMode(focusName: true);
        ShowFeedback($"'{info.Definition.Name}' 자동화를 삭제했습니다.");
    }

    private void OnOpenFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            OpenWithShell(Directory.CreateDirectory(AutomationFiles.FolderOf(_bot.RootPath)).FullName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowError($"자동화 폴더를 열지 못했습니다: {ex.Message}");
        }
    }

    private void OnOpenSelectedFileClick(object sender, RoutedEventArgs e)
    {
        if (_selectedInfo is { } info && File.Exists(info.Definition.FilePath))
        {
            OpenWithShell(info.Definition.FilePath);
        }
    }

    private static void OpenWithShell(string path)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch
        {
            // Ignore shell open failures.
        }
    }

    private void LoadSchedule(AutomationSchedule schedule)
    {
        switch (schedule.Kind)
        {
            case AutomationScheduleKind.Interval:
                ScheduleKindCombo.SelectedIndex = 1;
                var hours = schedule.Interval.TotalMinutes % 60 == 0;
                IntervalTextBox.Text = (hours ? schedule.Interval.TotalHours : schedule.Interval.TotalMinutes).ToString("0", CultureInfo.InvariantCulture);
                IntervalUnitCombo.SelectedIndex = hours ? 1 : 0;
                break;

            case AutomationScheduleKind.TimeOfDay:
                TimeTextBox.Text = schedule.At.ToString("HH:mm", CultureInfo.InvariantCulture);
                ScheduleKindCombo.SelectedIndex = schedule.ToText().Split(' ')[0] switch
                {
                    "daily" => 2,
                    "weekdays" => 3,
                    "weekends" => 4,
                    _ => 5
                };
                for (var i = 0; i < DayOrder.Length; i++)
                {
                    _dayChecks[i].IsChecked = schedule.Days.Contains(DayOrder[i]);
                }

                break;

            default:
                ScheduleKindCombo.SelectedIndex = 0;
                break;
        }
    }

    /// <summary>The schedule as the file writes it, or null with the reason shown.</summary>
    private AutomationSchedule? ReadSchedule()
    {
        var time = TimeTextBox.Text.Trim();
        string text;
        switch (ScheduleKindCombo.SelectedIndex)
        {
            case 1:
                if (!int.TryParse(IntervalTextBox.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var amount) || amount <= 0)
                {
                    ShowError("간격은 숫자로 적어 주세요.");
                    return null;
                }

                text = $"every {amount}{(IntervalUnitCombo.SelectedIndex == 1 ? "h" : "m")}";
                break;
            case 2: text = $"daily {time}"; break;
            case 3: text = $"weekdays {time}"; break;
            case 4: text = $"weekends {time}"; break;
            case 5:
                var days = DayOrder.Where((_, i) => _dayChecks[i].IsChecked == true)
                    .Select(d => d.ToString()[..3].ToLowerInvariant())
                    .ToList();
                if (days.Count == 0)
                {
                    ShowError("요일을 하나 이상 골라 주세요.");
                    return null;
                }

                text = $"{string.Join(",", days)} {time}";
                break;
            default: text = "manual"; break;
        }

        if (!AutomationSchedule.TryParse(text, out var schedule, out var error))
        {
            ShowError(error);
            return null;
        }

        return schedule;
    }

    private void OnScheduleKindChanged(object sender, SelectionChangedEventArgs e) => UpdateSchedulePanels();

    private void UpdateSchedulePanels()
    {
        if (IntervalPanel is null || TimePanel is null || DaysPanel is null)
        {
            return; // still loading
        }

        var kind = ScheduleKindCombo.SelectedIndex;
        IntervalPanel.Visibility = kind == 1 ? Visibility.Visible : Visibility.Collapsed;
        TimePanel.Visibility = kind >= 2 ? Visibility.Visible : Visibility.Collapsed;
        DaysPanel.Visibility = kind == 5 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnWorkspaceChanged(object sender, SelectionChangedEventArgs e) => UpdateWorkspaceHint();

    private void UpdateWorkspaceHint()
    {
        if (WorkspaceHintText is null || TimeoutPanel is null)
        {
            return;
        }

        var inWorkspace = (WorkspaceCombo.SelectedItem as WorkspaceChoice)?.Path is not null;
        WorkspaceHintText.Text = inWorkspace
            ? "때가 되면 그 작업공간의 터미널을 열고 이 봇의 에이전트(Claude/Codex)를 시작하는 데까지만 합니다. 결과는 그 터미널에서 봅니다. 그 작업공간에 터미널이 이미 열려 있으면 그 회차는 건너뜁니다."
            : "봇 폴더에서 화면 없이 혼자 실행하고, 결과를 봇의 기록에 남깁니다.";
        // A terminal run is not waited for, so it has no time limit to set.
        TimeoutPanel.Visibility = inWorkspace ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        TrySaveCurrentForm(showSuccessFeedback: true);
    }

    private AutomationDefinition? TrySaveCurrentForm(bool showSuccessFeedback)
    {
        ClearMessages();
        if (ReadSchedule() is not { } schedule)
        {
            return null;
        }

        var workspace = (WorkspaceCombo.SelectedItem as WorkspaceChoice)?.Path;
        var timeout = AutomationFiles.DefaultTimeout;
        if (workspace is null)
        {
            if (!int.TryParse(TimeoutTextBox.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var minutes))
            {
                ShowError("제한 시간은 분 단위 숫자로 적어 주세요.");
                return null;
            }

            timeout = TimeSpan.FromMinutes(minutes);
        }

        var permission = PermissionCombo.SelectedIndex switch
        {
            0 => AutomationPermission.Read,
            2 => AutomationPermission.Full,
            _ => AutomationPermission.Edit
        };
        if (permission == AutomationPermission.Full &&
            System.Windows.MessageBox.Show(this,
                "전체 허용은 확인 없이 모든 작업(명령 실행, 폴더 밖 파일 수정 포함)을 하게 둡니다. 이대로 저장할까요?",
                "전체 허용", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            return null;
        }

        var missed = MissedPolicyCombo.SelectedIndex == 1 ? AutomationMissedPolicy.Skip : AutomationMissedPolicy.CatchUp;
        var draft = new AutomationDraft(NameTextBox.Text.Trim(), schedule, permission, timeout, workspace, PromptTextBox.Text, missed,
            _selectedInfo?.Definition.CheckPath, _selectedInfo?.Definition.MaxRunsPerDay);
        var (saved, error) = _automations.Save(_bot, draft, _previousName, SwitchOnCheck.IsChecked == true);
        if (error is not null || saved is null)
        {
            ShowError(error ?? "자동화를 저장하지 못했습니다.");
            return null;
        }

        _anyChange = true;
        RefreshList(selectName: saved.Name, preserveCreateMode: false);
        if (showSuccessFeedback)
        {
            ShowFeedback($"'{saved.Name}' 자동화를 저장했습니다.");
        }

        return saved;
    }

    private void ClearMessages()
    {
        ErrorText.Visibility = Visibility.Collapsed;
        FeedbackText.Visibility = Visibility.Collapsed;
    }

    private void ShowError(string message)
    {
        FeedbackText.Visibility = Visibility.Collapsed;
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }

    private void ShowFeedback(string message)
    {
        ErrorText.Visibility = Visibility.Collapsed;
        FeedbackText.Text = message;
        FeedbackText.Visibility = Visibility.Visible;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }
    }
}
