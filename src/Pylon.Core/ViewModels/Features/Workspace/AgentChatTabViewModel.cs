using System.Text;
using System.Text.Json.Nodes;
using Pylon.Core.Chat;
using Pylon.Core.Domain;
using Pylon.Core.Scratch;

namespace Pylon.Core.ViewModels.Features.Workspace;

/// <summary>
/// Claude 대화. 화면은 WebView(Assets/chat/index.html)가 그리고, 이 뷰모델은 대화(세션 프로세스)와
/// 화면 이벤트 로그를 소유한다. 웹뷰가 다시 만들어져도 로그를 되감아 보내 대화를 복원하고,
/// 폴더별로 디스크에 저장해 앱을 다시 켜도 같은 대화를 이어간다.
/// 화면에서는 DocumentWorkspace 카드 안에 담겨 열린다.
/// </summary>
public sealed class AgentChatTabViewModel : WorkspaceTabViewModel
{
    private const int MaxLogEvents = 4000;
    private const int TrimToLogEvents = 3000;
    private static readonly TimeSpan SaveDelay = TimeSpan.FromMilliseconds(500);

    private static long s_activityCounter;

    private readonly object _gate = new();
    private readonly ClaudeChatStore _store;
    private readonly List<Action<string>> _sinks = new();
    private List<JsonObject> _log;
    private readonly ClaudeUsageTracker _usage = new();
    private ChatRunStateTranslator _runTranslator;
    private IAgentChatSession? _session;
    private IAgentChatSession? _activeGuestSession;
    private string? _activeGuestId;
    private Action? _cancelActiveGuest;
    private readonly List<ChatGuestExchange> _pendingGuestExchanges = new();
    private readonly Queue<QueuedUserMessage> _queuedMessages = new();
    private CleanupNoteReplyContext? _pendingCleanupReply;
    private string? _sessionId;
    private string? _permissionMode;
    private string? _model;
    private bool _turnRunning;
    private bool _guestRunning;
    private int _saveScheduled;
    private long _lastActiveOrder;
    private DateTimeOffset _lastActiveUtc;

    /// <summary>
    /// Tests set this so a send is recorded in the log without starting the Claude process.
    /// </summary>
    public Action<string>? OutgoingMessageHook { get; set; }

    /// <summary>Tests set this to inject a fake <see cref="IAgentChatSession"/>.</summary>
    public Func<AgentType, string, IAgentChatSession>? SessionFactory { get; set; }

    public string WorkingDirectory { get; }

    /// <summary>Null for the folder's main chat. Split panes keep their own saved conversation.</summary>
    public string? ConversationId { get; }

    /// <summary>이 대화를 하는 에이전트 (claude / agy / grok).</summary>
    public AgentType Agent { get; private set; }

    public string AgentKey => AgentChatAgents.Key(Agent);

    public string AgentLabel => AgentChatAgents.Label(Agent);

    /// <summary>이전 대화 목록과 불러오기는 claude 만 지원한다 (세션 파일이 폴더별로 남는다).</summary>
    public bool SupportsSessionHistory => Agent == AgentType.Claude;

    public override AgentType? TabAgentType => Agent;

    public long LastActiveOrder => Volatile.Read(ref _lastActiveOrder);

    public DateTimeOffset LastActiveUtc
    {
        get { lock (_gate) { return _lastActiveUtc; } }
    }

    public void MarkActive()
    {
        var order = Interlocked.Increment(ref s_activityCounter);
        Volatile.Write(ref _lastActiveOrder, order);
        lock (_gate)
        {
            _lastActiveUtc = DateTimeOffset.UtcNow;
        }
    }

    public bool HasConversationEvents
    {
        get
        {
            lock (_gate)
            {
                return _log.Any(e => e["type"]?.GetValue<string>() is "userMessage" or "textDelta" or "assistantText" or "guestDelta");
            }
        }
    }

    public AgentChatTabViewModel(
        string tabKey,
        string title,
        string workingDirectory,
        ClaudeChatStore? store = null,
        string? conversationId = null,
        AgentType agent = AgentType.Claude)
        : base(tabKey, WorkspaceTabKind.AgentChat, title, workingDirectory)
    {
        WorkingDirectory = workingDirectory;
        ConversationId = string.IsNullOrWhiteSpace(conversationId) ? null : conversationId.Trim();
        _store = store ?? ClaudeChatStore.Default;

        Agent = AgentChatAgents.Normalize(agent);
        var saved = _store.Load(workingDirectory, ConversationId, AgentKey);
        _log = saved.Events;
        _sessionId = saved.SessionId;
        _permissionMode = ClaudeChatSession.IsValidPermissionMode(saved.PermissionMode) ? saved.PermissionMode : null;
        _model = string.IsNullOrWhiteSpace(saved.Model) ? null : saved.Model;
        _runTranslator = new ChatRunStateTranslator(Agent, tabKey, _sessionId);
        MarkActive();
        RebuildUsage();
        RebuildPendingGuestExchanges();
    }

    /// <summary>이 대화에서 쓴 비용 집계가 바뀌었다. 백그라운드 스레드에서 올 수 있다.</summary>
    public event EventHandler? UsageChanged;

    /// <summary>대화 스트림에서 사이드바·입력 대기 큐에 반영할 실행 상태 변화가 생겼다. 백그라운드 스레드에서 올 수 있다.</summary>
    public event EventHandler<AgentHookFacts>? RunEvent;

    public ClaudeUsageSnapshot Usage
    {
        get { lock (_gate) { return _usage.Snapshot(); } }
    }

    public static string KeyFor(string normalizedWorkingDirectory) => $"agentchat:{normalizedWorkingDirectory}";

    public static string SplitKeyFor(string normalizedWorkingDirectory, string conversationId) =>
        $"agentchat:{normalizedWorkingDirectory}:{conversationId}";

