using System.Text.Json.Nodes;
using Pylon.Core.Domain;

namespace Pylon.Core.Chat;

/// <summary>
/// Chat 화면 하나가 쓰는 에이전트 CLI 대화. claude / agy / grok 이 각자 구현하고,
/// 모두 같은 화면 이벤트(session, blockStart, textDelta, toolInput, toolResult, turnEnd, exited …)를 낸다.
/// </summary>
public interface IAgentChatSession : IDisposable
{
    AgentType Agent { get; }

    string WorkingDirectory { get; }

    string? SessionId { get; }

    string? PermissionMode { get; }

    string? Model { get; }

    /// <summary>화면에 보낼 이벤트. 백그라운드 스레드에서 호출된다.</summary>
    event Action<JsonObject>? UiEvent;

    /// <summary>앱을 다시 켠 뒤 저장된 값을 되돌린다 (프로세스는 아직 없다).</summary>
    void Restore(string? sessionId, string? permissionMode, string? model = null);

    void SendUserMessage(string text);

    void RespondPermission(string requestId, bool allow, bool remember, string? denyMessage = null);

    void Interrupt();

    void SetPermissionMode(string? mode);

    void StartNewConversation();

    void ResumeFrom(string sessionId);

    Task<JsonObject> LoadCatalogAsync();

    Task<JsonObject> LoadMcpStatusAsync();

    Task ReconnectMcpAsync(string serverName);

    Task SetMcpEnabledAsync(string serverName, bool enabled);

    Task<string?> SetModelAsync(string? model);

    Task<JsonObject> LoadSessionInfoAsync();
}

/// <summary>Chat 화면으로 열 수 있는 에이전트와 그 세션을 만드는 곳.</summary>
public static class AgentChatAgents
{
    /// <summary>Chat 화면을 지원하는 에이전트. 나머지(codex 등)는 터미널로 연다.</summary>
    public static bool Supports(AgentType agent) => agent is AgentType.Claude or AgentType.Agy or AgentType.Grok;

    public static bool Supports(string? agentKey) =>
        AgentTypeMetadata.TryParseAgentType(agentKey, out var agent) && Supports(agent);

    /// <summary>화면에 보이는 이름 (제목, 안내 문구).</summary>
    public static string Label(AgentType agent) => agent switch
    {
        AgentType.Agy => "Antigravity",
        AgentType.Grok => "Grok",
        _ => "Claude"
    };

    /// <summary>화면 스크립트가 쓰는 짧은 키 (claude / agy / grok).</summary>
    public static string Key(AgentType agent) => agent switch
    {
        AgentType.Agy => "agy",
        AgentType.Grok => "grok",
        _ => "claude"
    };

    public static AgentType Normalize(AgentType? agent) =>
        agent is { } a && Supports(a) ? a : AgentType.Claude;

    public static AgentType Parse(string? key) =>
        AgentTypeMetadata.TryParseAgentType(key, out var agent) && Supports(agent) ? agent : AgentType.Claude;

    public static IAgentChatSession Create(AgentType agent, string workingDirectory) => agent switch
    {
        AgentType.Agy => new AgyChatSession(workingDirectory),
        AgentType.Grok => new GrokChatSession(workingDirectory),
        _ => new ClaudeChatSession(workingDirectory)
    };
}
