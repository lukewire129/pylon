using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Pylon.Core.Automation;
using Pylon.Core.Domain;
using Pylon.Core.Services;

namespace Pylon.Windows;

/// <summary>
/// Makes or edits a bot automation without writing its file by hand. What is saved is the same file the bot
/// would write (<c>automations/&lt;name&gt;.md</c>), so the bot can still read and change it.
/// </summary>
public partial class AutomationEditorDialogWindow : Window
{
    private sealed record WorkspaceChoice(string? Path, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly BotAutomationService _automations;
    private readonly ProjectModel _bot;
    private readonly string? _previousName;
    private readonly CheckBox[] _dayChecks;
    private static readonly DayOfWeek[] DayOrder =
        [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday];

    private AutomationEditorDialogWindow(Window owner, BotAutomationService automations, ProjectModel bot, AutomationInfo? existing)
    {
        InitializeComponent();
        Owner = owner;
        OwnedWindowPositioner.MatchOwnerBounds(this, owner);
        _automations = automations;
        _bot = bot;
        _dayChecks = [MonCheck, TueCheck, WedCheck, ThuCheck, FriCheck, SatCheck, SunCheck];

        var draft = existing is { Definition.IsValid: true } ? AutomationDraft.From(existing.Definition) : null;
        _previousName = draft?.Name;
        TitleText.Text = draft is null ? "새 자동화" : "자동화 편집";
        BotText.Text = $"봇 '{bot.Name}'";

        var choices = new List<WorkspaceChoice> { new(null, "봇 폴더 (기본) — 화면 없이 혼자 실행") };
        choices.AddRange(automations.Workspaces().Select(p => new WorkspaceChoice(p.RootPath, $"{p.Name} — {p.RootPath}")));
        if (draft?.Workspace is { } path && !choices.Any(c => c.Path is not null && WorkspacePath.IsSame(c.Path, path)))
        {
            choices.Add(new WorkspaceChoice(path, $"{path} (등록되지 않은 작업공간)"));
        }

        WorkspaceCombo.ItemsSource = choices;
        WorkspaceCombo.SelectedItem = draft?.Workspace is { } selected
            ? choices.First(c => c.Path is not null && WorkspacePath.IsSame(c.Path, selected))
            : choices[0];

        if (draft is not null)
        {
            NameTextBox.Text = draft.Name;
            PromptTextBox.Text = draft.Prompt;
            PermissionCombo.SelectedIndex = (int)draft.Permission;
            TimeoutTextBox.Text = ((int)draft.Timeout.TotalMinutes).ToString(CultureInfo.InvariantCulture);
            SwitchOnCheck.IsChecked = existing!.IsApproved;
            LoadSchedule(draft.Schedule);
        }
        else
        {
            ScheduleKindCombo.SelectedIndex = 2; // 매일
        }

        UpdateSchedulePanels();
        UpdateWorkspaceHint();
        Loaded += (_, _) =>
        {
            NameTextBox.Focus();
            NameTextBox.SelectAll();
        };
    }

    /// <summary>Shows the editor. True when an automation was saved.</summary>
    public static bool Show(Window? owner, BotAutomationService automations, ProjectModel bot, AutomationInfo? existing = null)
    {
        if (owner is null)
        {
            return false;
        }

        return new AutomationEditorDialogWindow(owner, automations, bot, existing).ShowDialog() == true;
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
        ErrorText.Visibility = Visibility.Collapsed;
        if (ReadSchedule() is not { } schedule)
        {
            return;
        }

        var workspace = (WorkspaceCombo.SelectedItem as WorkspaceChoice)?.Path;
        var timeout = AutomationFiles.DefaultTimeout;
        if (workspace is null)
        {
            if (!int.TryParse(TimeoutTextBox.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var minutes))
            {
                ShowError("제한 시간은 분 단위 숫자로 적어 주세요.");
                return;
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
            return;
        }

        var draft = new AutomationDraft(NameTextBox.Text.Trim(), schedule, permission, timeout, workspace, PromptTextBox.Text);
        var (_, error) = _automations.Save(_bot, draft, _previousName, SwitchOnCheck.IsChecked == true);
        if (error is not null)
        {
            ShowError(error);
            return;
        }

        DialogResult = true;
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => DialogResult = false;

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            e.Handled = true;
        }
    }
}
