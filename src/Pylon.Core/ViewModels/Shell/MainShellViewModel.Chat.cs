using Pylon.Core.Chat;
using Pylon.Core.Domain;
using Pylon.Core.Scratch;
using Pylon.Core.Services;
using Pylon.Core.ViewModels.Features.Workspace;

namespace Pylon.Core.ViewModels.Shell;

public sealed record AgentOpenModeOption(string Key, string Label, string Description)
{
    public override string ToString() => Label;
}

public sealed record ChatPeerOption(string TabKey, string Title, string WorkingDirectory, string Preview);

public sealed record ChatTransferResult(bool Ok, string Message, string? HandoffPath = null);

// Chat/Terminal open mode: settings choose the mode; the agent is chosen when a new conversation starts.
public sealed partial class MainShellViewModel
{
    public const string AgentOpenModeTerminal = "terminal";
    public const string AgentOpenModeChat = "chat";

    private string _agentOpenMode = AgentOpenModeTerminal;

    /// <summary>
    /// Tests replace PATH probing. Production uses the same lookup as plugin install, plus the default
    /// install folders of grok (~/.grok/bin) and agy that are not always on PATH.
    /// </summary>
    public Func<string, bool> IsCliInstalled { get; set; } = command => AgentCliLocator.IsInstalled(command);

    /// <summary>
    /// Shown when Chat/Terminal mode starts a new conversation and more than one agent is installed.
    /// Returns the agent key, or null if the user cancelled.
    /// </summary>
    public Func<IReadOnlyList<DefaultAgentOption>, string?>? PickWorkspaceAgent { get; set; }

    public static IReadOnlyList<AgentOpenModeOption> AgentOpenModeOptions { get; } =
    [
        new(AgentOpenModeTerminal, "터미널 모드", "프로젝트와 워크트리를 터미널로 엽니다."),
        new(AgentOpenModeChat, "Chat 모드", "프로젝트와 워크트리를 Chat으로 엽니다. 시작할 때 설치된 에이전트를 고릅니다.")
    ];

    public static IReadOnlyList<DefaultAgentOption> WorkspaceAgentChoices { get; } =
    [
        new("claude", "Claude Code", "claude CLI로 시작합니다."),
        new("codex", "Codex", "codex CLI로 시작합니다."),
        new("agy", "Antigravity", "agy CLI로 시작합니다."),
        new("grok", "Grok", "grok CLI로 시작합니다.")
    ];

    public string AgentOpenMode => _agentOpenMode;

    public bool IsChatOpenMode => string.Equals(_agentOpenMode, AgentOpenModeChat, StringComparison.OrdinalIgnoreCase);

    public AgentOpenModeOption SelectedAgentOpenModeOption
    {
        get => AgentOpenModeOptions.FirstOrDefault(o => string.Equals(o.Key, _agentOpenMode, StringComparison.OrdinalIgnoreCase))
            ?? AgentOpenModeOptions[0];
        set
        {
            if (value is null)
            {
                return;
            }

            SetAgentOpenMode(value.Key);
        }
    }

    public string WorkspaceOpenHint => IsChatOpenMode
        ? "클릭: 시작하기 · 드래그: 그룹 이동 · 우클릭: 메뉴"
        : "클릭: 터미널 열기 · 드래그: 그룹 이동 · 우클릭: 메뉴";

    private void InitAgentOpenMode()
    {
        _agentOpenMode = NormalizeAgentOpenMode(_workspaceState.InitialUiState?.AgentOpenMode);
    }

