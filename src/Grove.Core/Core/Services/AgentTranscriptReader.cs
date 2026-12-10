using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Grove.Core.Core.Domain;

namespace Grove.Core.Core.Services;

/// <summary>
/// Reads an agent CLI transcript (.jsonl) as chat entries, appending only what was written since the last read.
/// Each agent writes its own format:
/// - Claude: ~/.claude/projects/&lt;cwd with non-alphanumerics as '-'&gt;/&lt;sessionId&gt;.jsonl,
///   lines {type:"user"|"assistant", message:{content: string | [text|tool_use|tool_result|thinking blocks]}}.
/// - Codex: ~/.codex/sessions/YYYY/MM/DD/rollout-*-&lt;sessionId&gt;.jsonl,
///   lines {type:"event_msg"|"response_item"|"session_meta", payload:{type:"user_message"|"agent_message"|"function_call"|...}}.
/// No UI dependency, so a web client can reuse it.
/// </summary>
public sealed class AgentTranscriptReader
{
    private const int MaxToolSummaryLength = 160;
    private static readonly string[] ToolSummaryKeys = ["description", "command", "file_path", "path", "pattern", "url", "query", "prompt"];
    private static readonly Regex CommandNameRegex = new("<command-name>(.*?)</command-name>", RegexOptions.Compiled | RegexOptions.Singleline);

    private readonly AgentType _agent;
    private long _offset;

    public string FilePath { get; }

    public AgentTranscriptReader(string filePath, AgentType agent)
    {
        FilePath = filePath;
        _agent = agent;
    }

    /// <summary>Entries written since the previous call. The first call returns the whole conversation.</summary>
    public IReadOnlyList<AgentChatEntry> ReadNew()
    {
        var entries = new List<AgentChatEntry>();
        string chunk;
        try
        {
            // The agent keeps appending while we read, so share everything and stop at the current length.
            using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length < _offset)
            {
                _offset = 0; // file was rewritten
            }

            if (stream.Length == _offset)
            {
                return entries;
            }

            stream.Seek(_offset, SeekOrigin.Begin);
            var buffer = new byte[stream.Length - _offset];
            var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            // Only consume up to the last newline; a line still being written is read again next time.
            var lastNewline = read > 0 ? Array.LastIndexOf(buffer, (byte)'\n', read - 1) : -1;
            if (lastNewline < 0)
            {
                return entries;
            }

            chunk = Encoding.UTF8.GetString(buffer, 0, lastNewline + 1);
            if (_offset == 0)
            {
                chunk = chunk.TrimStart('\uFEFF');
            }

            _offset += lastNewline + 1;
        }
        catch (IOException)
        {
            return entries;
        }
        catch (UnauthorizedAccessException)
        {
            return entries;
        }

        foreach (var line in chunk.Split('\n'))
        {
            if (!string.IsNullOrWhiteSpace(line))
            {
                entries.AddRange(ParseLine(_agent, line));
            }
        }

