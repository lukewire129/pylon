using System.Windows;
using System.Windows.Input;
using Pylon.Core.Domain;
using Pylon.Core.Plugins.AgentStart;
using Wpf.Ui.Controls;

namespace Pylon.Windows;

/// <summary>
/// The preview shown before an agent is started from a card: where it will run, what it will be told (editable),
/// and which agent. Nothing happens until "시작" is pressed.
/// </summary>
public partial class AgentStartDialogWindow : FluentWindow
{
    private readonly AgentStartPlan _plan;

    public AgentType SelectedAgent { get; private set; }
    public AgentStartWorkSelection SelectedWork { get; private set; } = AgentStartWorkSelection.None;
    public string ContextText { get; private set; } = string.Empty;

    public AgentStartDialogWindow(Window? owner, AgentStartPlan plan)
    {
        InitializeComponent();
        _plan = plan;
        if (owner is not null && owner.IsVisible)
        {
            Owner = owner;
        }

        var item = plan.Item;
        TitleText.Text = $"{item.KindLabel} #{item.Number} · {item.Title}";

        if (plan.Warnings.Count > 0)
        {
            WarningText.Text = string.Join(Environment.NewLine + Environment.NewLine, plan.Warnings);
            WarningBox.Visibility = Visibility.Visible;
        }

        foreach (var agent in plan.Agents)
        {
            AgentBox.Items.Add(new AgentChoice(agent, AgentTypeMetadata.ToBadgeText(agent)));
        }

        AgentBox.DisplayMemberPath = nameof(AgentChoice.Label);
        AgentBox.SelectedIndex = 0;

        WorkBox.DisplayMemberPath = nameof(WorkChoice.Label);
        if (plan.InProjectRoot)
        {
            // The PR's branch is checked out in the project's own folder. No worktree is made, so there is no Work to pick.
            WorkBox.Items.Add(new WorkChoice(AgentStartWorkSelection.None, null, "연결 안 함 (프로젝트 폴더에서 작업)"));
            WorkBox.SelectedIndex = 0;
            WorkBox.IsEnabled = false;
        }
        else if (plan.ExistingWorktreeId is not null)
        {
            var existingWork = plan.Works.FirstOrDefault(w => string.Equals(w.Id, plan.ExistingWorkId, StringComparison.OrdinalIgnoreCase));
            var label = existingWork is not null
                ? $"{existingWork.Title} (기존 워크트리 유지)"
                : "연결 안 함 (기존 워크트리 유지)";
            WorkBox.Items.Add(new WorkChoice(AgentStartWorkSelection.None, existingWork, label));
            WorkBox.SelectedIndex = 0;
            WorkBox.IsEnabled = false;
        }
        else
        {
            WorkBox.Items.Add(new WorkChoice(AgentStartWorkSelection.None, null, "연결 안 함 (독립 워크트리)"));
            WorkBox.Items.Add(new WorkChoice(AgentStartWorkSelection.Create(), null, "+ 새 Work 만들기"));
            foreach (var work in plan.Works)
            {
                WorkBox.Items.Add(new WorkChoice(
                    AgentStartWorkSelection.Existing(work.Id),
                    work,
                    $"{work.Title} ({work.StatusText})"));
            }

            WorkBox.SelectedIndex = 0;
        }

        UpdateSummary();
        ContextBox.Text = plan.ContextMarkdown;
    }

    private sealed record AgentChoice(AgentType Agent, string Label);
    private sealed record WorkChoice(AgentStartWorkSelection Selection, WorkModel? Work, string Label);

    private void OnWorkSelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        UpdateSummary();
    }

    private void UpdateSummary()
    {
        var item = _plan.Item;
        var choice = WorkBox.SelectedItem as WorkChoice;
        var pathPreview = choice?.Selection.CreateNew == true
            ? "(새 Work 폴더 아래 자동 생성)"
            : _plan.PreviewPathFor(choice?.Work);

        var lines = new List<string>
        {
            $"저장소  {item.Repo} ({item.HostName})",
            $"프로젝트  {_plan.Project?.Name}"
        };
        if (_plan.OnPrBranch)
        {
            // A start from the PR traffic card: no new branch. The agent commits on the PR's own branch.
            lines.Add(_plan.ReusesFolder
                ? $"브랜치  {_plan.BranchName}  ({item.KindLabel} 브랜치, 이미 체크아웃된 폴더에서 작업)"
                : $"브랜치  {_plan.BranchName}  ({item.KindLabel} 브랜치, {_plan.BaseRef}를 새로 받아 체크아웃)");
            lines.Add($"작업 폴더  {pathPreview}");
        }
        else
        {
            lines.Add($"브랜치  {_plan.BranchName}  ←  {_plan.BaseRef}");
            lines.Add($"워크트리  {pathPreview}");
        }

        SummaryText.Text = string.Join(Environment.NewLine, lines);
    }

    private void OnStartClick(object sender, RoutedEventArgs e)
    {
        if (AgentBox.SelectedItem is not AgentChoice choice)
        {
            Fail("에이전트를 선택해 주세요.");
            return;
        }

        var text = ContextBox.Text;
        if (string.IsNullOrWhiteSpace(text) || text.Length > AgentStartContext.MaxContextChars)
        {
            Fail($"안내문은 1자 이상 {AgentStartContext.MaxContextChars:N0}자 이하여야 합니다.");
            return;
        }

        SelectedAgent = choice.Agent;
        SelectedWork = (WorkBox.SelectedItem as WorkChoice)?.Selection ?? AgentStartWorkSelection.None;
        ContextText = text;
        DialogResult = true;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => DialogResult = false;

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            DialogResult = false;
        }
    }

    private void Fail(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }
}
