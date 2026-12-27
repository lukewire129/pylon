using System.Diagnostics;
using System.Text.Json.Nodes;
using Pylon.Core.Domain;

namespace Pylon.Core.Chat;

/// <summary>
/// Chat 화면 이벤트 스트림을 터미널 훅과 같은 공통 입력(<see cref="AgentHookFacts"/>)으로 번역한다.
/// 사이드바 점과 입력 대기 큐는 <see cref="AgentRunRules"/> 한 입구만 보므로,
/// Claude · Antigravity · Grok 모두 같은 상태 규칙을 탄다.
/// </summary>
public sealed class ChatRunStateTranslator
{
    private static readonly string[] PylonHookEnvVars =
    [
        "PYLON_SESSION",
        "PYLON_WORKTREE_ID",
        "PYLON_PROJECT_ID",
        "PYLON_PIPE_NAME",
        "PYLON_API_URL",
        "PYLON_API_TOKEN",
        "PYLON_TERMINAL_KEY"
    ];

    /// <summary>
    /// Chat 자식 프로세스는 스트림으로 상태를 직접 보고하므로, 부모(예: Pylon 터미널 안에서 앱을 띄운 경우)의
    /// 훅 환경변수를 물려받아 터미널 훅과 상태가 섞이지 않도록 제거한다.
    /// </summary>
    public static void StripPylonHookEnvironment(ProcessStartInfo startInfo)
    {
        foreach (var name in PylonHookEnvVars)
        {
            startInfo.Environment.Remove(name);
        }
    }

    private readonly AgentType _agent;
    private readonly string _sourceKey;
    private readonly HashSet<string> _pendingPermissions = new(StringComparer.Ordinal);
    private bool _turnRunning;
    private string? _sessionId;

    public ChatRunStateTranslator(AgentType agent, string sourceKey, string? initialSessionId = null)
    {
        _agent = AgentChatAgents.Normalize(agent);
        _sourceKey = sourceKey;
        _sessionId = string.IsNullOrWhiteSpace(initialSessionId) ? null : initialSessionId.Trim();
    }

    public void SetSessionId(string? sessionId)
    {
        _sessionId = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId.Trim();
    }

    public AgentHookFacts? TranslateEvent(JsonObject evt, DateTimeOffset at)
    {
        var type = evt["type"]?.GetValue<string>();
        return type switch
        {
            "session" => OnSession(evt, at),
            "userMessage" => OnUserMessage(evt, at),
            "permission" => OnPermission(evt, at),
            "permissionCancel" => OnPermissionCancel(evt, at),
            "turnEnd" => OnTurnEnd(evt, at),
            "error" => OnError(evt, at),
            "exited" => OnExited(evt, at),
            "processEnd" => OnProcessEnd(at),
            _ => null
        };
    }

    public AgentHookFacts? OnPermissionResponded(string? requestId, DateTimeOffset at)
    {
        if (!string.IsNullOrWhiteSpace(requestId))
        {
            _pendingPermissions.Remove(requestId);
        }
        else
        {
            _pendingPermissions.Clear();
        }

        return _pendingPermissions.Count == 0 && _turnRunning
            ? Facts(AgentRunRules.ToolResumeEvent, at)
            : null;
    }

    public AgentHookFacts? OnSessionEnded(DateTimeOffset at)
    {
        var wasActive = _turnRunning || _pendingPermissions.Count > 0;
        _turnRunning = false;
        _pendingPermissions.Clear();
        return wasActive ? Facts(AgentRunRules.SessionEndEvent, at) : null;
    }

    private AgentHookFacts OnSession(JsonObject evt, DateTimeOffset at)
    {
        if (evt["sessionId"]?.GetValue<string>() is { Length: > 0 } sid)
        {
            _sessionId = sid;
        }

        return Facts(AgentRunRules.SessionStartEvent, at);
    }

    private AgentHookFacts? OnUserMessage(JsonObject evt, DateTimeOffset at)
    {
        if (evt["queued"]?.GetValue<bool>() == true)
        {
            return null;
        }

        _turnRunning = true;
        return Facts("prompt_submit", at);
    }

    private AgentHookFacts OnPermission(JsonObject evt, DateTimeOffset at)
    {
        var requestId = evt["requestId"]?.GetValue<string>();
        _pendingPermissions.Add(string.IsNullOrWhiteSpace(requestId) ? Guid.NewGuid().ToString("N") : requestId);

        var tool = evt["tool"]?.GetValue<string>()?.Trim();
        var description = evt["description"]?.GetValue<string>()?.Trim();
        var summary = !string.IsNullOrWhiteSpace(tool) && !string.IsNullOrWhiteSpace(description)
            ? $"{tool}: {description}"
            : !string.IsNullOrWhiteSpace(tool) ? tool : description;

        return Facts(AgentRunRules.BlockedEvent, at, summary);
    }

    private AgentHookFacts? OnPermissionCancel(JsonObject evt, DateTimeOffset at)
    {
        var requestId = evt["requestId"]?.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(requestId))
        {
            _pendingPermissions.Remove(requestId);
        }
        else
        {
            _pendingPermissions.Clear();
        }

        return _pendingPermissions.Count == 0 && _turnRunning
            ? Facts(AgentRunRules.ToolResumeEvent, at)
            : null;
    }

    private AgentHookFacts OnTurnEnd(JsonObject evt, DateTimeOffset at)
    {
        _turnRunning = false;
        _pendingPermissions.Clear();
        var isError = evt["isError"]?.GetValue<bool>() == true;
        var isInterrupted = string.Equals(evt["subtype"]?.GetValue<string>(), "interrupted", StringComparison.OrdinalIgnoreCase);
        return Facts(isError ? "failed" : isInterrupted ? AgentRunRules.CancelledEvent : "stop", at);
    }

    private AgentHookFacts OnError(JsonObject evt, DateTimeOffset at)
    {
        _turnRunning = false;
        _pendingPermissions.Clear();
        return Facts("failed", at, evt["message"]?.GetValue<string>());
    }

    private AgentHookFacts? OnExited(JsonObject evt, DateTimeOffset at)
    {
        var wasActive = _turnRunning || _pendingPermissions.Count > 0;
        _turnRunning = false;
        _pendingPermissions.Clear();
        if (!wasActive)
        {
            return null;
        }

        var code = evt["code"]?.GetValue<int>() ?? 0;
        return Facts(code != 0 ? "failed" : AgentRunRules.SessionEndEvent, at);
    }

    private AgentHookFacts? OnProcessEnd(DateTimeOffset at)
    {
        var wasActive = _turnRunning || _pendingPermissions.Count > 0;
        _turnRunning = false;
        _pendingPermissions.Clear();
        return wasActive ? Facts(AgentRunRules.SessionEndEvent, at) : null;
    }

    private AgentHookFacts Facts(string evt, DateTimeOffset at, string? summary = null) =>
        new(evt, _agent, _sessionId, TranscriptPath: null, summary, at, _sourceKey);
}
