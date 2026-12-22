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
        Sidebar.IsScratchVisible = true;
    }

    public void SetAgentOpenMode(string? mode)
    {
        var normalized = NormalizeAgentOpenMode(mode);
        if (string.Equals(_agentOpenMode, normalized, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _agentOpenMode = normalized;
        Sidebar.IsScratchVisible = true;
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

    public IReadOnlyList<DefaultAgentOption> ListInstalledChatAgents() =>
        WorkspaceAgentChoices.Where(o => AgentChatAgents.Supports(o.Key) && IsCliInstalled(o.Key)).ToList();

    /// <summary>
    /// Opens the current workspace in the saved Chat/Terminal mode.
    /// Scratch pads always open in Chat mode. Chat mode with an existing folder terminal still attaches
    /// that terminal so two processes do not resume the same conversation.
    /// </summary>
    private Task OpenWorkspaceInCurrentModeAsync(string path, string label, string? projectId, string? worktreeId, bool autoOpened = false)
    {
        if (IsChatOpenMode || ScratchFolder.IsScratch(path))
        {
            return OpenWorkspaceChatAsync(path, label, projectId, worktreeId);
        }

        return OpenWorkspaceTerminalAsync(path, label, projectId, worktreeId, openNew: () =>
        {
            var (resumeCmd, resumeId) = ResolveResumeCommandForDirectory(path);
            OpenPowerShellForPath(path, label, resumeCmd, resumeId, projectId, autoOpened: autoOpened);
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
            var pipeName = Workspace.TerminalDaemonPipeName ?? PylonTerminalDaemonProtocol.DefaultPipeName;
            var sessions = await PylonTerminalDaemonClient.ListSessionsAsync(pipeName: pipeName, timeoutMs: 600);
            _dispatcher.Invoke(() =>
            {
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

                StartWorkspaceChat(path, label, projectId);
            });
            return;
        }

        StartWorkspaceChat(path, label, projectId);
    }

    private void StartWorkspaceChat(string path, string label, string? projectId)
    {
        var isScratch = ScratchFolder.IsScratch(path);
        var (resumeCmd, resumeId) = ResolveResumeCommandForDirectory(path);
        var resumeAgent = AgentKeyFromLaunchCommand(resumeCmd);
        var configuredScratchAgent = isScratch
            ? ScratchFolder.ReadInfo(path)?.Agent?.Trim().ToLowerInvariant()
            : null;

        string? agent;
        if (!string.IsNullOrWhiteSpace(resumeAgent) && (!isScratch || AgentChatAgents.Supports(resumeAgent)))
        {
            agent = resumeAgent;
        }
        else if (isScratch)
        {
            // 낙서장은 ChatMode 전용: 지원하지 않는 예전 에이전트(codex/shell)는 설치된 Chat 에이전트로 폴백한다.
            agent = !string.IsNullOrWhiteSpace(configuredScratchAgent) && AgentChatAgents.Supports(configuredScratchAgent)
                ? configuredScratchAgent
                : ListInstalledChatAgents().FirstOrDefault()?.Key ?? "claude";
            resumeId = null;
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

    public ChatTransferResult SwitchChatAgent(AgentChatTabViewModel source, string? targetAgentKey)
    {
        if (source is null)
        {
            return FailTransfer("전환할 Chat을 찾을 수 없습니다.");
        }

        if (string.IsNullOrWhiteSpace(targetAgentKey) ||
            !AgentTypeMetadata.TryParseAgentType(targetAgentKey.Trim(), out var targetAgent) ||
            !AgentChatAgents.Supports(targetAgent))
        {
            return FailTransfer("Chat 모드를 지원하는 에이전트를 고르세요.");
        }

        var (ok, message, handoffPath) = source.SwitchAgent(targetAgent, ClaudeChatStore.Default.HandoffsDirectory);
        if (!ok)
        {
            return FailTransfer(message);
        }

        if (ScratchFolder.IsScratch(source.WorkingDirectory))
        {
            ScratchFolder.SetAgent(source.WorkingDirectory, source.AgentKey);
        }

        PersistAppState();
        StatusMessage = message;
        return new ChatTransferResult(true, message, handoffPath);
    }

    /// <summary>
    /// ChatMode '@' 자동완성에 보일 3개 카테고리 목록을 만든다:
    /// 1) 고정 낙서장(봇)  2) 설치된 Chat 에이전트  3) 독립 작업공간(프로젝트 루트 + 각 워크트리).
    /// 자기 자신(현재 폴더·현재 에이전트)은 제외한다.
    /// </summary>
    public IReadOnlyList<ChatMentionOption> ListChatMentions(AgentChatTabViewModel source)
    {
        var items = new List<ChatMentionOption>();
        var currentDir = source is null ? string.Empty : WorkspacePath.Normalize(source.WorkingDirectory);

        // 1. 고정 낙서장(봇)
        var scratchProjects = _workspaceState.GetAllProjects()
            .Where(p => string.Equals(p.GroupId, DefaultProjectGroupIds.Scratch, StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(p.RootPath) &&
                        Directory.Exists(p.RootPath) &&
                        ScratchFolder.IsPinned(p.RootPath))
            .OrderBy(p => ScratchFolder.DisplayName(p.RootPath), StringComparer.CurrentCultureIgnoreCase);

        foreach (var pad in scratchProjects)
        {
            var padPath = WorkspacePath.Normalize(pad.RootPath);
            if (!string.IsNullOrEmpty(currentDir) && WorkspacePath.IsSame(padPath, currentDir))
            {
                continue;
            }

            var configuredAgent = ResolveScratchChatAgent(padPath);
            var agentKey = AgentChatAgents.Key(configuredAgent);
            var agentLabel = AgentChatAgents.Label(configuredAgent);
            var displayName = ScratchFolder.DisplayName(padPath);

            items.Add(new ChatMentionOption(
                Kind: ChatMentionKinds.Scratch,
                Id: padPath,
                Label: displayName,
                Detail: $"{agentLabel} · 고정 낙서장",
                Path: padPath,
                AgentKey: agentKey,
                AgentLabel: agentLabel));
        }

        // 2. 설치된 Chat 에이전트 (현재 대화 중인 에이전트 제외)
        foreach (var choice in ListInstalledChatAgents())
        {
            if (source is not null && string.Equals(choice.Key, source.AgentKey, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var agentType = AgentChatAgents.Parse(choice.Key);
            var label = AgentChatAgents.Label(agentType);
            items.Add(new ChatMentionOption(
                Kind: ChatMentionKinds.Agent,
                Id: choice.Key,
                Label: label,
                Detail: "현재 폴더에서 읽기 전용 1턴 호출",
                Path: null,
                AgentKey: choice.Key,
                AgentLabel: label));
        }

        // 3. 작업공간 (프로젝트 루트 + 각 워크트리를 독립 항목으로)
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(currentDir))
        {
            seenPaths.Add(currentDir);
        }

        var workspaces = _workspaceState.GetAllProjects()
            .Where(p => p.IsRealPath && !string.Equals(p.GroupId, DefaultProjectGroupIds.Scratch, StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase);

        foreach (var project in workspaces)
        {
            var rootPath = WorkspacePath.Normalize(project.RootPath);
            if (seenPaths.Add(rootPath))
            {
                var openChat = Workspace.FindLastActiveAgentChatForDirectory(rootPath, exclude: source);
                var detail = openChat is not null
                    ? $"{openChat.AgentLabel} 열림 · Enter 전달 · Shift+Enter 경로 참조"
                    : rootPath;
                items.Add(new ChatMentionOption(
                    Kind: ChatMentionKinds.Workspace,
                    Id: rootPath,
                    Label: project.Name,
                    Detail: detail,
                    Path: rootPath,
                    AgentKey: openChat?.AgentKey,
                    AgentLabel: openChat?.AgentLabel,
                    OpenChatTabKey: openChat?.TabKey,
                    IsWorktree: false));
            }

            var worktrees = _workspaceState.GetAllWorktrees()
                .Where(w => string.Equals(w.ProjectId, project.Id, StringComparison.OrdinalIgnoreCase) &&
                            w.IsRealPath &&
                            !string.IsNullOrWhiteSpace(w.Path))
                .OrderBy(w => w.Name, StringComparer.CurrentCultureIgnoreCase);

            foreach (var wt in worktrees)
            {
                var wtPath = WorkspacePath.Normalize(wt.Path);
                if (!seenPaths.Add(wtPath))
                {
                    continue;
                }

                var openChat = Workspace.FindLastActiveAgentChatForDirectory(wtPath, exclude: source);
                var branch = string.IsNullOrWhiteSpace(wt.BranchName) ? null : wt.BranchName.Trim();
                var detail = openChat is not null
                    ? (branch is not null ? $"{branch} · {openChat.AgentLabel} 열림" : $"{openChat.AgentLabel} 열림")
                    : (branch is not null ? $"{branch} · {wtPath}" : wtPath);

                items.Add(new ChatMentionOption(
                    Kind: ChatMentionKinds.Workspace,
                    Id: wtPath,
                    Label: $"{project.Name} / {wt.Name}",
                    Detail: detail,
                    Path: wtPath,
                    AgentKey: openChat?.AgentKey,
                    AgentLabel: openChat?.AgentLabel,
                    OpenChatTabKey: openChat?.TabKey,
                    IsWorktree: true,
                    BranchName: branch));
            }
        }

        return items;
    }

    /// <summary>
    /// Chat 입력과 함께 선택된 '@' 멘션을 처리한다.
    /// - @고정낙서장 / @에이전트: 현재 채팅창 안에 읽기 전용 1턴 인라인 게스트 호출 (1차: 첫 번째 봇 1명)
    /// - @작업공간(프로젝트 루트 / 워크트리): 열린 Chat이 있고 참조 전용(Mode=reference)이 아니면 마지막 활성 에이전트로 전달(포커스 유지),
    ///   그렇지 않으면 경로 참조로 프롬프트에 주입.
    /// </summary>
    public ChatMentionDispatchResult SendChatMessageWithMentions(
        AgentChatTabViewModel source,
        string? rawText,
        IReadOnlyList<ChatMentionSelection>? mentions)
    {
        var text = rawText?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(text))
        {
            return new ChatMentionDispatchResult(false, "보낼 내용이 없습니다.");
        }

        if (mentions is null || mentions.Count == 0)
        {
            source.SendUserMessage(text);
            return new ChatMentionDispatchResult(true, null, "main");
        }

        var catalog = ListChatMentions(source);
        ChatMentionOption? guestOption = null;
        var forwardTargets = new List<(ChatMentionOption Option, AgentChatTabViewModel Chat)>();
        var seenForwardTabKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pathReferences = new List<ChatMentionOption>();
        var seenRefPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var sel in mentions)
        {
            var matched = ResolveMentionSelection(sel, catalog);
            if (matched is null)
            {
                continue;
            }

            if (matched.Kind is ChatMentionKinds.Scratch or ChatMentionKinds.Agent)
            {
                guestOption ??= matched;
                continue;
            }

            if (matched.Kind == ChatMentionKinds.Workspace)
            {
                var forceReference = string.Equals(sel.Mode, "reference", StringComparison.OrdinalIgnoreCase);
                var targetChat = !forceReference && !string.IsNullOrWhiteSpace(matched.Path)
                    ? Workspace.FindLastActiveAgentChatForDirectory(matched.Path, exclude: source)
                    : null;

                if (targetChat is not null)
                {
                    if (seenForwardTabKeys.Add(targetChat.TabKey))
                    {
                        forwardTargets.Add((matched, targetChat));
                    }
                }
                else if (!string.IsNullOrWhiteSpace(matched.Path) && seenRefPaths.Add(WorkspacePath.Normalize(matched.Path)))
                {
                    pathReferences.Add(matched);
                }
            }
        }

        var refBlock = ChatMentionPromptBuilder.BuildPathReferenceBlock(pathReferences);

        // 1) 인라인 게스트 호출 (@고정낙서장 또는 @에이전트)
        if (guestOption is not null)
        {
            var guestAgent = guestOption.Kind == ChatMentionKinds.Scratch && !string.IsNullOrWhiteSpace(guestOption.Path)
                ? ResolveScratchChatAgent(guestOption.Path)
                : AgentChatAgents.Parse(guestOption.AgentKey ?? guestOption.Id);

            var events = source.SnapshotLog();
            var recentContext = events.Count > 0
                ? ClaudeChatTranscript.RecentSummary(events, ChatMentionPromptBuilder.MaxRecentContextChars)
                : string.Empty;

            string? handoffPath = null;
            if (events.Count > 0)
            {
                var fullMarkdown = source.ExportTranscript();
                if (fullMarkdown.Length > ChatMentionPromptBuilder.MaxRecentContextChars)
                {
                    try
                    {
                        handoffPath = ClaudeChatHandoff.Write(
                            ClaudeChatStore.Default.HandoffsDirectory,
                            fullMarkdown,
                            source.Title,
                            source.WorkingDirectory,
                            source.ConversationId);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        handoffPath = null;
                    }
                }
            }

            var guestPrompt = ChatMentionPromptBuilder.BuildGuestPrompt(
                guestOption.Kind,
                guestOption.Label,
                text,
                guestOption.Kind == ChatMentionKinds.Scratch ? guestOption.Path : null,
                recentContext,
                handoffPath,
                refBlock);

            var request = new ChatGuestRequest(
                Kind: guestOption.Kind,
                Label: guestOption.Label,
                Agent: guestAgent,
                WorkingDirectory: source.WorkingDirectory,
                DisplayText: text,
                PromptText: guestPrompt,
                ScratchFolderPath: guestOption.Kind == ChatMentionKinds.Scratch ? guestOption.Path : null);

            var result = source.RunInlineGuestCall(request);
            if (!result.Ok && !string.IsNullOrWhiteSpace(result.Message))
            {
                StatusMessage = result.Message;
            }

            return result;
        }

        // 2) 열린 작업공간 Chat으로 전달 (포커스를 뺏지 않고 현재 채팅창에 전달 카드 기록)
        if (forwardTargets.Count > 0)
        {
            var delivered = new List<ChatForwardedTarget>();
            var forwardPayload = ChatMentionPromptBuilder.BuildForwardMessage(source.Title, text, refBlock);
            foreach (var (option, targetChat) in forwardTargets)
            {
                targetChat.SendUserMessage(forwardPayload);
                delivered.Add(new ChatForwardedTarget(
                    targetChat.TabKey,
                    PeerTitle(targetChat),
                    option.Label,
                    targetChat.AgentLabel,
                    targetChat.WorkingDirectory));
            }

            source.RecordWorkspaceForward(text, delivered);
            var summary = delivered.Count == 1
                ? $"@{delivered[0].Label}({delivered[0].AgentLabel})으로 전달했습니다."
                : $"작업공간 {delivered.Count}곳으로 전달했습니다.";
            StatusMessage = summary;
            return new ChatMentionDispatchResult(true, summary, "forwarded");
        }

        // 3) 경로 참조만 있는 경우: 현재 에이전트에게 경로 블록을 붙여 전송 (화면 말풍선은 깔끔하게 원문 유지)
        var promptWithRefs = ChatMentionPromptBuilder.AppendPathReferences(text, refBlock);
        source.SendUserMessage(promptWithRefs, displayText: text);
        return new ChatMentionDispatchResult(true, null, "reference");
    }

    /// <summary>인라인 게스트 말풍선의 '[이 봇으로 이어가기]' 클릭 처리.</summary>
    public ChatTransferResult ContinueGuestConversation(
        AgentChatTabViewModel source,
        string? kind,
        string? targetPath,
        string? agentKey)
    {
        if (source is null)
        {
            return FailTransfer("원본 Chat을 찾을 수 없습니다.");
        }

        string? handoffPath = null;
        if (source.HasConversationEvents)
        {
            try
            {
                handoffPath = ClaudeChatHandoff.Write(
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
        }

        if (string.Equals(kind, ChatMentionKinds.Scratch, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(targetPath) &&
            Directory.Exists(targetPath))
        {
            var normalized = WorkspacePath.Normalize(targetPath);
            var pad = _workspaceState.GetAllProjects()
                .FirstOrDefault(p => WorkspacePath.IsSame(p.RootPath, normalized));
            var label = pad?.Name ?? ScratchFolder.DisplayName(normalized);
            var agent = ResolveScratchChatAgent(normalized);
            var agentLabel = AgentChatAgents.Label(agent);
            if (pad is not null)
            {
                Workspace.SwitchProjectScope(pad.Id, null);
            }

            var card = Workspace.OpenOrFocusAgentChat(
                normalized,
                $"{label} · {agentLabel}",
                pad?.Id,
                label,
                returnToWorkspace: true,
                agent: agent);
            if (card.Document is AgentChatTabViewModel targetChat && !string.IsNullOrWhiteSpace(handoffPath))
            {
                targetChat.SendUserMessage(ClaudeChatHandoff.PointerPrompt(handoffPath));
            }

            var msg = $"@{label} Chat으로 이어갑니다.";
            StatusMessage = msg;
            return new ChatTransferResult(true, msg, handoffPath);
        }

        var parsedAgent = AgentChatAgents.Parse(agentKey);
        var hostCard = FindCardContainingChat(source);
        if (hostCard is null)
        {
            return FailTransfer("현재 Chat 카드를 찾을 수 없습니다.");
        }

        var splitLabel = AgentChatAgents.Label(parsedAgent);
        var splitPane = Workspace.OpenAgentChatSplit(
            hostCard,
            WorkspaceSplitOrientation.Horizontal,
            parsedAgent,
            $"{hostCard.ProjectName} · {splitLabel}");
        if (splitPane.Document is AgentChatTabViewModel splitChat && !string.IsNullOrWhiteSpace(handoffPath))
        {
            splitChat.SendUserMessage(ClaudeChatHandoff.PointerPrompt(handoffPath));
        }

        var splitMsg = $"{splitLabel} 분할 Chat으로 이어갑니다.";
        StatusMessage = splitMsg;
        return new ChatTransferResult(true, splitMsg, handoffPath);
    }

    public bool FocusChatByTabKey(string? tabKey)
    {
        if (string.IsNullOrWhiteSpace(tabKey))
        {
            return false;
        }

        return Workspace.FocusAgentChatByKey(tabKey);
    }

    private AgentType ResolveScratchChatAgent(string scratchFolderPath)
    {
        var configured = ScratchFolder.ReadInfo(scratchFolderPath)?.Agent;
        if (!string.IsNullOrWhiteSpace(configured) &&
            AgentTypeMetadata.TryParseAgentType(configured, out var parsed) &&
            AgentChatAgents.Supports(parsed))
        {
            return parsed;
        }

        var installed = ListInstalledChatAgents().FirstOrDefault();
        return installed is not null ? AgentChatAgents.Parse(installed.Key) : AgentType.Claude;
    }

    private DocumentWorkspaceTabViewModel? FindCardContainingChat(AgentChatTabViewModel chat)
    {
        foreach (var tab in Workspace.Tabs)
        {
            if (tab is DocumentWorkspaceTabViewModel card &&
                card.EnumerateDocuments().Any(d => ReferenceEquals(d, chat)))
            {
                return card;
            }
        }

        return null;
    }

    private static ChatMentionOption? ResolveMentionSelection(ChatMentionSelection selection, IReadOnlyList<ChatMentionOption> catalog)
    {
        if (selection is null || string.IsNullOrWhiteSpace(selection.Kind))
        {
            return null;
        }

        var byId = catalog.FirstOrDefault(c =>
            string.Equals(c.Kind, selection.Kind, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(c.Id, selection.Id, StringComparison.OrdinalIgnoreCase));
        if (byId is not null)
        {
            return byId;
        }

        if (!string.IsNullOrWhiteSpace(selection.Path))
        {
            var normalized = WorkspacePath.Normalize(selection.Path);
            var byPath = catalog.FirstOrDefault(c =>
                string.Equals(c.Kind, selection.Kind, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(c.Path) &&
                WorkspacePath.IsSame(c.Path, normalized));
            if (byPath is not null)
            {
                return byPath;
            }
        }

        return catalog.FirstOrDefault(c =>
            string.Equals(c.Kind, selection.Kind, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(c.Label, selection.Label, StringComparison.OrdinalIgnoreCase));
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
