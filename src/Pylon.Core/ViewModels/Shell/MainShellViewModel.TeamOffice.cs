using System.Collections.Concurrent;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Pylon.Core.Delegations;
using Pylon.Core.Domain;
using Pylon.Core.Scratch;
using Pylon.Core.Services;
using Pylon.Core.Terminal;
using Pylon.Core.ViewModels.Features.Workspace;

namespace Pylon.Core.ViewModels.Shell;

public sealed partial class MainShellViewModel
{
    private readonly ConcurrentDictionary<string, byte> _inFlightDelegationDecisions = new(StringComparer.OrdinalIgnoreCase);
    private DelegationStore? _delegationStore;
    private bool _ownsDelegationStore;
    private DelegationBoardState _delegationBoard = DelegationBoardState.Empty();
    private DelegationBoardState? _demoDelegationBoard;
    private bool _isTeamOfficeDemoMode;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWaitingDelegations))]
    [NotifyPropertyChangedFor(nameof(WaitingDelegationBadgeText))]
    [NotifyPropertyChangedFor(nameof(TeamOfficeButtonToolTip))]
    private int _waitingDelegationCount;

    public bool HasWaitingDelegations => WaitingDelegationCount > 0;

    public string WaitingDelegationBadgeText =>
        WaitingDelegationCount > 99 ? "99+" : WaitingDelegationCount.ToString();

    public string TeamOfficeButtonToolTip => WaitingDelegationCount > 0
        ? $"팀 오피스 열기 ({WaitingDelegationCount}건 보고 대기)"
        : "팀 오피스 열기 (비서봇 위임·보고 관제)";

    public DelegationStore DelegationStore => _delegationStore ??= new DelegationStore();

    private void InitTeamOffice(DelegationStore? delegationStore)
    {
        _ownsDelegationStore = delegationStore is null;
        _delegationStore = delegationStore ?? new DelegationStore();
        _delegationStore.Changed += OnDelegationStoreChanged;
        if (TryLoadDelegationBoard(out var loaded, out _))
        {
            _delegationBoard = loaded;
        }
        UpdateWaitingDelegationCount(_delegationBoard);
        _delegationStore.StartWatching();
    }

    private void DisposeTeamOffice()
    {
        if (_delegationStore is null)
        {
            return;
        }

        _delegationStore.Changed -= OnDelegationStoreChanged;
        if (_ownsDelegationStore)
        {
            _delegationStore.Dispose();
        }
    }

    private void OnDelegationStoreChanged(object? sender, DelegationBoardState board)
    {
        var enriched = EnrichBoardWithAssistantName(board);
        _delegationBoard = enriched;
        _dispatcher.Invoke(() =>
        {
            UpdateWaitingDelegationCount(enriched);
            if (!_isTeamOfficeDemoMode)
            {
                Workspace.RefreshOpenTeamOffice(enriched, isDemoMode: false);
            }
        });
    }

    private bool TryLoadDelegationBoard(out DelegationBoardState board, out string? errorMessage)
    {
        try
        {
            board = EnrichBoardWithAssistantName(DelegationStore.Load());
            errorMessage = null;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            board = _delegationBoard;
            errorMessage = ex.Message;
            return false;
        }
    }

    private DelegationBoardState EnrichBoardWithAssistantName(DelegationBoardState board)
    {
        if (!string.IsNullOrWhiteSpace(board.AssistantName) &&
            !string.Equals(board.AssistantName, DelegationBoardState.DefaultAssistantName, StringComparison.Ordinal))
        {
            return board;
        }

        var pinnedBot = _workspaceState.GetAllProjects()
            .FirstOrDefault(p =>
                p.IsRealPath &&
                string.Equals(p.GroupId, DefaultProjectGroupIds.Scratch, StringComparison.OrdinalIgnoreCase) &&
                ScratchFolder.IsPinned(p.RootPath));

        if (pinnedBot is null)
        {
            return board;
        }

        var display = ScratchFolder.DisplayName(pinnedBot.RootPath);
        return string.IsNullOrWhiteSpace(display)
            ? board
            : board with { AssistantName = display };
    }

    private void UpdateWaitingDelegationCount(DelegationBoardState board)
    {
        WaitingDelegationCount = board.Delegations.Count(d => d.Status == DelegationStatus.WaitingDecision);
    }

    [RelayCommand]
    public void OpenTeamOffice()
    {
        string? loadError = null;
        if (TryLoadDelegationBoard(out var loaded, out loadError))
        {
            _delegationBoard = loaded;
        }

        UpdateWaitingDelegationCount(_delegationBoard);

        var activeBoard = _isTeamOfficeDemoMode
            ? (_demoDelegationBoard ??= DelegationSampleSeed.CreateSampleBoard())
            : _delegationBoard;

        Workspace.OpenOrFocusTeamOffice(
            activeBoard,
            _isTeamOfficeDemoMode,
            HandleTeamOfficeDecisionAsync,
            JumpToDelegationSessionAsync,
            SetTeamOfficeDemoMode,
            RefreshTeamOfficeFromDisk,
            DismissDelegation);

        StatusMessage = !string.IsNullOrWhiteSpace(loadError)
            ? $"위임 보드 읽기 오류: {loadError}"
            : WaitingDelegationCount > 0
                ? $"팀 오피스 열기 ({WaitingDelegationCount}건 보고 대기)"
                : "팀 오피스 열기";
    }

    public void RefreshTeamOfficeFromDisk()
    {
        if (!TryLoadDelegationBoard(out var loaded, out var loadError))
        {
            StatusMessage = $"위임 보드 읽기 오류: {loadError}";
            return;
        }

        _delegationBoard = loaded;
        UpdateWaitingDelegationCount(_delegationBoard);
        if (!_isTeamOfficeDemoMode)
        {
            Workspace.RefreshOpenTeamOffice(_delegationBoard, isDemoMode: false);
        }
    }

    /// <summary>Called via the hook pipe when the CLI mutates delegations.json while the desktop app is open.</summary>
    public AgentHookEventResponse RefreshDelegationsFromExternal()
    {
        try
        {
            var loaded = EnrichBoardWithAssistantName(DelegationStore.Load());
            _dispatcher.Invoke(() =>
            {
                _delegationBoard = loaded;
                UpdateWaitingDelegationCount(_delegationBoard);
                if (!_isTeamOfficeDemoMode)
                {
                    Workspace.RefreshOpenTeamOffice(_delegationBoard, isDemoMode: false);
                }
            });
            return new AgentHookEventResponse(true, null, WorktreeRunStatus.Idle, Message: "delegations_refreshed");
        }
        catch (Exception ex)
        {
            return new AgentHookEventResponse(false, null, WorktreeRunStatus.Idle, Message: ex.Message);
        }
    }

    public void SetTeamOfficeDemoMode(bool enabled)
    {
        _isTeamOfficeDemoMode = enabled;
        if (enabled)
        {
            _demoDelegationBoard ??= DelegationSampleSeed.CreateSampleBoard();
            Workspace.RefreshOpenTeamOffice(_demoDelegationBoard, isDemoMode: true);
            StatusMessage = "팀 오피스 데모 시나리오 표시 중";
        }
        else
        {
            if (TryLoadDelegationBoard(out var loaded, out var loadError))
            {
                _delegationBoard = loaded;
                StatusMessage = "팀 오피스 실제 위임 상태로 전환";
            }
            else
            {
                StatusMessage = $"위임 보드 읽기 오류: {loadError}";
            }

            UpdateWaitingDelegationCount(_delegationBoard);
            Workspace.RefreshOpenTeamOffice(_delegationBoard, isDemoMode: false);
        }
    }

    public void DismissDelegation(string delegationId)
    {
        if (string.IsNullOrWhiteSpace(delegationId))
        {
            return;
        }

        if (_isTeamOfficeDemoMode && _demoDelegationBoard is not null)
        {
            _demoDelegationBoard = _demoDelegationBoard with
            {
                UpdatedAt = DateTimeOffset.UtcNow,
                Delegations = _demoDelegationBoard.Delegations
                    .Where(d => !string.Equals(d.DelegationId, delegationId, StringComparison.OrdinalIgnoreCase))
                    .ToList()
            };
            Workspace.RefreshOpenTeamOffice(_demoDelegationBoard, isDemoMode: true);
            return;
        }

        try
        {
            _delegationBoard = EnrichBoardWithAssistantName(DelegationStore.Remove(delegationId));
            UpdateWaitingDelegationCount(_delegationBoard);
            Workspace.RefreshOpenTeamOffice(_delegationBoard, isDemoMode: false);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            StatusMessage = $"위임 항목 삭제 실패: {ex.Message}";
        }
    }

    /// <summary>
    /// Executes a director decision from the Team Office B overlay:
    /// reuse existing session, handoff to a new agent tab, mark complete, or send a one-line custom instruction.
    /// </summary>
    public async Task<TeamOfficeActionResult> HandleTeamOfficeDecisionAsync(TeamOfficeDecisionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var delegationId = (request.DelegationId ?? string.Empty).Trim();
        var actionWire = DelegationActionTypeJsonConverter.ToWireValue(request.ActionType);
        if (string.IsNullOrWhiteSpace(delegationId))
        {
            return new TeamOfficeActionResult(false, string.Empty, actionWire, "위임 ID가 비어 있습니다.");
        }

        if (!_inFlightDelegationDecisions.TryAdd(delegationId, 0))
        {
            return new TeamOfficeActionResult(false, delegationId, actionWire, "이미 처리 중인 결재 요청입니다.");
        }

        try
        {
            if (_isTeamOfficeDemoMode)
            {
                return HandleDemoTeamOfficeDecision(request with { DelegationId = delegationId });
            }

            DelegationBoardState currentBoard;
            try
            {
                currentBoard = EnrichBoardWithAssistantName(DelegationStore.Load());
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                var err = $"위임 보드 읽기 실패: {ex.Message}";
                _dispatcher.Invoke(() => StatusMessage = err);
                return new TeamOfficeActionResult(false, delegationId, actionWire, err);
            }

            var item = currentBoard.Delegations.FirstOrDefault(d =>
                string.Equals(d.DelegationId, delegationId, StringComparison.OrdinalIgnoreCase));
            if (item is null)
            {
                return new TeamOfficeActionResult(false, delegationId, actionWire,
                    $"위임 항목을 찾을 수 없습니다: {delegationId}");
            }

            var now = DateTimeOffset.UtcNow;

            switch (request.ActionType)
            {
                case DelegationActionType.Complete:
                {
                    var completed = item with
                    {
                        Status = DelegationStatus.Done,
                        Progress = 100,
                        CompletionLabel = string.IsNullOrWhiteSpace(item.CompletionLabel) ? $"{item.Title} 완료" : item.CompletionLabel,
                        SpeechBubble = $"{item.Title} 완료",
                        UpdatedAt = now,
                        LastDecision = new DelegationDecisionRecord(
                            DelegationActionType.Complete,
                            null,
                            null,
                            item.SessionId,
                            now,
                            "디렉터 완료 처리")
                    };

                    SaveAndPushDelegation(completed);
                    var msg = $"완료 처리되었습니다: {item.Title}";
                    _dispatcher.Invoke(() => StatusMessage = msg);
                    return new TeamOfficeActionResult(true, item.DelegationId, "complete", msg);
                }

                case DelegationActionType.Handoff:
                {
                    if (item.Status == DelegationStatus.Done)
                    {
                        var doneMsg = "이미 완료된 위임 항목은 다시 핸드오프할 수 없습니다.";
                        _dispatcher.Invoke(() => StatusMessage = doneMsg);
                        return new TeamOfficeActionResult(false, item.DelegationId, "handoff", doneMsg);
                    }

                    return await ExecuteDelegationHandoffAsync(item, request with { DelegationId = delegationId }, now).ConfigureAwait(false);
                }

                case DelegationActionType.ReuseSession:
                case DelegationActionType.Custom:
                default:
                {
                    if (request.ActionType == DelegationActionType.ReuseSession &&
                        item.Status != DelegationStatus.WaitingDecision)
                    {
                        var busyMsg = "결재 대기 중인 항목만 기존 세션에 이어 지시할 수 있습니다.";
                        _dispatcher.Invoke(() => StatusMessage = busyMsg);
                        return new TeamOfficeActionResult(false, item.DelegationId, actionWire, busyMsg);
                    }

                    var prompt = !string.IsNullOrWhiteSpace(request.Prompt)
                        ? request.Prompt.Trim()
                        : !string.IsNullOrWhiteSpace(item.RecommendedAction?.Prompt)
                            ? item.RecommendedAction.Prompt.Trim()
                            : $"'{item.Title}' 보고 내용을 바탕으로 후속 작업을 이어서 진행해 주세요.";

                    var (delivered, deliveryMessage, resolvedSessionKey) =
                        await DeliverPromptToExistingSessionAsync(item.SessionId, prompt).ConfigureAwait(false);

                    if (!delivered)
                    {
                        _dispatcher.Invoke(() => StatusMessage = deliveryMessage);
                        return new TeamOfficeActionResult(
                            false,
                            item.DelegationId,
                            actionWire,
                            deliveryMessage);
                    }

                    var bubblePreview = request.ActionType == DelegationActionType.Custom
                        ? BuildShortSpeechBubble($"지시 반영 중: {prompt}")
                        : "후속 지시 전달됨 · 수정 시작합니다";

                    var updated = item with
                    {
                        SessionId = string.IsNullOrWhiteSpace(resolvedSessionKey) ? item.SessionId : resolvedSessionKey,
                        Status = DelegationStatus.Running,
                        Progress = 12,
                        SpeechBubble = bubblePreview,
                        ReportSummary = prompt,
                        UpdatedAt = now,
                        LastDecision = new DelegationDecisionRecord(
                            request.ActionType,
                            prompt,
                            item.AgentType,
                            string.IsNullOrWhiteSpace(resolvedSessionKey) ? item.SessionId : resolvedSessionKey,
                            now)
                    };

                    SaveAndPushDelegation(updated);
                    var okMsg = $"{DelegationAgentNames.ToDisplayName(item.AgentType)} 기존 세션에 지시를 전달했습니다.";
                    _dispatcher.Invoke(() => StatusMessage = okMsg);
                    return new TeamOfficeActionResult(
                        true,
                        item.DelegationId,
                        actionWire,
                        okMsg,
                        updated.SessionId);
                }
            }
        }
        finally
        {
            _inFlightDelegationDecisions.TryRemove(delegationId, out _);
        }
    }

    private async Task<TeamOfficeActionResult> ExecuteDelegationHandoffAsync(
        DelegationItem source,
        TeamOfficeDecisionRequest request,
        DateTimeOffset now)
    {
        var targetAgentKey = DelegationAgentNames.NormalizeWireKey(
            !string.IsNullOrWhiteSpace(request.TargetAgent)
                ? request.TargetAgent
                : source.SafeNextTargets.FirstOrDefault() ?? "antigravity");

        if (!DelegationAgentNames.TryToAgentType(targetAgentKey, out var targetAgentType))
        {
            return new TeamOfficeActionResult(false, source.DelegationId, "handoff",
                $"지원하지 않는 핸드오프 대상 에이전트입니다: {targetAgentKey}");
        }

        var targetWorkingDir = ResolveDelegationWorkingDirectory(source);
        if (string.IsNullOrWhiteSpace(targetWorkingDir))
        {
            return new TeamOfficeActionResult(false, source.DelegationId, "handoff",
                "핸드오프할 작업 폴더를 찾을 수 없습니다. 레포지토리를 Pylon에 등록해 주세요.");
        }

        string handoffFile;
        try
        {
            handoffFile = DelegationHandoffFormatter.WriteHandoffFile(
                source,
                targetAgentKey,
                request.Prompt,
                handoffsDirectory: DelegationStore.HandoffsDirectory);
        }
        catch (Exception ex)
        {
            return new TeamOfficeActionResult(false, source.DelegationId, "handoff",
                $"핸드오프 컨텍스트 파일을 만들지 못했습니다: {ex.Message}");
        }

        var launchCommand = DelegationAgentNames.BuildHandoffLaunchCommand(targetAgentType, handoffFile);
        if (string.IsNullOrWhiteSpace(launchCommand))
        {
            return new TeamOfficeActionResult(false, source.DelegationId, "handoff",
                $"{DelegationAgentNames.ToDisplayName(targetAgentKey)} 에이전트 실행 명령을 생성할 수 없습니다.");
        }

        var targetDisplay = DelegationAgentNames.ToDisplayName(targetAgentKey);
        var project = ResolveProjectForDirectory(targetWorkingDir, source.Repo);
        var worktreeId = FindWorktreeIdForPath(targetWorkingDir);
        var tabLabel = $"{(string.IsNullOrWhiteSpace(source.Repo) ? source.Title : source.Repo)} · {targetDisplay}";

        var newTab = OnUiThread(() => Workspace.OpenDelegationTerminal(
            targetWorkingDir,
            tabLabel,
            launchCommand,
            agentBadge: AgentTypeMetadata.ToBadgeText(targetAgentType),
            projectId: project?.Id,
            worktreeId: worktreeId,
            focus: false));

        var handedOffSource = source with
        {
            Status = DelegationStatus.Done,
            Progress = 100,
            CompletionLabel = $"{targetDisplay}로 핸드오프",
            SpeechBubble = $"{targetDisplay}로 인계 완료",
            UpdatedAt = now,
            LastDecision = new DelegationDecisionRecord(
                DelegationActionType.Handoff,
                request.Prompt ?? source.RecommendedAction?.Prompt,
                targetAgentKey,
                newTab.TabKey,
                now,
                handoffFile)
        };

        var childDelegation = new DelegationItem(
            DelegationId: CreateUniqueHandoffChildId(source.DelegationId, now),
            Title: $"{source.Title} · 후속",
            Repo: source.Repo,
            AgentType: targetAgentKey,
            SessionId: newTab.TabKey,
            Status: DelegationStatus.Running,
            Progress: 10,
            CiPassed: null,
            SpeechBubble: string.IsNullOrWhiteSpace(request.Prompt)
                ? "핸드오프 컨텍스트 확인 중..."
                : BuildShortSpeechBubble(request.Prompt),
            ReportSummary: $"{targetDisplay} 새 세션에서 요약 컨텍스트를 이어받아 작업을 시작했습니다.",
            ReportContext: $"직전 {DelegationAgentNames.ToDisplayName(source.AgentType)} 보고({source.Title})의 발견 사항 {source.SafeFindings.Count}건을 전달했습니다.",
            Findings: source.SafeFindings.ToList(),
            RecommendedAction: null,
            NextTargets: DelegationAgentNames.DefaultNextTargets(targetAgentKey).ToList(),
            WorkingDirectory: targetWorkingDir,
            CreatedAt: now,
            UpdatedAt: now);

        _delegationBoard = EnrichBoardWithAssistantName(DelegationStore.Mutate(board =>
        {
            var list = board.Delegations.ToList();
            var idx = list.FindIndex(d => string.Equals(d.DelegationId, source.DelegationId, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                list[idx] = handedOffSource;
            }

            var uniqueChild = childDelegation;
            while (list.Any(d => string.Equals(d.DelegationId, uniqueChild.DelegationId, StringComparison.OrdinalIgnoreCase)))
            {
                uniqueChild = uniqueChild with { DelegationId = CreateUniqueHandoffChildId(source.DelegationId, now) };
            }

            list.Insert(0, uniqueChild);
            return board with { UpdatedAt = now, Delegations = list };
        }));

        _dispatcher.Invoke(() =>
        {
            UpdateWaitingDelegationCount(_delegationBoard);
            Workspace.RefreshOpenTeamOffice(_delegationBoard, isDemoMode: false);
            StatusMessage = $"{targetDisplay} 새 탭으로 핸드오프했습니다: {source.Title}";
        });

        await Task.CompletedTask;
        return new TeamOfficeActionResult(
            true,
            source.DelegationId,
            "handoff",
            $"{targetDisplay} 새 세션으로 요약 컨텍스트를 핸드오프했습니다.",
            newTab.TabKey);
    }

    private async Task<(bool Delivered, string Message, string? ResolvedSessionKey)> DeliverPromptToExistingSessionAsync(
        string? sessionId,
        string prompt)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return (false, "연결된 터미널 세션 ID가 없습니다.", null);
        }

        var trimmedSessionId = sessionId.Trim();

        // 1. Prefer an open in-app terminal tab or split pane (works in both daemon and non-daemon/test modes).
        var found = OnUiThread(() => Workspace.FindTerminalOrPaneByKey(trimmedSessionId));
        if (found is { Pane: var pane } && !pane.IsClosed)
        {
            if (Workspace.UsesTerminalDaemon && pane.UsesDaemonSession)
            {
                var pipeName = Workspace.TerminalDaemonPipeName ?? PylonTerminalDaemonProtocol.DefaultPipeName;
                var sent = await PylonTerminalDaemonClient.SendToSessionAsync(
                    pane.TabKey,
                    prompt,
                    submit: true,
                    paste: prompt.Contains('\n') ? true : null,
                    pipeName: pipeName).ConfigureAwait(false);
                if (sent.Ok)
                {
                    return (true, "기존 데몬 세션으로 지시를 전달했습니다.", pane.TabKey);
                }
            }

            var encoded = TerminalPaste.IsMultiline(prompt)
                ? TerminalPaste.Encode(prompt, bracketedPaste: true)
                : TerminalPaste.Normalize(prompt);
            await pane.SendRawInputAsync(encoded + "\r").ConfigureAwait(false);
            return (true, "열려 있는 터미널 세션으로 지시를 전달했습니다.", pane.TabKey);
        }

        // 2. Fallback to any live PTY daemon session (e.g. running in TUI or detached).
        if (Workspace.UsesTerminalDaemon)
        {
            var pipeName = Workspace.TerminalDaemonPipeName ?? PylonTerminalDaemonProtocol.DefaultPipeName;
            var sessions = await PylonTerminalDaemonClient.ListSessionsAsync(pipeName: pipeName, timeoutMs: 800).ConfigureAwait(false);
            var resolved = DaemonSessionResolver.Resolve(sessions, trimmedSessionId);
            if (resolved.Session is { IsRunning: true } live)
            {
                var sent = await PylonTerminalDaemonClient.SendToSessionAsync(
                    live.SessionKey,
                    prompt,
                    submit: true,
                    paste: prompt.Contains('\n') ? true : null,
                    pipeName: pipeName).ConfigureAwait(false);
                if (sent.Ok)
                {
                    return (true, "실행 중인 데몬 세션으로 지시를 전달했습니다.", live.SessionKey);
                }

                return (false, sent.Error ?? "데몬 세션에 지시를 전달하지 못했습니다.", live.SessionKey);
            }
        }

        return (false, $"대상 세션('{trimmedSessionId}')을 찾을 수 없습니다. 터미널이 열려 있는지 확인하거나 다른 에이전트로 핸드오프하세요.", null);
    }

    public async Task<TeamOfficeActionResult> JumpToDelegationSessionAsync(string delegationId, string sessionId)
    {
        if (_isTeamOfficeDemoMode)
        {
            var demoMsg = $"데모 모드: 실제 연동 시 '{sessionId}' 터미널 탭으로 즉시 포커스가 이동합니다.";
            _dispatcher.Invoke(() => StatusMessage = demoMsg);
            return new TeamOfficeActionResult(true, delegationId, "jumpToSession", demoMsg, sessionId);
        }

        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return new TeamOfficeActionResult(false, delegationId, "jumpToSession", "연결된 터미널 세션 ID가 없습니다.");
        }

        var trimmed = sessionId.Trim();
        var found = OnUiThread(() => Workspace.FindTerminalOrPaneByKey(trimmed));
        if (found is { RootTab: var root, Pane: var pane })
        {
            _dispatcher.Invoke(() =>
            {
                if (!string.IsNullOrWhiteSpace(root.ProjectId))
                {
                    Sidebar.SelectedBotId = null;
                    Sidebar.SelectedProjectId = root.ProjectId;
                    Sidebar.SelectedWorktreeId = root.AreaWorktreeId;
                    Workspace.SwitchProjectScope(root.ProjectId, root.AreaWorktreeId);
                }

                Workspace.FocusTerminal(root);
                pane.NotifyPaneFocused();
                pane.RequestTerminalFocus();
                StatusMessage = $"터미널 탭으로 이동: {pane.PaneHeaderText}";
            });

            return new TeamOfficeActionResult(true, delegationId, "jumpToSession",
                $"터미널 탭으로 이동했습니다: {pane.PaneHeaderText}", pane.TabKey);
        }

        if (Workspace.UsesTerminalDaemon)
        {
            var pipeName = Workspace.TerminalDaemonPipeName ?? PylonTerminalDaemonProtocol.DefaultPipeName;
            var sessions = await PylonTerminalDaemonClient.ListSessionsAsync(pipeName: pipeName, timeoutMs: 800).ConfigureAwait(false);
            var resolved = DaemonSessionResolver.Resolve(sessions, trimmed);
            if (resolved.Session is { IsRunning: true } live)
            {
                _dispatcher.Invoke(() => AttachDetachedDaemonSession(live));
                return new TeamOfficeActionResult(true, delegationId, "jumpToSession",
                    $"실행 중인 데몬 세션에 연결했습니다: {live.DisplayName ?? live.SessionKey}", live.SessionKey);
            }
        }

        var notFoundMsg = $"열려 있는 터미널 탭을 찾을 수 없습니다: {trimmed}";
        _dispatcher.Invoke(() => StatusMessage = notFoundMsg);
        return new TeamOfficeActionResult(false, delegationId, "jumpToSession", notFoundMsg);
    }

    private TeamOfficeActionResult HandleDemoTeamOfficeDecision(TeamOfficeDecisionRequest request)
    {
        var board = _demoDelegationBoard ??= DelegationSampleSeed.CreateSampleBoard();
        var list = board.Delegations.ToList();
        var idx = list.FindIndex(d => string.Equals(d.DelegationId, request.DelegationId, StringComparison.OrdinalIgnoreCase));
        if (idx < 0)
        {
            return new TeamOfficeActionResult(false, request.DelegationId, "demo", "데모 항목을 찾을 수 없습니다.");
        }

        var item = list[idx];
        var now = DateTimeOffset.UtcNow;
        var actionWire = DelegationActionTypeJsonConverter.ToWireValue(request.ActionType);
        string msg;
        string? newSessionId = item.SessionId;

        if (request.ActionType == DelegationActionType.Complete)
        {
            list[idx] = item with
            {
                Status = DelegationStatus.Done,
                Progress = 100,
                CompletionLabel = $"{item.Title} 완료",
                SpeechBubble = $"{item.Title} 완료",
                UpdatedAt = now
            };
            msg = $"[데모] 완료 처리되었습니다: {item.Title}";
        }
        else if (request.ActionType == DelegationActionType.Handoff)
        {
            if (item.Status == DelegationStatus.Done)
            {
                return new TeamOfficeActionResult(false, item.DelegationId, "handoff",
                    "이미 완료된 위임 항목은 다시 핸드오프할 수 없습니다.");
            }

            var target = DelegationAgentNames.NormalizeWireKey(request.TargetAgent ?? item.SafeNextTargets.FirstOrDefault() ?? "antigravity");
            var display = DelegationAgentNames.ToDisplayName(target);
            var uniqueSuffix = Guid.NewGuid().ToString("N")[..6];
            newSessionId = $"demo-{target}-{now:HHmmss}-{uniqueSuffix}";
            list[idx] = item with
            {
                Status = DelegationStatus.Done,
                Progress = 100,
                CompletionLabel = $"{display}로 핸드오프",
                SpeechBubble = $"{display}로 인계 완료",
                UpdatedAt = now
            };
            list.Insert(0, new DelegationItem(
                DelegationId: CreateUniqueHandoffChildId(item.DelegationId, now),
                Title: $"{item.Title} · 후속",
                Repo: item.Repo,
                AgentType: target,
                SessionId: newSessionId,
                Status: DelegationStatus.Running,
                Progress: 14,
                SpeechBubble: string.IsNullOrWhiteSpace(request.Prompt) ? "핸드오프 컨텍스트 확인 중..." : BuildShortSpeechBubble(request.Prompt),
                ReportSummary: $"{display} 새 세션에서 후속 작업을 시작했습니다.",
                Findings: item.SafeFindings.ToList(),
                NextTargets: DelegationAgentNames.DefaultNextTargets(target).ToList(),
                CreatedAt: now,
                UpdatedAt: now));
            msg = $"[데모] {display} 새 세션으로 요약 컨텍스트를 핸드오프했습니다.";
        }
        else
        {
            if (request.ActionType == DelegationActionType.ReuseSession &&
                item.Status != DelegationStatus.WaitingDecision)
            {
                return new TeamOfficeActionResult(false, item.DelegationId, actionWire,
                    "결재 대기 중인 항목만 기존 세션에 이어 지시할 수 있습니다.");
            }

            var bubble = request.ActionType == DelegationActionType.Custom && !string.IsNullOrWhiteSpace(request.Prompt)
                ? BuildShortSpeechBubble($"지시 반영 중: {request.Prompt}")
                : "수정 시작합니다...";
            list[idx] = item with
            {
                Status = DelegationStatus.Running,
                Progress = 15,
                SpeechBubble = bubble,
                ReportSummary = request.Prompt ?? item.RecommendedAction?.Prompt ?? "후속 작업을 진행 중입니다.",
                UpdatedAt = now
            };
            msg = $"[데모] {DelegationAgentNames.ToDisplayName(item.AgentType)} 기존 세션({item.SessionId})에 지시를 전달했습니다.";
        }

        _demoDelegationBoard = board with { UpdatedAt = now, Delegations = list };
        _dispatcher.Invoke(() =>
        {
            Workspace.RefreshOpenTeamOffice(_demoDelegationBoard, isDemoMode: true);
            StatusMessage = msg;
        });
        return new TeamOfficeActionResult(true, request.DelegationId, actionWire, msg, newSessionId);
    }

    private void SaveAndPushDelegation(DelegationItem updated)
    {
        _delegationBoard = EnrichBoardWithAssistantName(DelegationStore.Upsert(updated));
        _dispatcher.Invoke(() =>
        {
            UpdateWaitingDelegationCount(_delegationBoard);
            Workspace.RefreshOpenTeamOffice(_delegationBoard, isDemoMode: false);
        });
    }

    private string? ResolveDelegationWorkingDirectory(DelegationItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.WorkingDirectory) && Directory.Exists(item.WorkingDirectory))
        {
            return WorkspacePath.Normalize(item.WorkingDirectory);
        }

        var origin = OnUiThread(() => Workspace.FindTerminalOrPaneByKey(item.SessionId));
        if (origin is { Pane: var pane } && !string.IsNullOrWhiteSpace(pane.WorkingDirectory) && Directory.Exists(pane.WorkingDirectory))
        {
            return WorkspacePath.Normalize(pane.WorkingDirectory);
        }

        var project = ResolveProjectForDirectory(null, item.Repo);
        if (project is not null && project.IsRealPath && Directory.Exists(project.RootPath))
        {
            return WorkspacePath.Normalize(project.RootPath);
        }

        return null;
    }

    private ProjectModel? ResolveProjectForDirectory(string? directory, string? repoName)
    {
        var projects = _workspaceState.GetAllProjects();
        if (!string.IsNullOrWhiteSpace(directory))
        {
            var byPath = projects.FirstOrDefault(p => p.IsRealPath && WorkspacePath.IsSameOrUnder(directory, p.RootPath));
            if (byPath is not null)
            {
                return byPath;
            }
        }

        if (!string.IsNullOrWhiteSpace(repoName))
        {
            var trimmed = repoName.Trim();
            var byName = projects.FirstOrDefault(p =>
                string.Equals(p.Name, trimmed, StringComparison.OrdinalIgnoreCase) ||
                (p.IsRealPath && string.Equals(Path.GetFileName(p.RootPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)), trimmed, StringComparison.OrdinalIgnoreCase)));
            if (byName is not null)
            {
                return byName;
            }
        }

        return null;
    }

    private static string CreateUniqueHandoffChildId(string sourceDelegationId, DateTimeOffset now)
    {
        var suffix = Guid.NewGuid().ToString("N")[..6];
        return $"{sourceDelegationId}_ho_{now:HHmmss}_{suffix}";
    }

    private static string BuildShortSpeechBubble(string raw)
    {
        var singleLine = raw.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return singleLine.Length > 34 ? singleLine[..33].TrimEnd() + "…" : singleLine;
    }
}