    public static string CardKeyFor(string normalizedWorkingDirectory) => $"chat-card:{normalizedWorkingDirectory}";

    /// <summary>null = 사용자의 Claude 설정을 따른다.</summary>
    public string? PermissionMode
    {
        get { lock (_gate) { return _permissionMode; } }
    }

    /// <summary>선택한 모델 (null = Claude 기본 모델).</summary>
    public string? Model
    {
        get { lock (_gate) { return _model; } }
    }

    /// <summary>응답을 기다리는 중인지. 웹뷰가 다시 붙을 때 진행 표시를 맞추는 데 쓴다.</summary>
    public bool IsTurnRunning
    {
        get { lock (_gate) { return _turnRunning || _guestRunning; } }
    }

    public bool IsGuestRunning
    {
        get { lock (_gate) { return _guestRunning; } }
    }

    public CleanupNoteReplyContext? PendingCleanupReply
    {
        get { lock (_gate) { return _pendingCleanupReply; } }
    }

    /// <summary>
    /// Attaches a daily-memory cleanup note context to this chat composer without sending any prompt automatically.
    /// When the user explicitly submits their next reply, the note context is included and then cleared.
    /// </summary>
    public void SetPendingCleanupReply(CleanupNoteReplyContext? context)
    {
        var normalized = context is { Notes.Count: > 0 } ? context : null;
        Action<string>[] sinks;
        string payload;
        lock (_gate)
        {
            _pendingCleanupReply = normalized;
            sinks = _sinks.ToArray();
            payload = BuildCleanupReplyContextEvent(normalized).ToJsonString();
        }

        foreach (var sink in sinks)
        {
            sink(payload);
        }
    }

    public void ClearPendingCleanupReply() => SetPendingCleanupReply(null);

    /// <summary>
    /// Reconciles any attached cleanup-note reply context against the notes currently remaining on disk,
    /// removing notes dismissed from the inspector and clearing the banner if none remain.
    /// </summary>
    public void SyncPendingCleanupReply(IReadOnlyList<CleanupNoteItem> remainingNotes)
    {
        Action<string>[] sinks;
        string payload;
        lock (_gate)
        {
            if (_pendingCleanupReply is null)
            {
                return;
            }

            var remainingIds = new HashSet<string>(
                remainingNotes.Select(n => n.Id),
                StringComparer.OrdinalIgnoreCase);
            var filtered = _pendingCleanupReply.Notes
                .Where(n => remainingIds.Contains(n.Id))
                .ToList();
            if (filtered.Count == _pendingCleanupReply.Notes.Count)
            {
                return;
            }

            _pendingCleanupReply = filtered.Count > 0
                ? _pendingCleanupReply with { Notes = filtered }
                : null;
            sinks = _sinks.ToArray();
            payload = BuildCleanupReplyContextEvent(_pendingCleanupReply).ToJsonString();
        }

        foreach (var sink in sinks)
        {
            sink(payload);
        }
    }

    private sealed record QueuedUserMessage(
        string Id,
        string ShownText,
        string PromptText,
        CleanupNoteReplyContext? CleanupReply = null);

    public void SendUserMessage(string text) => SendUserMessage(text, displayText: null);

    public void SendUserMessage(string text, string? displayText)
    {
        var trimmed = text?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return;
        }

        MarkActive();
        var shown = string.IsNullOrWhiteSpace(displayText) ? trimmed : displayText.Trim();
        QueuedUserMessage? enqueued = null;
        Action<string>[]? queueSinks = null;
        string? clearCleanupJson = null;
        string? outgoing = null;
        lock (_gate)
        {
            var promptToSend = trimmed;
            CleanupNoteReplyContext? consumedCleanupReply = null;
            if (_pendingCleanupReply is { Notes.Count: > 0 } cleanupReply)
            {
                promptToSend = DailyMemoryCleanupNotes.BuildReplyContextPrompt(cleanupReply.Notes, trimmed);
                consumedCleanupReply = cleanupReply;
                _pendingCleanupReply = null;
                clearCleanupJson = BuildCleanupReplyContextEvent(null).ToJsonString();
                queueSinks = _sinks.ToArray();
            }

            if (_turnRunning)
            {
                // 진행 중인 턴이 끝나기 전에 CLI로 바로 흘려보내면 Claude가 현재 턴에 흡수해 순서가 뒤집힌다.
                // 턴이 끝날 때까지 뷰모델 대기열에 보관해 두었다가 차례로 한 건씩 보낸다.
                enqueued = new QueuedUserMessage(Guid.NewGuid().ToString("N")[..8], shown, promptToSend, consumedCleanupReply);
                _queuedMessages.Enqueue(enqueued);
                queueSinks ??= _sinks.ToArray();
            }
            else
            {
                _turnRunning = true;
                outgoing = PrepareOutgoingPromptLocked(promptToSend);
            }
        }

        if (clearCleanupJson is not null && queueSinks is not null)
        {
            foreach (var sink in queueSinks)
            {
                sink(clearCleanupJson);
            }
        }

        if (enqueued is not null)
        {
            var queueJson = BuildQueueAddEvent(enqueued).ToJsonString();
            foreach (var sink in queueSinks!)
            {
                sink(queueJson);
            }

            return;
        }