        return entries;
    }

    public static IEnumerable<AgentChatEntry> ParseLine(AgentType agent, string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            return agent switch
            {
                AgentType.Claude => ParseClaude(doc.RootElement),
                AgentType.Codex => ParseCodex(doc.RootElement),
                _ => []
            };
        }
        // Malformed line, or a line whose shape differs from what we expect (e.g. "message" not an object).
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return [];
        }
    }

    private static List<AgentChatEntry> ParseClaude(JsonElement root)
    {
        var result = new List<AgentChatEntry>();
        var type = GetString(root, "type");
        if (type is not ("user" or "assistant") ||
            GetBool(root, "isSidechain") || GetBool(root, "isMeta") ||
            !root.TryGetProperty("message", out var message) ||
            !message.TryGetProperty("content", out var content))
        {
            return result;
        }

        if (type == "user")
        {
            if (content.ValueKind == JsonValueKind.String)
            {
                AddClaudeUserText(result, content.GetString());
            }
            else if (content.ValueKind == JsonValueKind.Array)
            {
                // tool_result blocks are the tool output fed back to the model; the tool entry already shows the call.
                foreach (var block in content.EnumerateArray())
                {
                    if (GetString(block, "type") == "text")
                    {
                        AddClaudeUserText(result, GetString(block, "text"));
                    }
                }
            }

            return result;
        }

        if (content.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var block in content.EnumerateArray())
        {
            switch (GetString(block, "type"))
            {
                case "text":
                    var text = GetString(block, "text");
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        result.Add(new AgentChatEntry(AgentChatEntryKind.Assistant, text.Trim()));
                    }
                    break;
                case "tool_use":
                    var name = GetString(block, "name") ?? "tool";
                    var summary = block.TryGetProperty("input", out var input) ? SummarizeToolInput(input) : string.Empty;
                    result.Add(new AgentChatEntry(AgentChatEntryKind.Tool, summary, name));
                    break;
            }
        }

        return result;
    }

    private static void AddClaudeUserText(List<AgentChatEntry> result, string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var trimmed = text.Trim();
        if (trimmed.StartsWith('<'))
        {
            // Slash commands are recorded as <command-name>/x</command-name> wrappers; their output and
            // injected reminders are other <...> wrappers that the user never typed.
            var command = CommandNameRegex.Match(trimmed);
            if (command.Success)
            {
                result.Add(new AgentChatEntry(AgentChatEntryKind.User, command.Groups[1].Value.Trim()));
            }

            return;
        }

        result.Add(new AgentChatEntry(AgentChatEntryKind.User, trimmed));
    }

    private static List<AgentChatEntry> ParseCodex(JsonElement root)
    {
        var result = new List<AgentChatEntry>();
        if (!root.TryGetProperty("payload", out var payload))
        {
            return result;
        }

        var type = GetString(root, "type");
        var payloadType = GetString(payload, "type");

        // response_item "message" lines repeat the same text with injected context, so messages come from event_msg only.
        if (type == "event_msg")
        {
            var message = GetString(payload, "message");
            if (string.IsNullOrWhiteSpace(message))
            {
                return result;
            }

            if (payloadType == "user_message")
            {
                result.Add(new AgentChatEntry(AgentChatEntryKind.User, message.Trim()));
            }
            else if (payloadType == "agent_message")
            {
                result.Add(new AgentChatEntry(AgentChatEntryKind.Assistant, message.Trim()));
            }

            return result;
        }

        if (type == "response_item" && payloadType is "function_call" or "custom_tool_call")
        {
            var name = GetString(payload, "name") ?? "tool";
            var raw = GetString(payload, payloadType == "function_call" ? "arguments" : "input") ?? string.Empty;
            string summary;
            try
            {
                using var args = JsonDocument.Parse(raw);
                summary = SummarizeToolInput(args.RootElement);
            }
            catch (JsonException)
            {
                summary = OneLine(raw);
            }

            result.Add(new AgentChatEntry(AgentChatEntryKind.Tool, summary, name));
        }

        return result;
    }

    private static string SummarizeToolInput(JsonElement input)
    {
        if (input.ValueKind == JsonValueKind.Object)
        {
            foreach (var key in ToolSummaryKeys)
            {
                var value = GetString(input, key);
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return OneLine(value);
                }
            }
        }

        return OneLine(input.ValueKind == JsonValueKind.String ? input.GetString() ?? string.Empty : input.GetRawText());
    }

    private static string OneLine(string text)
    {
        var collapsed = Regex.Replace(text, @"\s+", " ").Trim();
        return collapsed.Length <= MaxToolSummaryLength ? collapsed : collapsed[..MaxToolSummaryLength] + "…";
    }

    private static string? GetString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool GetBool(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    /// <summary>
    /// The transcript an agent running in <paramref name="workingDirectory"/> is writing: the newest one for
    /// that folder modified at or after <paramref name="notBefore"/> (so a fresh agent doesn't show the previous
    /// conversation), else the file of <paramref name="sessionId"/> (a resumed agent before its first write).
    /// </summary>
    public static string? FindTranscript(
        AgentType agent,
        string workingDirectory,
        string? sessionId,
        DateTimeOffset? notBefore,
        string? userProfile = null)
    {
        var home = userProfile ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        try
        {
            return agent switch
            {
                AgentType.Claude => FindClaudeTranscript(home, workingDirectory, sessionId, notBefore),
                AgentType.Codex => FindCodexTranscript(home, workingDirectory, sessionId, notBefore),
                _ => null
            };
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static string EncodeClaudeProjectFolder(string workingDirectory) =>
        Regex.Replace(workingDirectory.TrimEnd('\\', '/'), "[^a-zA-Z0-9]", "-");

    private static string? FindClaudeTranscript(string home, string cwd, string? sessionId, DateTimeOffset? notBefore)
    {
        var dir = Path.Combine(home, ".claude", "projects", EncodeClaudeProjectFolder(cwd));
        if (!Directory.Exists(dir))
        {
            return null;
        }

        var newest = NewestModified(Directory.EnumerateFiles(dir, "*.jsonl"), notBefore);
        if (newest is not null || string.IsNullOrWhiteSpace(sessionId))
        {
            return newest;
        }

        var byId = Path.Combine(dir, sessionId.Trim() + ".jsonl");
        return File.Exists(byId) ? byId : null;
    }

    private static string? FindCodexTranscript(string home, string cwd, string? sessionId, DateTimeOffset? notBefore)
    {
        var root = Path.Combine(home, ".codex", "sessions");
        if (!Directory.Exists(root))
        {
            return null;
        }

        // Rollouts are filed by start date; an agent started today or yesterday (past midnight) covers live sessions.
        var today = DateTime.Now.Date;
        var candidates = new[] { today, today.AddDays(-1) }
            .Select(d => Path.Combine(root, d.ToString("yyyy"), d.ToString("MM"), d.ToString("dd")))
            .Where(Directory.Exists)
            .SelectMany(d => Directory.EnumerateFiles(d, "rollout-*.jsonl"))
            .Where(f => notBefore is null || File.GetLastWriteTimeUtc(f) >= notBefore.Value.UtcDateTime)
            .OrderByDescending(File.GetLastWriteTimeUtc);

        var target = NormalizePath(cwd);
        var newest = candidates.FirstOrDefault(f => string.Equals(ReadCodexCwd(f), target, StringComparison.OrdinalIgnoreCase));
        if (newest is not null || string.IsNullOrWhiteSpace(sessionId))
        {
            return newest;
        }

        return Directory.EnumerateFiles(root, "*" + sessionId.Trim() + ".jsonl", SearchOption.AllDirectories).FirstOrDefault();
    }

    private static string? ReadCodexCwd(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var first = reader.ReadLine();
            if (string.IsNullOrWhiteSpace(first))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(first);
            return doc.RootElement.TryGetProperty("payload", out var payload) && GetString(payload, "cwd") is { } cwd
                ? NormalizePath(cwd)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static string? NewestModified(IEnumerable<string> files, DateTimeOffset? notBefore) =>
        files
            .Select(f => (Path: f, Time: File.GetLastWriteTimeUtc(f)))
            .Where(f => notBefore is null || f.Time >= notBefore.Value.UtcDateTime)
            .OrderByDescending(f => f.Time)
            .Select(f => f.Path)
            .FirstOrDefault();

    private static string NormalizePath(string path) => path.Replace('/', '\\').TrimEnd('\\');
}
