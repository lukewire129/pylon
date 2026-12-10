namespace Grove.Core.Core.Domain;

/// <summary>How an agent terminal is shown: the raw terminal, or chat bubbles read from the agent's transcript.</summary>
public enum AgentViewMode
{
    Terminal,
    Chat
}

/// <summary>
/// The view newly started agents open in (set from the settings window, persisted in AppUiState).
/// Static because terminal panes are created in several places (tabs, split children) and all follow one choice.
/// </summary>
public static class AgentViewPreference
{
    public static AgentViewMode Default { get; set; } = AgentViewMode.Terminal;
}

public enum AgentChatEntryKind
{
    User,
    Assistant,
    Tool
}

/// <summary>One chat bubble taken from an agent transcript line. Tool entries carry the tool name and a one-line summary.</summary>
public sealed record AgentChatEntry(
    AgentChatEntryKind Kind,
    string Text,
    string? ToolName = null)
{
    public bool IsUser => Kind == AgentChatEntryKind.User;
    public bool IsAssistant => Kind == AgentChatEntryKind.Assistant;
    public bool IsTool => Kind == AgentChatEntryKind.Tool;
}
