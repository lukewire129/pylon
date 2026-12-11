using System.Text.Json.Nodes;
using Grove.Core.Core.Chat;
using Grove.Core.Core.Domain;

namespace Grove.Core.ViewModels.Features.Workspace;

/// <summary>
/// Claude 대화 탭. 화면은 WebView(Assets/chat/index.html)가 그리고, 이 뷰모델은 대화(세션 프로세스)와
/// 화면 이벤트 로그를 소유한다. 웹뷰가 다시 만들어져도 로그를 되감아 보내 대화를 복원한다.
/// </summary>
public sealed class AgentChatTabViewModel : WorkspaceTabViewModel
{
    private readonly object _gate = new();
    private readonly List<JsonObject> _log = new();
    private readonly List<Action<string>> _sinks = new();
    private ClaudeChatSession? _session;

    public string WorkingDirectory { get; }

    public override AgentType? TabAgentType => AgentType.Claude;

    public AgentChatTabViewModel(string tabKey, string title, string workingDirectory)
        : base(tabKey, WorkspaceTabKind.AgentChat, title, workingDirectory)
    {
        WorkingDirectory = workingDirectory;
    }

    public static string KeyFor(string normalizedWorkingDirectory) => $"agentchat:{normalizedWorkingDirectory}";

    public void SendUserMessage(string text)
    {
        var trimmed = text?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return;
        }

        Publish(new JsonObject { ["type"] = "userMessage", ["text"] = trimmed });
        GetOrCreateSession().SendUserMessage(trimmed);
    }

    public void RespondPermission(string requestId, bool allow, bool remember) =>
        _session?.RespondPermission(requestId, allow, remember);

    public void Interrupt() => _session?.Interrupt();

    /// <summary>화면을 붙인다. 지금까지의 로그(JSON 문자열)를 돌려주고, 이후 이벤트는 <paramref name="sink"/>로 보낸다.</summary>
    public IReadOnlyList<string> AttachView(Action<string> sink)
    {
        lock (_gate)
        {
            _sinks.Add(sink);
            return _log.Select(e => e.ToJsonString()).ToList();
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
        _session?.Dispose();
        _session = null;
    }

    private ClaudeChatSession GetOrCreateSession()
    {
        lock (_gate)
        {
            if (_session is null)
            {
                _session = new ClaudeChatSession(WorkingDirectory);
                _session.UiEvent += Publish;
            }

            return _session;
        }
    }

    private void Publish(JsonObject evt)
    {
        var json = evt.ToJsonString();
        Action<string>[] sinks;
        lock (_gate)
        {
            AppendToLog(evt);
            sinks = _sinks.ToArray();
        }

        foreach (var sink in sinks)
        {
            sink(json);
        }
    }

    /// <summary>글자 조각은 같은 블록끼리 합쳐서 보관한다 (되감기 때 수천 개 이벤트를 다시 보내지 않도록).</summary>
    private void AppendToLog(JsonObject evt)
    {
        var type = evt["type"]?.GetValue<string>();
        if (type == "textDelta" && _log.Count > 0 &&
            _log[^1]["type"]?.GetValue<string>() == "textDelta" &&
            _log[^1]["id"]?.GetValue<string>() == evt["id"]?.GetValue<string>())
        {
            var merged = (_log[^1]["text"]?.GetValue<string>() ?? string.Empty) + (evt["text"]?.GetValue<string>() ?? string.Empty);
            _log[^1]["text"] = merged;
            return;
        }

        _log.Add((JsonObject)evt.DeepClone());
    }
}
