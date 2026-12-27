namespace Pylon.Core.Domain;

/// <summary>에이전트가 실행되는 화면 모드.</summary>
public enum AgentRunMode
{
    Terminal,
    Chat
}

/// <summary>사이드바 점과 입력 대기 큐가 소비하는 공통 에이전트 상태 신호.</summary>
public enum AgentStatusSignal
{
    Running,
    PermissionWaiting,
    InputWaiting,
    Completed,
    Failed,
    Ended
}

/// <summary>
/// 한 (에이전트, 모드) 조합이 Pylon에 알려 줄 수 있는 상태 신호 목록.
/// 알려 줄 수 없는 신호는 억지로 추측하지 않고 "알 수 없음"으로 취급한다.
/// </summary>
public sealed record AgentStatusCapability(
    bool Running,
    bool PermissionWaiting,
    bool InputWaiting,
    bool Completed,
    bool Failed,
    bool Ended)
{
    public static readonly AgentStatusCapability Unknown = new(false, false, false, false, false, false);

    public bool Supports(AgentStatusSignal signal) => signal switch
    {
        AgentStatusSignal.Running => Running,
        AgentStatusSignal.PermissionWaiting => PermissionWaiting,
        AgentStatusSignal.InputWaiting => InputWaiting,
        AgentStatusSignal.Completed => Completed,
        AgentStatusSignal.Failed => Failed,
        AgentStatusSignal.Ended => Ended,
        _ => false
    };
}

/// <summary>
/// 에이전트와 모드별로 어떤 상태 신호를 받을 수 있는지 정의하는 단일 표.
/// 새 에이전트를 붙일 때는 이 표를 채우고 테스트로 고정한다.
/// </summary>
public static class AgentStatusCapabilities
{
    public const string UnknownLabel = "알 수 없음";

    public static AgentStatusCapability For(AgentType agent, AgentRunMode mode) => (agent, mode) switch
    {
        // Claude Code: 터미널은 훅으로, Chat은 stream-json 제어 메시지로 승인 대기까지 받는다.
        (AgentType.Claude, AgentRunMode.Terminal) => new(
            Running: true,
            PermissionWaiting: true,
            InputWaiting: true,
            Completed: true,
            Failed: false,
            Ended: true),
        (AgentType.Claude, AgentRunMode.Chat) => new(
            Running: true,
            PermissionWaiting: true,
            InputWaiting: false,
            Completed: true,
            Failed: true,
            Ended: true),

        // Antigravity(agy): 터미널은 승인 대기 훅이 없지만, Chat 은 agy acp 의 session/request_permission 으로 승인 대기까지 받는다.
        (AgentType.Agy, AgentRunMode.Terminal) => new(
            Running: true,
            PermissionWaiting: false,
            InputWaiting: false,
            Completed: true,
            Failed: true,
            Ended: true),
        (AgentType.Agy, AgentRunMode.Chat) => new(
            Running: true,
            PermissionWaiting: true,
            InputWaiting: false,
            Completed: true,
            Failed: true,
            Ended: true),

        // Grok: 터미널은 ~/.grok/hooks/pylon.json 훅으로 승인 대기·실패까지, Chat은 스트림으로 받는다.
        (AgentType.Grok, AgentRunMode.Terminal) => new(
            Running: true,
            PermissionWaiting: true,
            InputWaiting: false,
            Completed: true,
            Failed: true,
            Ended: true),
        (AgentType.Grok, AgentRunMode.Chat) => new(
            Running: true,
            PermissionWaiting: false,
            InputWaiting: false,
            Completed: true,
            Failed: true,
            Ended: true),

        // Codex: 터미널에서 notify 완료 알림만 받으며 Chat 화면은 없다.
        (AgentType.Codex, AgentRunMode.Terminal) => new(
            Running: false,
            PermissionWaiting: false,
            InputWaiting: false,
            Completed: true,
            Failed: false,
            Ended: true),
        (AgentType.Codex, AgentRunMode.Chat) => AgentStatusCapability.Unknown,

        _ => AgentStatusCapability.Unknown
    };

    public static bool Supports(AgentType agent, AgentRunMode mode, AgentStatusSignal signal) =>
        For(agent, mode).Supports(signal);

    public static string DescribeSupport(AgentType agent, AgentRunMode mode, AgentStatusSignal signal) =>
        Supports(agent, mode, signal) ? "지원" : UnknownLabel;
}