        DispatchTurn(shown, outgoing!);
    }

    private bool ClearQueueLocked(out string? restoredCleanupJson)
    {
        restoredCleanupJson = null;
        if (_queuedMessages.Count == 0)
        {
            return false;
        }

        if (_pendingCleanupReply is null)
        {
            foreach (var queued in _queuedMessages)
            {
                if (queued.CleanupReply is { Notes.Count: > 0 } reply)
                {
                    _pendingCleanupReply = reply;
                    restoredCleanupJson = BuildCleanupReplyContextEvent(reply).ToJsonString();
                    break;
                }
            }
        }

        _queuedMessages.Clear();
        return true;
    }

    private static JsonObject BuildCleanupReplyContextEvent(CleanupNoteReplyContext? context)
    {
        var evt = new JsonObject
        {
            ["type"] = "cleanupReplyContext",
            ["active"] = context is { Notes.Count: > 0 }
        };
        if (context is { Notes.Count: > 0 })
        {
            var items = new JsonArray();
            foreach (var note in context.Notes)
            {
                items.Add(new JsonObject
                {
                    ["id"] = note.Id,
                    ["tag"] = note.TagLabel,
                    ["isQuestion"] = note.IsQuestion,
                    ["text"] = note.Text
                });
            }

            evt["items"] = items;
        }

        return evt;
    }

    private string PrepareOutgoingPromptLocked(string promptText)
    {
        if (_pendingGuestExchanges.Count > 0)
        {
            var bridged = ChatMentionPromptBuilder.PrependGuestBridge(promptText, _pendingGuestExchanges);
            _pendingGuestExchanges.Clear();
            return bridged;
        }

        return promptText;
    }

    private void DispatchTurn(string shown, string outgoing)
    {
        Publish(new JsonObject { ["type"] = "userMessage", ["text"] = shown });
        Publish(new JsonObject { ["type"] = "busy", ["value"] = true, ["label"] = "응답 대기 중…" });
        if (OutgoingMessageHook is { } hook)
        {
            hook(outgoing);
            lock (_gate)
            {
                _turnRunning = false;
                _runTranslator.OnSessionEnded(DateTimeOffset.UtcNow);
            }

            Publish(new JsonObject { ["type"] = "busy", ["value"] = false });
            return;
        }

        GetOrCreateSession().SendUserMessage(outgoing);
    }

    private static JsonObject BuildQueueAddEvent(QueuedUserMessage item) => new()
    {
        ["type"] = "queueAdd",
        ["id"] = item.Id,
        ["text"] = item.ShownText
    };

    private static JsonObject BuildQueueRemoveEvent(string id) => new()
    {
        ["type"] = "queueRemove",
        ["id"] = id
    };

    /// <summary>
    /// 이 Chat의 에이전트를 바꾼다. 기존 대화가 있으면 핸드오프 파일을 쓰고 화면을 비운 뒤 새 에이전트로 자동 전달한다.
    /// </summary>
    public (bool Ok, string Message, string? HandoffPath) SwitchAgent(AgentType targetAgent, string? handoffsDirectory = null)
    {
        var normalized = AgentChatAgents.Normalize(targetAgent);
        if (normalized == Agent)
        {
            return (false, "이미 같은 에이전트입니다.", null);
        }

        lock (_gate)
        {
            if (_turnRunning || _guestRunning)
            {
                return (false, "응답이 끝난 뒤에 에이전트를 전환하세요.", null);
            }
        }

        var previousAgentKey = AgentKey;
        var previousLabel = AgentLabel;
        var previousTitle = Title;
        var hasConversation = HasConversationEvents;
        string? handoffPath = null;

        if (hasConversation)
        {
            try
            {
                handoffPath = ClaudeChatHandoff.Write(
                    string.IsNullOrWhiteSpace(handoffsDirectory) ? _store.HandoffsDirectory : handoffsDirectory,
                    ExportTranscript(),
                    previousTitle,
                    WorkingDirectory,
                    ConversationId);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return (false, $"핸드오프 파일을 쓰지 못했습니다: {ex.Message}", null);
            }
        }

        _session?.Dispose();
        _session = null;

        AgentHookFacts? endedFacts;
        var newEvents = new List<JsonObject>();
        Action<string>[] sinks;
        lock (_gate)
        {
            endedFacts = _runTranslator.OnSessionEnded(DateTimeOffset.UtcNow);
            Agent = normalized;
            _sessionId = null;
            _model = null;
            if (Agent is not (AgentType.Claude or AgentType.Agy) && string.Equals(_permissionMode, "default", StringComparison.OrdinalIgnoreCase))
            {
                _permissionMode = null;
            }

            _turnRunning = false;
            _guestRunning = false;
            _queuedMessages.Clear();
            _pendingGuestExchanges.Clear();
            _pendingCleanupReply = null;
            _runTranslator = new ChatRunStateTranslator(Agent, TabKey, null);

            if (!string.IsNullOrWhiteSpace(handoffPath))
            {
                newEvents.Add(new JsonObject
                {
                    ["type"] = "handoffBanner",
                    ["fromAgent"] = previousAgentKey,
                    ["fromLabel"] = previousLabel,
                    ["toAgent"] = AgentKey,
                    ["toLabel"] = AgentLabel,
                    ["path"] = handoffPath
                });
            }

            _log = newEvents;
            RebuildUsage();
            sinks = _sinks.ToArray();
        }

        MarkActive();
        Title = ReplaceAgentInTitle(previousTitle, previousLabel, AgentLabel);
        OnPropertyChanged(nameof(Agent));
        OnPropertyChanged(nameof(AgentKey));
        OnPropertyChanged(nameof(AgentLabel));
        OnPropertyChanged(nameof(SupportsSessionHistory));
        OnPropertyChanged(nameof(TabAgentType));

        if (endedFacts is not null)
        {
            RunEvent?.Invoke(this, endedFacts);
        }

        UsageChanged?.Invoke(this, EventArgs.Empty);

        var switchedPayload = new JsonObject
        {
            ["type"] = "agentSwitched",
            ["agent"] = AgentKey,
            ["agentLabel"] = AgentLabel,
            ["supportsHistory"] = SupportsSessionHistory,
            ["mode"] = _permissionMode,
            ["model"] = _model ?? "default",
            ["title"] = Title
        }.ToJsonString();

        var replayJsons = newEvents.Select(e => e.ToJsonString()).ToList();
        foreach (var sink in sinks)
        {
            sink("""{"type":"reset"}""");
            sink(switchedPayload);
            foreach (var json in replayJsons)
            {
                sink(json);
            }

            sink("""{"type":"busy","value":false}""");
        }

        SaveNow();

        if (!string.IsNullOrWhiteSpace(handoffPath))
        {
            StartHandoffPromptTurn(ClaudeChatHandoff.PointerPrompt(handoffPath));
            return (true, $"{previousLabel} → {AgentLabel} 핸드오프 전환", handoffPath);
        }

        return (true, $"{AgentLabel} 에이전트로 전환했습니다.", null);
    }

    private void StartHandoffPromptTurn(string pointerPrompt)
    {
        lock (_gate)
        {
            _turnRunning = true;
        }

        Publish(new JsonObject { ["type"] = "busy", ["value"] = true, ["label"] = $"{AgentLabel} 핸드오프 이어받는 중…" });
        if (OutgoingMessageHook is { } hook)
        {
            hook(pointerPrompt);
            lock (_gate)
            {
                _turnRunning = false;
                _runTranslator.OnSessionEnded(DateTimeOffset.UtcNow);
            }

            Publish(new JsonObject { ["type"] = "busy", ["value"] = false });
            return;
        }

        GetOrCreateSession().SendUserMessage(pointerPrompt);
    }

    /// <summary>
    /// 현재 대화창 안에 읽기 전용 1턴 게스트 호출을 실행하고 결과를 로그에 영속화한다.
    /// </summary>
    public ChatMentionDispatchResult RunInlineGuestCall(ChatGuestRequest request)
    {
        lock (_gate)
        {
            if (_turnRunning || _guestRunning)
            {
                return new ChatMentionDispatchResult(false, "현재 응답이 끝난 뒤에 @게스트를 호출해 주세요.");
            }

            _guestRunning = true;
        }

        MarkActive();
        var guestId = "guest-" + Guid.NewGuid().ToString("N")[..8];
        var guestAgentKey = AgentChatAgents.Key(request.Agent);
        var guestAgentLabel = AgentChatAgents.Label(request.Agent);

        Publish(new JsonObject { ["type"] = "userMessage", ["text"] = request.DisplayText });
        Publish(new JsonObject
        {
            ["type"] = "guestStart",
            ["id"] = guestId,
            ["kind"] = request.Kind,
            ["label"] = request.Label,
            ["agent"] = guestAgentKey,
            ["agentLabel"] = guestAgentLabel,
            ["targetPath"] = request.ScratchFolderPath
        });
        Publish(new JsonObject { ["type"] = "busy", ["value"] = true, ["label"] = $"@{request.Label} 응답 중…" });

        var guestSession = (SessionFactory ?? AgentChatAgents.Create)(request.Agent, request.WorkingDirectory);
        guestSession.Restore(sessionId: null, permissionMode: "plan", model: null);

        var answer = new StringBuilder();
        var streamedAnyDelta = false;
        var startedAt = DateTimeOffset.UtcNow;
        var finished = 0;

        void FinishGuest(bool isError, string? errorText)
        {
            if (Interlocked.Exchange(ref finished, 1) != 0)
            {
                return;
            }

            var durationMs = (long)(DateTimeOffset.UtcNow - startedAt).TotalMilliseconds;
            var answerText = answer.ToString().Trim();

            lock (_gate)
            {
                _guestRunning = false;
                if (ReferenceEquals(_activeGuestSession, guestSession))
                {
                    _activeGuestSession = null;
                    _activeGuestId = null;
                    _cancelActiveGuest = null;
                }

                if (!string.IsNullOrWhiteSpace(answerText))
                {
                    _pendingGuestExchanges.Add(new ChatGuestExchange(guestId, request.Label, request.DisplayText, answerText));
                }
            }

            var endEvt = new JsonObject
            {
                ["type"] = "guestEnd",
                ["id"] = guestId,
                ["isError"] = isError,
                ["durationMs"] = durationMs
            };
            if (!string.IsNullOrWhiteSpace(errorText))
            {
                endEvt["errorText"] = errorText;
            }

            Publish(endEvt);
            Publish(new JsonObject { ["type"] = "busy", ["value"] = false });
            SaveSoon();

            _ = Task.Run(() =>
            {
                try { guestSession.Dispose(); } catch { /* best-effort cleanup */ }
            });
        }

        lock (_gate)
        {
            _activeGuestSession = guestSession;
            _activeGuestId = guestId;
            _cancelActiveGuest = () =>
            {
                try { guestSession.Interrupt(); } catch { /* ignore */ }
                FinishGuest(isError: false, errorText: "게스트 호출을 중지했습니다.");
            };
        }

        guestSession.UiEvent += evt =>
        {
            if (Volatile.Read(ref finished) != 0)
            {
                return;
            }

            var type = evt["type"]?.GetValue<string>();
            switch (type)
            {
                case "textDelta":
                    var delta = evt["text"]?.GetValue<string>() ?? string.Empty;
                    if (delta.Length > 0)
                    {
                        streamedAnyDelta = true;
                        answer.Append(delta);
                        Publish(new JsonObject { ["type"] = "guestDelta", ["id"] = guestId, ["text"] = delta });
                    }

                    break;

                case "assistantText":
                    var fullText = evt["text"]?.GetValue<string>() ?? string.Empty;
                    if (!streamedAnyDelta && fullText.Length > 0)
                    {
                        answer.Append(fullText);
                        Publish(new JsonObject { ["type"] = "guestDelta", ["id"] = guestId, ["text"] = fullText });
                    }

                    break;

                case "permission":
                    var reqId = evt["requestId"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(reqId))
                    {
                        guestSession.RespondPermission(
                            reqId,
                            allow: false,
                            remember: false,
                            denyMessage: "읽기 전용 게스트 호출입니다. 파일 수정이나 명령 실행 없이 텍스트로 분석과 조언만 답하세요.");
                    }

                    break;

                case "toolInput":
                    Publish(new JsonObject
                    {
                        ["type"] = "guestTool",
                        ["id"] = guestId,
                        ["toolId"] = evt["toolId"]?.GetValue<string>() ?? string.Empty,
                        ["name"] = evt["name"]?.GetValue<string>() ?? "도구",
                        ["done"] = false
                    });
                    break;

                case "toolResult":
                    Publish(new JsonObject
                    {
                        ["type"] = "guestTool",
                        ["id"] = guestId,
                        ["toolId"] = evt["toolId"]?.GetValue<string>() ?? string.Empty,
                        ["done"] = true,
                        ["isError"] = evt["isError"]?.GetValue<bool>() == true
                    });
                    break;

                case "turnEnd":
                    var turnError = evt["isError"]?.GetValue<bool>() == true;
                    var turnText = evt["text"]?.GetValue<string>();
                    if (!turnError && answer.Length == 0 && !string.IsNullOrWhiteSpace(turnText))
                    {
                        answer.Append(turnText);
                        Publish(new JsonObject { ["type"] = "guestDelta", ["id"] = guestId, ["text"] = turnText });
                    }

                    FinishGuest(turnError, turnError ? turnText : null);
                    break;

                case "error":
                    FinishGuest(true, evt["message"]?.GetValue<string>() ?? "게스트 호출에 실패했습니다.");
                    break;

                case "exited":
                    var code = evt["code"]?.GetValue<int>() ?? 0;
                    var stderr = evt["stderr"]?.GetValue<string>();
                    FinishGuest(code != 0 && answer.Length == 0, code != 0 && answer.Length == 0 ? (stderr ?? $"프로세스 종료 (코드 {code})") : null);
                    break;
            }
        };

        try
        {
            guestSession.SendUserMessage(request.PromptText);
        }
        catch (Exception ex)
        {
            FinishGuest(true, ex.Message);
        }

        return new ChatMentionDispatchResult(true, $"@{request.Label} 호출", request.Kind);
    }

    /// <summary>다른 작업공간 Chat으로 전달한 기록을 현재 대화 로그에 남긴다.</summary>
    public void RecordWorkspaceForward(string displayText, IReadOnlyList<ChatForwardedTarget> targets)
    {
        MarkActive();
        Publish(new JsonObject { ["type"] = "userMessage", ["text"] = displayText.Trim() });
        var targetArray = new JsonArray();
        foreach (var t in targets)
        {
            targetArray.Add(new JsonObject
            {
                ["tabKey"] = t.TabKey,
                ["title"] = t.Title,
                ["label"] = t.Label,
                ["agentLabel"] = t.AgentLabel,
                ["path"] = t.Path
            });
        }

        Publish(new JsonObject
        {
            ["type"] = "chatForwarded",
            ["targets"] = targetArray
        });
        SaveSoon();
    }

    private static string ReplaceAgentInTitle(string title, string oldAgentLabel, string newAgentLabel)
    {
        var suffix = $" · {oldAgentLabel}";
        if (title.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            return title[..^suffix.Length] + $" · {newAgentLabel}";
        }

        return $"{title} · {newAgentLabel}";
    }

    public IReadOnlyList<JsonObject> SnapshotLog()
    {
        lock (_gate)
        {
            return _log.Select(e => (JsonObject)e.DeepClone()).ToList();
        }
    }

    public string ExportTranscript() =>
        ClaudeChatTranscript.ExportMarkdown(SnapshotLog(), Title, WorkingDirectory);

    public string? LastAssistantText() => ClaudeChatTranscript.LastAssistantText(SnapshotLog());

    public string? LastUserText() => ClaudeChatTranscript.LastUserText(SnapshotLog());

    public void RespondPermission(string requestId, bool allow, bool remember)
    {
        _session?.RespondPermission(requestId, allow, remember);
        var decided = new JsonObject
        {
            ["type"] = "permissionDecided",
            ["requestId"] = requestId,
            ["allow"] = allow,
            ["remember"] = remember
        };
        var json = decided.ToJsonString();
        AgentHookFacts? facts;
        Action<string>[] sinks;
        lock (_gate)
        {
            facts = _runTranslator.OnPermissionResponded(requestId, DateTimeOffset.UtcNow);
            AppendToLog(decided);
            sinks = _sinks.ToArray();
        }

        foreach (var sink in sinks)
        {
            sink(json);
        }

        if (facts is not null)
        {
            RunEvent?.Invoke(this, facts);
        }

        SaveSoon();
    }

    public void Interrupt()
    {
        Action? cancelGuest;
        bool clearedQueue;
        string? restoredCleanupJson;
        Action<string>[] sinks;
        lock (_gate)
        {
            cancelGuest = _guestRunning ? _cancelActiveGuest : null;
            clearedQueue = ClearQueueLocked(out restoredCleanupJson);
            sinks = clearedQueue ? _sinks.ToArray() : [];
        }

        if (clearedQueue)
        {
            foreach (var sink in sinks)
            {
                sink("""{"type":"queueClear"}""");
                if (restoredCleanupJson is not null)
                {
                    sink(restoredCleanupJson);
                }
            }
        }

        if (cancelGuest is not null)
        {
            cancelGuest();
            return;
        }

        _session?.Interrupt();
    }

    public void SetPermissionMode(string? mode)
    {
        if (!ClaudeChatSession.IsValidPermissionMode(mode))
        {
            return;
        }

        lock (_gate)
        {
            _permissionMode = mode;
        }

        _session?.SetPermissionMode(mode);
        SaveNow();
    }

    /// <summary>슬래시 메뉴에 쓸 명령/스킬/모델 목록을 가져와 화면에만 보낸다 (기록에는 남기지 않는다).</summary>
    public void RequestSlashCatalog() => RunTransient(session => session.LoadCatalogAsync());

    public void RequestMcpStatus() => RunTransient(session => session.LoadMcpStatusAsync());

    /// <summary>입력창 아래에 보일 모델 / effort 를 화면에 보낸다. claude 를 새로 띄우지는 않는다.</summary>
    public void RequestSessionInfo() => RunTransient(session => session.LoadSessionInfoAsync());

    /// <summary>MCP 서버를 재연결(reconnect)하거나 켜고 끈다(toggle). 끝나면 최신 서버 상태를 화면에 보낸다.</summary>
    public void McpAction(string action, string server, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(server))
        {
            return;
        }

        RunTransient(async session =>
        {
            if (action == "toggle")
            {
                await session.SetMcpEnabledAsync(server, enabled).ConfigureAwait(false);
            }
            else
            {
                await session.ReconnectMcpAsync(server).ConfigureAwait(false);
            }

            return await session.LoadMcpStatusAsync().ConfigureAwait(false);
        });
    }

    /// <summary>모델을 바꾼다. 실행 중이면 바로 적용하고, 아니면 다음 실행부터 적용한다. null/"default" 는 기본 모델.</summary>
    public void SetModel(string? model)
    {
        var value = string.IsNullOrWhiteSpace(model) || model == "default" ? null : model;
        lock (_gate)
        {
            _model = value;
        }

        SaveNow();
        RunTransient(async session =>
        {
            var resolved = await session.SetModelAsync(value).ConfigureAwait(false);
            return new JsonObject { ["type"] = "model", ["value"] = value ?? "default", ["resolved"] = resolved };
        });
    }

    /// <summary>
    /// 백그라운드에서 결과를 만들어 화면에만 보낸다. 실패하면 안내 문구를 보낸다.
    /// 기록에는 남기지 않으므로 진행 중인 턴의 상태(busy 등)에 영향을 주지 않는다.
    /// </summary>
    private void RunTransient(Func<IAgentChatSession, Task<JsonObject>> work)
    {
        var session = GetOrCreateSession();
        _ = Task.Run(async () =>
        {
            JsonObject result;
            try
            {
                result = await work(session).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or IOException)
            {
                result = new JsonObject { ["type"] = "notice", ["message"] = ex.Message };
            }

            Action<string>[] sinks;
            lock (_gate)
            {
                sinks = _sinks.ToArray();
            }

            var json = result.ToJsonString();
            foreach (var sink in sinks)
            {
                sink(json);
            }
        });
    }

    /// <summary>지금 대화를 비우고 새로 시작한다.</summary>
    public void NewConversation()
    {
        Action? cancelGuest;
        lock (_gate)
        {
            cancelGuest = _guestRunning ? _cancelActiveGuest : null;
            _queuedMessages.Clear();
            _pendingGuestExchanges.Clear();
            _pendingCleanupReply = null;
        }

        cancelGuest?.Invoke();
        _session?.StartNewConversation();
        AgentHookFacts? facts;
        lock (_gate)
        {
            _sessionId = null;
            _turnRunning = false;
            _guestRunning = false;
            _runTranslator.SetSessionId(null);
            facts = _runTranslator.OnSessionEnded(DateTimeOffset.UtcNow);
        }

        if (facts is not null)
        {
            RunEvent?.Invoke(this, facts);
        }

        ReplaceLog(new List<JsonObject>());
    }

    /// <summary>
    /// 이 폴더에서 가장 최근에 쓴 Claude 대화를 불러와 화면을 그린다. 터미널(TUI)에서 이어간 대화도 따라오도록
    /// 저장해 둔 화면 기록 대신 Claude 가 남긴 세션 파일을 기준으로 삼는다. 대화가 아직 없으면 그대로 둔다.
    /// </summary>
    public void FollowLatestSession()
    {
        if (SupportsSessionHistory && ClaudeSessionCatalog.List(WorkingDirectory, max: 1).FirstOrDefault() is { } latest)
        {
            LoadPreviousSession(latest.Id);
        }
    }

    public IReadOnlyList<ClaudeSessionInfo> ListPreviousSessions() =>
        SupportsSessionHistory ? ClaudeSessionCatalog.List(WorkingDirectory) : [];

    /// <summary>
    /// 이 폴더의 이전 대화를 불러온다. 다음 메시지부터 그 세션을 이어서 진행한다.
    /// claude 는 세션 파일에서 화면 기록을 되살리고, agy / grok 은 기록 없이 그 세션을 이어가기만 한다
    /// (이미 같은 세션을 저장해 두었으면 저장한 화면 기록을 그대로 둔다).
    /// </summary>
    public bool LoadPreviousSession(string sessionId)
    {
        if (!SupportsSessionHistory)
        {
            if (string.IsNullOrWhiteSpace(sessionId))
            {
                return false;
            }

            bool same;
            lock (_gate)
            {
                same = string.Equals(_sessionId, sessionId, StringComparison.OrdinalIgnoreCase);
            }

            if (!same)
            {
                _session?.ResumeFrom(sessionId);
                AgentHookFacts? endedFacts;
                lock (_gate)
                {
                    _sessionId = sessionId;
                    _turnRunning = false;
                    _queuedMessages.Clear();
                    _pendingCleanupReply = null;
                    _runTranslator.SetSessionId(sessionId);
                    endedFacts = _runTranslator.OnSessionEnded(DateTimeOffset.UtcNow);
                }

                if (endedFacts is not null)
                {
                    RunEvent?.Invoke(this, endedFacts);
                }

                ReplaceLog(new List<JsonObject>());
            }

            return true;
        }

        var path = ClaudeSessionCatalog.FindTranscript(WorkingDirectory, sessionId);
        if (path is null)
        {
            return false;
        }

        var events = ClaudeTranscriptReader.ReadEvents(path);
        _session?.ResumeFrom(sessionId);
        AgentHookFacts? facts;
        lock (_gate)
        {
            _sessionId = sessionId;
            _turnRunning = false;
            _queuedMessages.Clear();
            _pendingCleanupReply = null;
            _runTranslator.SetSessionId(sessionId);
            facts = _runTranslator.OnSessionEnded(DateTimeOffset.UtcNow);
        }

        if (facts is not null)
        {
            RunEvent?.Invoke(this, facts);
        }

        ReplaceLog(events);
        return true;
    }

    /// <summary>화면을 붙인다. 지금까지의 로그(JSON 문자열)를 돌려주고, 이후 이벤트는 <paramref name="sink"/>로 보낸다.</summary>
    public IReadOnlyList<string> AttachView(Action<string> sink)
    {
        MarkActive();
        lock (_gate)
        {
            _sinks.Add(sink);
            var replay = new List<string>(_log.Count + _queuedMessages.Count);
            foreach (var evt in _log)
            {
                replay.Add(evt.ToJsonString());
            }

            foreach (var queued in _queuedMessages)
            {
                replay.Add(BuildQueueAddEvent(queued).ToJsonString());
            }

            if (_pendingCleanupReply is { Notes.Count: > 0 } pendingReply)
            {
                replay.Add(BuildCleanupReplyContextEvent(pendingReply).ToJsonString());
            }

            return replay;
        }
    }

    public void DetachView(Action<string> sink)
    {
        lock (_gate)
        {
            _sinks.Remove(sink);
        }
    }

    public override void OnClosed()
    {
        _activeGuestSession?.Dispose();
        _activeGuestSession = null;
        _session?.Dispose();
        _session = null;
        AgentHookFacts? facts;
        lock (_gate)
        {
            _turnRunning = false;
            _guestRunning = false;
            _queuedMessages.Clear();
            facts = _runTranslator.OnSessionEnded(DateTimeOffset.UtcNow);
        }

        if (facts is not null)
        {
            RunEvent?.Invoke(this, facts);
        }

        SaveNow();
    }

    private IAgentChatSession GetOrCreateSession()
    {
        lock (_gate)
        {
            if (_session is null)
            {
                _session = (SessionFactory ?? AgentChatAgents.Create)(Agent, WorkingDirectory);
                _session.Restore(_sessionId, _permissionMode, _model);
                _session.UiEvent += Publish;
            }

            return _session;
        }
    }

    private void Publish(JsonObject evt)
    {
        var type = evt["type"]?.GetValue<string>();
        if (type == "turnEnd")
        {
            evt["at"] = DateTimeOffset.Now.ToString("o");   // 사용량 목록에 시각을 보이려고 기록에 남긴다
        }

        var json = evt.ToJsonString();
        Action<string>[] sinks;
        var usageChanged = false;
        var clearBusyOnProcessEnd = false;
        var clearQueueOnSink = false;
        string? restoredCleanupJson = null;
        QueuedUserMessage? nextQueued = null;
        string? nextOutgoing = null;
        AgentHookFacts? runFacts;
        lock (_gate)
        {
            if (type is "turnEnd" or "exited" or "processEnd")
            {
                _usage.Add(evt);
                usageChanged = type == "turnEnd";
            }

            var isTurnExitProcessEnd = type == "processEnd" &&
                string.Equals(evt["reason"]?.GetValue<string>(), "turnExit", StringComparison.Ordinal);

            if (type == "turnEnd")
            {
                var isError = evt["isError"]?.GetValue<bool>() == true;
                var isInterrupted = string.Equals(evt["subtype"]?.GetValue<string>(), "interrupted", StringComparison.OrdinalIgnoreCase);
                if (!isError && !isInterrupted && _queuedMessages.Count > 0)
                {
                    nextQueued = _queuedMessages.Dequeue();
                    nextOutgoing = PrepareOutgoingPromptLocked(nextQueued.PromptText);
                    _turnRunning = true;
                }
                else
                {
                    _turnRunning = false;
                    clearQueueOnSink = ClearQueueLocked(out restoredCleanupJson);
                }
            }
            else if (type is "exited" or "error")
            {
                _turnRunning = false;
                clearQueueOnSink = ClearQueueLocked(out restoredCleanupJson);
            }
            else if (type == "processEnd" && !isTurnExitProcessEnd)
            {
                clearBusyOnProcessEnd = _turnRunning;
                _turnRunning = false;
                clearQueueOnSink = ClearQueueLocked(out restoredCleanupJson);
            }
            else if (type == "session" && evt["sessionId"]?.GetValue<string>() is { Length: > 0 } sid)
            {
                _sessionId = sid;
            }

            runFacts = isTurnExitProcessEnd ? null : _runTranslator.TranslateEvent(evt, DateTimeOffset.UtcNow);
            if (nextQueued is not null)
            {
                // 바로 다음 대기 턴을 이어서 실행하므로 중간에 완료/검토 상태가 깜빡이지 않게 억제한다.
                runFacts = null;
            }

            AppendToLog(evt);
            sinks = _sinks.ToArray();
        }

        foreach (var sink in sinks)
        {
            sink(json);
            if (clearBusyOnProcessEnd)
            {
                sink("""{"type":"busy","value":false}""");
            }

            if (clearQueueOnSink)
            {
                sink("""{"type":"queueClear"}""");
                if (restoredCleanupJson is not null)
                {
                    sink(restoredCleanupJson);
                }
            }
        }

        if (runFacts is not null)
        {
            RunEvent?.Invoke(this, runFacts);
        }

        if (usageChanged)
        {
            UsageChanged?.Invoke(this, EventArgs.Empty);
        }

        if (type is "userMessage" or "turnEnd" or "exited" or "error" or "session" or "guestEnd" or "chatForwarded" or "handoffBanner")
        {
            SaveSoon();
        }

        if (nextQueued is not null)
        {
            var removeJson = BuildQueueRemoveEvent(nextQueued.Id).ToJsonString();
            Action<string>[] currentSinks;
            lock (_gate)
            {
                currentSinks = _sinks.ToArray();
            }

            foreach (var sink in currentSinks)
            {
                sink(removeJson);
            }

            DispatchTurn(nextQueued.ShownText, nextOutgoing!);
        }
    }

    /// <summary>로그를 통째로 바꾸고 붙어 있는 화면에 처음부터 다시 그리게 한다.</summary>
    private void ReplaceLog(List<JsonObject> events)
    {
        Action<string>[] sinks;
        List<string> jsons;
        string? pendingCleanupJson;
        lock (_gate)
        {
            _log = events;
            RebuildUsage();
            RebuildPendingGuestExchanges();
            sinks = _sinks.ToArray();
            jsons = _log.Select(e => e.ToJsonString()).ToList();
            pendingCleanupJson = _pendingCleanupReply is { Notes.Count: > 0 } pendingReply
                ? BuildCleanupReplyContextEvent(pendingReply).ToJsonString()
                : null;
        }

        UsageChanged?.Invoke(this, EventArgs.Empty);

        foreach (var sink in sinks)
        {
            sink("""{"type":"reset"}""");
            foreach (var json in jsons)
            {
                sink(json);
            }

            sink("""{"type":"busy","value":false}""");
            if (pendingCleanupJson is not null)
            {
                sink(pendingCleanupJson);
            }
        }

        SaveNow();
    }

    /// <summary>글자 조각은 같은 블록끼리 합쳐서 보관한다 (되감기 때 수천 개 이벤트를 다시 보내지 않도록). 호출자가 _gate 를 잡고 있어야 한다.</summary>
    private void AppendToLog(JsonObject evt)
    {
        var type = evt["type"]?.GetValue<string>();
        if (type is "textDelta" or "guestDelta" && _log.Count > 0 &&
            _log[^1]["type"]?.GetValue<string>() == type &&
            _log[^1]["id"]?.GetValue<string>() == evt["id"]?.GetValue<string>())
        {
            var merged = (_log[^1]["text"]?.GetValue<string>() ?? string.Empty) + (evt["text"]?.GetValue<string>() ?? string.Empty);
            _log[^1]["text"] = merged;
            return;
        }

        _log.Add((JsonObject)evt.DeepClone());
        if (_log.Count > MaxLogEvents)
        {
            _log.RemoveRange(0, _log.Count - TrimToLogEvents);
        }
    }

    /// <summary>마지막 메인 에이전트 턴 이후에 완료된 게스트 Q&amp;A를 복원해 다음 메인 턴에 맥락을 이어준다.</summary>
    private void RebuildPendingGuestExchanges()
    {
        _pendingGuestExchanges.Clear();
        var startIdx = 0;
        for (var i = _log.Count - 1; i >= 0; i--)
        {
            if (_log[i]["type"]?.GetValue<string>() == "turnEnd")
            {
                startIdx = i + 1;
                break;
            }
        }

        string lastUser = string.Empty;
        var activeLabels = new Dictionary<string, (string Label, string Question, StringBuilder Answer)>(StringComparer.Ordinal);
        for (var i = startIdx; i < _log.Count; i++)
        {
            var evt = _log[i];
            var type = evt["type"]?.GetValue<string>();
            switch (type)
            {
                case "userMessage":
                    lastUser = evt["text"]?.GetValue<string>() ?? string.Empty;
                    break;
                case "guestStart":
                    var id = evt["id"]?.GetValue<string>() ?? string.Empty;
                    var label = evt["label"]?.GetValue<string>() ?? "Guest";
                    activeLabels[id] = (label, lastUser, new StringBuilder());
                    break;
                case "guestDelta":
                    var dId = evt["id"]?.GetValue<string>() ?? string.Empty;
                    if (activeLabels.TryGetValue(dId, out var entry))
                    {
                        entry.Answer.Append(evt["text"]?.GetValue<string>() ?? string.Empty);
                    }

                    break;
                case "guestEnd":
                    var eId = evt["id"]?.GetValue<string>() ?? string.Empty;
                    if (activeLabels.Remove(eId, out var done))
                    {
                        var text = done.Answer.ToString().Trim();
                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            _pendingGuestExchanges.Add(new ChatGuestExchange(eId, done.Label, done.Question, text));
                        }
                    }

                    break;
            }
        }
    }

    /// <summary>기록 전체에서 사용량을 다시 계산한다. 이미 끝난 프로세스의 누적값을 이어받지 않도록 마지막에 기준을 비운다.</summary>
    private void RebuildUsage()
    {
        _usage.Reset();
        foreach (var evt in _log)
        {
            _usage.Add(evt);
        }

        _usage.ResetBaseline();
    }

    private void SaveSoon()
    {
        if (Interlocked.Exchange(ref _saveScheduled, 1) == 1)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(SaveDelay).ConfigureAwait(false);
            Interlocked.Exchange(ref _saveScheduled, 0);
            SaveNow();
        });
    }

    private void SaveNow()
    {
        ClaudeChatSnapshot snapshot;
        lock (_gate)
        {
            snapshot = new ClaudeChatSnapshot(
                _session?.SessionId ?? _sessionId,
                _permissionMode,
                _log.Select(e => (JsonObject)e.DeepClone()).ToList(),
                _model,
                AgentKey);
        }

        _store.Save(WorkingDirectory, snapshot, ConversationId);
    }
}
