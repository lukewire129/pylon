using Pylon.Core.Domain;
using Pylon.Core.Plugins.AttentionQueue;
using Pylon.Core.Services;
using Pylon.Core.ViewModels.Features.Sidebar;
using Pylon.Core.ViewModels.Features.Workspace;

namespace Pylon.Core.ViewModels.Shell;

public sealed partial class MainShellViewModel
{
    /// <summary>
    /// Yes/No question before the attention queue opens a terminal that is not already open.
    /// The prompt's default button is No. A null handler means this host cannot ask, so nothing is launched.
    /// Focusing a tab that is already open does not call this.
    /// </summary>
    public Func<AttentionQueuePrompt, bool>? ConfirmAttentionQueue { get; set; }

    private readonly AttentionQueuePublisher _attentionQueuePublishes = new();

    /// <summary>Refreshes the summary the card reads. No-op until <see cref="AttentionQueueStore.UseStateFile"/>.</summary>
    public void PublishAttentionQueue()
    {
        if (!IsCardPluginOn(AttentionQueuePaths.PluginId))
        {
            return;
        }

        var stateFile = AttentionQueueStore.ConfiguredStateFile;
        if (string.IsNullOrWhiteSpace(stateFile))
        {
            return;
        }

        // Called on every workspace change. One pass runs at a time and reads the state when it starts,
        // so two hooks a few milliseconds apart cannot leave the older state in the file.
        _ = _attentionQueuePublishes.Request(
            stateFile,
            () => (_workspaceState.GetAllProjects(), _workspaceState.GetAllWorktrees()));
    }

    /// <summary>
    /// The card sent only an id, and the navigation layer already turned it into a place.
    /// An existing terminal is focused. A new one is opened only after the person answers Yes.
    /// </summary>
    public async Task<AttentionQueueOpenResult> OpenAttentionQueuePlaceAsync(AttentionQueuePlace place)
    {
        var worktree = string.IsNullOrWhiteSpace(place.WorktreeId) ? null : _workspaceState.GetWorktree(place.WorktreeId);
        var project = worktree is null && !string.IsNullOrWhiteSpace(place.ProjectId)
            ? _workspaceState.GetProject(place.ProjectId)
            : null;
        if (worktree is null && project is null)
        {
            return Finish(AttentionQueueOpenKind.Missing, "그 항목의 작업공간을 찾지 못했습니다. 목록이 갱신되었을 수 있습니다.");
        }

        var path = worktree?.Path ?? project?.RootPath ?? "";
        var label = AttentionQueueText.DisplayName(worktree?.Name ?? project?.Name, "작업");
        var existing = OnUiThread(() => Workspace.FindTerminalForDirectory(path));
        if (existing is not null)
        {
            OnUiThread(() =>
            {
                ShowQueueTerminal(worktree, project, existing, label);
                return true;
            });
            return new AttentionQueueOpenResult(AttentionQueueOpenKind.Focused, "입력 대기 항목으로 이동했습니다.");
        }

        var existingChat = OnUiThread(() => Workspace.FindAgentChatForDirectory(path));
        if (existingChat is not null)
        {
            OnUiThread(() =>
            {
                ShowQueueChat(worktree, project, existingChat, label);
                return true;
            });
            return new AttentionQueueOpenResult(AttentionQueueOpenKind.Focused, "입력 대기 항목으로 이동했습니다.");
        }

        DaemonSessionInfo? live = null;
        if (OnUiThread(() => Workspace.UsesTerminalDaemon) && !string.IsNullOrWhiteSpace(path))
        {
            try
            {
                var sessions = await PylonTerminalDaemonClient.ListSessionsAsync(timeoutMs: 600).ConfigureAwait(false);
                live = sessions.FirstOrDefault(session =>
                    session.IsRunning && WorkspacePath.IsSame(session.WorkingDirectory, path));
            }
            catch (Exception)
            {
                live = null;
            }
        }

        if (live is not null)
        {
            var session = live;
            OnUiThread(() =>
            {
                if (Workspace.FindTerminalForDirectory(path) is { } again)
                {
                    ShowQueueTerminal(worktree, project, again, label);
                    return true;
                }

                var projectId = worktree?.ProjectId ?? project?.Id;
                Workspace.SwitchProjectScope(projectId, worktree?.Id);
                Workspace.AttachToDaemonSession(session.SessionKey, session.WorkingDirectory, label, projectId, worktree?.Id);
                MarkQueueSeen(worktree, project);
                SelectQueuePlace(worktree, project);
                StatusMessage = $"실행 중인 터미널에 연결: {label}";
                return true;
            });
            return new AttentionQueueOpenResult(AttentionQueueOpenKind.Attached, "실행 중인 터미널에 연결했습니다.");
        }

        var folderReady = !string.IsNullOrWhiteSpace(path) && Directory.Exists(path);
        if (!folderReady)
        {
            return Finish(AttentionQueueOpenKind.Refused, "작업 폴더가 없어 터미널을 열지 않았습니다.");
        }

        var confirm = ConfirmAttentionQueue;
        if (confirm is null)
        {
            return Finish(AttentionQueueOpenKind.Refused, "확인 창을 열 수 없어 터미널을 열지 않았습니다.");
        }

        var prompt = AttentionQueueOpenPolicy.LaunchPrompt(label);
        var yes = OnUiThread(() => confirm(prompt));
        if (!yes)
        {
            return Finish(AttentionQueueOpenKind.Declined, "터미널을 열지 않았습니다.");
        }

        OnUiThread(() =>
        {
            if (worktree is not null)
            {
                _ = HandleWorktreeClickedAsync(worktree);
            }
            else if (project is not null)
            {
                OnProjectClicked(this, project);
            }

            return true;
        });
        return new AttentionQueueOpenResult(AttentionQueueOpenKind.Opened, "터미널을 열었습니다.");
    }