    public void SetAgentOpenMode(string? mode)
    {
        var normalized = NormalizeAgentOpenMode(mode);
        if (string.Equals(_agentOpenMode, normalized, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _agentOpenMode = normalized;
        OnPropertyChanged(nameof(AgentOpenMode));
        OnPropertyChanged(nameof(IsChatOpenMode));
        OnPropertyChanged(nameof(SelectedAgentOpenModeOption));
        OnPropertyChanged(nameof(EmptyWorkspaceActionLabel));
        OnPropertyChanged(nameof(WorkspaceOpenHint));
        PersistAppState(force: true);
    }

    private static string NormalizeAgentOpenMode(string? raw) =>
        string.Equals(raw?.Trim(), AgentOpenModeChat, StringComparison.OrdinalIgnoreCase)
            ? AgentOpenModeChat
            : AgentOpenModeTerminal;

    public IReadOnlyList<DefaultAgentOption> ListInstalledWorkspaceAgents() =>
        WorkspaceAgentChoices.Where(o => IsCliInstalled(o.Key)).ToList();

    /// <summary>
    /// Opens the current workspace in the saved Chat/Terminal mode.
    /// Chat mode with an existing folder terminal still attaches that terminal so two processes
    /// do not resume the same conversation.
    /// </summary>
    private Task OpenWorkspaceInCurrentModeAsync(string path, string label, string? projectId, string? worktreeId)
    {
        if (IsChatOpenMode)
        {
            return OpenWorkspaceChatAsync(path, label, projectId, worktreeId);
        }

        return OpenWorkspaceTerminalAsync(path, label, projectId, worktreeId, openNew: () =>
        {
            var (resumeCmd, resumeId) = ResolveResumeCommandForDirectory(path);
            OpenPowerShellForPath(path, label, resumeCmd, resumeId, projectId);
            StatusMessage = !string.IsNullOrWhiteSpace(resumeCmd)
                ? $"작업공간 에이전트 복구: {label}"
                : $"작업공간 터미널 열기: {label}";
        });
    }

    private async Task OpenWorkspaceChatAsync(string path, string label, string? projectId, string? worktreeId)
    {
        if (Workspace.FindAgentChatForDirectory(path) is { } openChat)
        {
            if (!string.IsNullOrWhiteSpace(projectId))
            {
                Workspace.SwitchProjectScope(projectId, worktreeId);
            }

            Workspace.OpenOrFocusAgentChat(path, openChat.Document.Title, projectId, label, returnToWorkspace: true);
            StatusMessage = $"대화 열기: {label}";
            return;
        }

        // A live terminal already owns this folder: show it instead of starting Chat on the same conversation.
        var request = ++_workspaceTerminalRequest;
        if (Workspace.FindTerminalForDirectory(path) is { } openTerminal)
        {
            if (!string.IsNullOrWhiteSpace(projectId))
            {
                Workspace.SwitchProjectScope(projectId, worktreeId);
            }

            Workspace.FocusTerminal(openTerminal);
            return;
        }

        if (Workspace.UsesTerminalDaemon)
        {
            var sessions = await PylonTerminalDaemonClient.ListSessionsAsync(timeoutMs: 600);
            if (request != _workspaceTerminalRequest)
            {
                return;
            }

            var live = sessions
                .Where(s => s.IsRunning && WorkspacePath.IsSame(s.WorkingDirectory, path))
                .OrderByDescending(s => !string.IsNullOrWhiteSpace(s.ActiveAgent))
                .FirstOrDefault();
            if (live is not null && Workspace.FindTerminalForDirectory(path) is null)
            {
                if (!string.IsNullOrWhiteSpace(projectId))
                {
                    Workspace.SwitchProjectScope(projectId, worktreeId);
                }

                Workspace.AttachToDaemonSession(live.SessionKey, live.WorkingDirectory, label, projectId, worktreeId);
                StatusMessage = $"실행 중인 터미널에 연결: {label}";
                return;
            }
        }

        StartWorkspaceChat(path, label, projectId);
    }

    private void StartWorkspaceChat(string path, string label, string? projectId)
    {
        var (resumeCmd, resumeId) = ResolveResumeCommandForDirectory(path);
        var resumeAgent = AgentKeyFromLaunchCommand(resumeCmd);
        var configuredScratchAgent = ScratchFolder.IsScratch(path)
            ? ScratchFolder.ReadInfo(path)?.Agent?.Trim().ToLowerInvariant()
            : null;

        string? agent;
        if (!string.IsNullOrWhiteSpace(resumeAgent))
        {
            agent = resumeAgent;
        }
        else if (CardOpenRules.IsShell(configuredScratchAgent))
        {
            OpenPowerShellForPath(path, label, projectId);
            StatusMessage = $"터미널 열기: {label}";
            return;
        }
        else if (!string.IsNullOrWhiteSpace(configuredScratchAgent))
        {
            agent = configuredScratchAgent;
        }
        else
        {
            agent = ChooseWorkspaceAgent();
        }

        if (string.IsNullOrWhiteSpace(agent))
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(projectId))
        {
            Workspace.SwitchProjectScope(projectId, FindWorktreeIdForPath(path));
        }

        if (AgentTypeMetadata.TryParseAgentType(agent, out var chatAgent) && AgentChatAgents.Supports(chatAgent))
        {
            var agentLabel = AgentChatAgents.Label(chatAgent);
            Workspace.OpenOrFocusAgentChat(
                path,
                $"{label} · {agentLabel}",
                projectId,
                label,
                returnToWorkspace: true,
                resumeSessionId: resumeId,
                agent: chatAgent);
            StatusMessage = string.IsNullOrWhiteSpace(resumeId)
                ? $"{agentLabel} 대화 열기: {label}"
                : $"{agentLabel} 대화 이어하기: {label}";
            return;
        }

        // Agents without a Chat UI (codex, …) still start in a terminal.
        var launch = AgentTypeMetadata.TryParseAgentType(agent, out var agentType)
            ? AgentTypeMetadata.GetDefaultLaunchCommand(agentType, label)
            : agent;
        OpenPowerShellForPath(path, label, resumeCmd ?? launch, resumeId, projectId);
        StatusMessage = $"에이전트 시작: {label} ({agent})";
    }

    private string? ChooseWorkspaceAgent()
    {
        var installed = ListInstalledWorkspaceAgents();
        if (installed.Count == 0)
        {
            StatusMessage = "설치된 에이전트 CLI를 찾지 못했습니다. claude, codex, agy, grok 중 하나를 설치해 주세요.";
            return null;
        }

        if (installed.Count == 1)
        {
            return installed[0].Key;
        }

        if (PickWorkspaceAgent is not null)
        {
            string? picked = null;
            _dispatcher.Invoke(() => picked = PickWorkspaceAgent(installed));
            return string.IsNullOrWhiteSpace(picked) ? null : picked.Trim().ToLowerInvariant();
        }

        return installed[0].Key;
    }

    /// <summary>
    /// Ctrl+B V / - on a Chat card: pick an installed agent and open it in the new pane,
    /// shown as Chat or Terminal according to the current open mode.
    /// </summary>
    private void SplitFocusedChat(DocumentWorkspaceTabViewModel chatCard, WorkspaceSplitOrientation orientation)
    {
        var focused = chatCard.FocusedPane ?? chatCard.RootTab;
        if (focused.Document is not AgentChatTabViewModel chat)
        {
            return;
        }

        var agent = ChooseWorkspaceAgent();
        if (string.IsNullOrWhiteSpace(agent))
        {
            return;
        }

        if (IsChatOpenMode && AgentTypeMetadata.TryParseAgentType(agent, out var chatAgent) && AgentChatAgents.Supports(chatAgent))
        {
            var agentLabel = AgentChatAgents.Label(chatAgent);
            Workspace.OpenAgentChatSplit(chatCard, orientation, chatAgent, $"{chatCard.ProjectName} · {agentLabel}");
            StatusMessage = $"{agentLabel} 대화 분할: {chat.Title}";
            return;
        }

        var zone = orientation == WorkspaceSplitOrientation.Horizontal ? TileDropZone.Right : TileDropZone.Bottom;
        var parsed = AgentTypeMetadata.TryParseAgentType(agent, out var agentType);
        var launch = parsed
            ? AgentTypeMetadata.GetDefaultLaunchCommand(agentType, chat.Title)
            : agent;
        var badge = parsed
            ? AgentTypeMetadata.ToBadgeText(agentType)
            : agent;
        var tab = Workspace.OpenAgentCardBeside(
            chatCard.RootTab,
            chat.WorkingDirectory,
            zone,
            $"{chatCard.ProjectName} · {badge}",
            launch,
            badge,
            chatCard.RootTab.AreaWorktreeId);
        Workspace.ActiveTab = tab;
        (tab.FocusedPane ?? tab).RequestTerminalFocus();
        StatusMessage = $"에이전트 분할: {chat.Title} ({badge})";
    }

    public IReadOnlyList<ChatPeerOption> ListChatPeers(AgentChatTabViewModel source)
    {
        return Workspace.ListOpenAgentChats()
            .Where(chat => !ReferenceEquals(chat, source))
            .Select(chat => new ChatPeerOption(
                chat.TabKey,
                PeerTitle(chat),
                chat.WorkingDirectory,
                PeerPreview(chat)))
            .ToList();
    }

    public ChatTransferResult SendChatMessage(AgentChatTabViewModel source, string? targetTabKey, string? composerText)
    {
        var target = ResolveChatPeer(source, targetTabKey, out var error);
        if (target is null)
        {
            return FailTransfer(error);
        }

        var body = FirstNonEmpty(composerText, source.LastAssistantText(), source.LastUserText());
        if (string.IsNullOrWhiteSpace(body))
        {
            return FailTransfer("보낼 내용이 없습니다.");
        }

        target.SendUserMessage(ClaudeChatTranscript.ComposeSendText(body));
        Workspace.FocusAgentChat(target);
        var message = $"Chat으로 보냄: {PeerTitle(target)}";
        StatusMessage = message;
        return new ChatTransferResult(true, message);
    }

    public ChatTransferResult HandoffChat(AgentChatTabViewModel source, string? targetTabKey)
    {
        var target = ResolveChatPeer(source, targetTabKey, out var error);
        if (target is null)
        {
            return FailTransfer(error);
        }

        var events = source.SnapshotLog();
        if (events.Count == 0)
        {
            return FailTransfer("넘길 대화가 없습니다.");
        }

        string path;
        try
        {
            path = ClaudeChatHandoff.Write(
                ClaudeChatStore.Default.HandoffsDirectory,
                source.ExportTranscript(),
                source.Title,
                source.WorkingDirectory,
                source.ConversationId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return FailTransfer($"핸드오프 파일을 쓰지 못했습니다: {ex.Message}");
        }

        target.SendUserMessage(ClaudeChatHandoff.PointerPrompt(path));
        Workspace.FocusAgentChat(target);
        var message = $"핸드오프: {PeerTitle(target)}";
        StatusMessage = message;
        return new ChatTransferResult(true, message, path);
    }

    private AgentChatTabViewModel? ResolveChatPeer(AgentChatTabViewModel source, string? targetTabKey, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(targetTabKey))
        {
            error = "받을 Chat을 고르세요.";
            return null;
        }

        if (string.Equals(source.TabKey, targetTabKey.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            error = "같은 Chat으로는 보낼 수 없습니다.";
            return null;
        }

        var target = Workspace.ListOpenAgentChats()
            .FirstOrDefault(chat => string.Equals(chat.TabKey, targetTabKey.Trim(), StringComparison.OrdinalIgnoreCase));
        if (target is null)
        {
            error = "받을 Chat을 찾을 수 없습니다.";
            return null;
        }

        return target;
    }

    private ChatTransferResult FailTransfer(string message)
    {
        StatusMessage = message;
        return new ChatTransferResult(false, message);
    }

    private static string PeerTitle(AgentChatTabViewModel chat) =>
        string.IsNullOrWhiteSpace(chat.ConversationId)
            ? chat.Title
            : $"{chat.Title} · 분할";

    private static string PeerPreview(AgentChatTabViewModel chat)
    {
        var text = chat.LastAssistantText() ?? chat.LastUserText() ?? chat.WorkingDirectory;
        text = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return text.Length <= 80 ? text : text[..80] + "…";
    }

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim();

    private static string? AgentKeyFromLaunchCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return null;
        }

        var token = command.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries)[0];
        return AgentTypeMetadata.TryParseAgentType(token, out var agentType)
            ? AgentTypeMetadata.ToBadgeText(agentType)
            : token.ToLowerInvariant();
    }
}
