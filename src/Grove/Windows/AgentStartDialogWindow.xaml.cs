using System.Windows;
using System.Windows.Input;
using Grove.Core.Core.Domain;
using Grove.Core.Core.Plugins.AgentStart;
using Wpf.Ui.Controls;

namespace Grove.Windows;

/// <summary>
/// The preview shown before an agent is started from a card: where it will run, what it will be told (editable),
/// and which agent. Nothing happens until "시작" is pressed.
/// </summary>
public partial class AgentStartDialogWindow : FluentWindow
{
    public AgentType SelectedAgent { get; private set; }
    public string ContextText { get; private set; } = string.Empty;

    public AgentStartDialogWindow(Window? owner, AgentStartPlan plan)
    {
        InitializeComponent();
        if (owner is not null && owner.IsVisible)
        {
            Owner = owner;
        }

        var item = plan.Item;
        TitleText.Text = $"{item.KindLabel} #{item.Number} · {item.Title}";
        var lines = new List<string>
        {
            $"저장소  {item.Repo} ({item.HostName})",
            $"프로젝트  {plan.Project?.Name}",
            $"브랜치  {plan.BranchName}  ←  {plan.BaseRef}",
            $"워크트리  {plan.TargetPathPreview}"
        };
        SummaryText.Text = string.Join(Environment.NewLine, lines);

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
        ContextBox.Text = plan.ContextMarkdown;
    }

    private sealed record AgentChoice(AgentType Agent, string Label);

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