    private void ShowQueueTerminal(WorktreeModel? worktree, ProjectModel? project, TerminalTabViewModel tab, string label)
    {
        var projectId = worktree?.ProjectId ?? project?.Id;
        Workspace.SwitchProjectScope(projectId, worktree?.Id);
        SelectQueuePlace(worktree, project);
        MarkQueueSeen(worktree, project);
        Workspace.FocusTerminal(tab);
        StatusMessage = $"입력 대기 항목으로 이동: {label}";
    }

    private void ShowQueueChat(WorktreeModel? worktree, ProjectModel? project, DocumentWorkspaceTabViewModel chatCard, string label)
    {
        var projectId = worktree?.ProjectId ?? project?.Id;
        var path = worktree?.Path ?? project?.RootPath ?? string.Empty;
        Workspace.SwitchProjectScope(projectId, worktree?.Id);
        SelectQueuePlace(worktree, project);
        MarkQueueSeen(worktree, project);
        Workspace.OpenOrFocusAgentChat(path, chatCard.Document.Title, projectId, label, returnToWorkspace: true);
        StatusMessage = $"입력 대기 항목으로 이동: {label}";
    }

    private void SelectQueuePlace(WorktreeModel? worktree, ProjectModel? project)
    {
        Sidebar.SelectedBotId = null;
        if (worktree is not null)
        {
            Sidebar.SelectedProjectId = null;
            Sidebar.SelectedWorktreeId = worktree.Id;
            return;
        }

        Sidebar.SelectedWorktreeId = null;
        Sidebar.SelectedProjectId = project?.Id;
    }

    private void MarkQueueSeen(WorktreeModel? worktree, ProjectModel? project)
    {
        if (worktree is not null)
        {
            Sidebar.MarkAgentActivityReviewed(AgentActivityBoard.WorktreeKey(worktree.Id));
            return;
        }

        if (project is not null)
        {
            Sidebar.MarkAgentActivityReviewed(AgentActivityBoard.ProjectKey(project.Id));
        }
    }

    private AttentionQueueOpenResult Finish(AttentionQueueOpenKind kind, string message)
    {
        _dispatcher.Invoke(() => StatusMessage = message);
        return new AttentionQueueOpenResult(kind, message);
    }
}
