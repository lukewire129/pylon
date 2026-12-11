using System.Text;
using System.Text.Json;
using Grove.Core.Core.Domain;

namespace Grove.Core.Core.Scratch;

/// <summary>Appends the last turn of an agent's transcript to .memory/conversation.md.</summary>
public static class ScratchConversation
{
    private const int MaxTranscriptBytesToRead = 1024 * 1024;

    // Hooks can arrive back to back; the duplicate check and the append must not interleave.
    private static readonly object AppendLock = new();

    /// <summary>Returns true when a new block was written. Never throws: a hook must not fail on a transcript it cannot read.</summary>
    public static bool AppendLastTurn(string folder, AgentType agentType, string? transcriptPath, DateTimeOffset? now = null)
    {
        try
        {
            var (user, assistant) = ReadLastTurn(transcriptPath);
            if (string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(assistant))
            {
                return false;
            }

            var agentName = AgentLabel(agentType);
            var body = $"**나**\n{user}\n\n**{agentName}**\n{assistant}\n";
            var path = ScratchFolder.MemoryPath(folder, ScratchFolder.ConversationFileName);
            lock (AppendLock)
            {
                var existing = File.Exists(path) ? File.ReadAllText(path) : string.Empty;
                if (existing.TrimEnd().EndsWith(body.TrimEnd(), StringComparison.Ordinal))
                {
                    return false;
                }

                var stamp = (now ?? DateTimeOffset.Now).ToString("MM-dd HH:mm");
                File.AppendAllText(path, $"## {stamp} · {agentName}\n\n{body}\n");
                return true;
            }
        }
        catch
        {
            return false;
        }
    }

    private static string AgentLabel(AgentType agentType) => agentType switch
    {
        AgentType.Codex => "Codex",
        AgentType.Agy => "Antigravity",
        AgentType.Copilot => "Copilot",
        _ => "Claude"
    };

    /// <summary>
    /// Claude: JSONL lines with type user/assistant and message.content (string or text blocks; tool_result-only
    /// user lines carry no text and are not questions). Codex: event_msg lines whose payload.type is
    /// user_message/agent_message. Other formats yield nothing.
    /// </summary>
    internal static (string? User, string? Assistant) ReadLastTurn(string? transcriptPath)
    {
        if (string.IsNullOrWhiteSpace(transcriptPath) || !File.Exists(transcriptPath))
        {
            return (null, null);
        }

        string? user = null;
        string? assistant = null;
        foreach (var line in ReadTailText(transcriptPath).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith('{'))
            {
                continue;
            }

            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                var (role, text) = ReadLine(doc.RootElement);
                if (string.IsNullOrWhiteSpace(text))
                {
                    continue;
                }

                if (role == "user")
                {
                    user = text;
                    assistant = null;
                }
                else if (role == "assistant")
                {
                    assistant = text;
                }
            }
            catch (JsonException)
            {
                // The tail read can start in the middle of a line.
            }
        }

        return (user, assistant);
    }

    private static (string? Role, string? Text) ReadLine(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !TryString(root, "type", out var type))
        {
            return (null, null);
        }

        if (type == "event_msg" &&
            root.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.Object &&
            TryString(payload, "type", out var payloadType) &&
            TryString(payload, "message", out var message))
        {
            return payloadType switch
            {
                "user_message" => ("user", message.Trim()),
                "agent_message" => ("assistant", message.Trim()),
                _ => (null, null)
            };
        }

        if ((type is "user" or "assistant") &&
            !(root.TryGetProperty("isSidechain", out var side) && side.ValueKind == JsonValueKind.True) &&
            root.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.Object &&
            msg.TryGetProperty("content", out var content))
        {
            return (type, ContentText(content));
        }

        return (null, null);
    }

    private static string? ContentText(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String)
        {
            return content.GetString()?.Trim();
        }

        if (content.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var sb = new StringBuilder();
        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind == JsonValueKind.Object &&
                TryString(block, "type", out var blockType) && blockType == "text" &&
                TryString(block, "text", out var text))
            {
                sb.AppendLine(text);
            }
        }

        return sb.ToString().Trim();
    }

    private static bool TryString(JsonElement obj, string name, out string value)
    {
        if (obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            value = prop.GetString() ?? string.Empty;
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static string ReadTailText(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (fs.Length > MaxTranscriptBytesToRead)
        {
            fs.Seek(-MaxTranscriptBytesToRead, SeekOrigin.End);
        }

        using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }
}
