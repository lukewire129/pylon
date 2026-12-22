using System.Text;
using System.Text.Json;
using Pylon.Core.Domain;

namespace Pylon.Core.Services;

public interface IWorktreeContextService
{
    event EventHandler? UsageChanged;
    string GetContextFilePath(string worktreeId);
    WorktreeContextSnapshot? GetSnapshot(string worktreeId);
    WorktreeContextSnapshot UpdateFromHook(
        WorktreeModel worktree,
        AgentType agentType,
        string? sessionId,
        string? transcriptPath,
        string? explicitSummary = null,
        string? gitStatusShort = null);
    string? BuildSessionStartContext(
        WorktreeModel worktree,
        AgentType incomingAgent,
        bool isResume,
        string? workTitle = null,
        IReadOnlyList<(string ProjectName, WorktreeModel Worktree)>? siblingWorktrees = null);
    /// <summary>Removes the snapshot (.md + .meta.json) and cached usage for one worktree / <c>proj-*</c> key.</summary>
    void Delete(string targetKey);
    AgentContextUsage? RecordUsageFromTranscript(
        string targetKey,
        AgentType agentType,
        string? sessionId,
        string? transcriptPath);
    void RecordDirectUsage(string targetKey, AgentContextUsage usage);
    AgentContextUsage? GetTargetUsage(string targetKey);
    IReadOnlyList<AgentUsageSummary> GetAgentUsageSummaries();
}

/// <summary>
/// Persists per-worktree cross-agent context snapshots under ~/.pylon/contexts/ (never inside the git repo)
/// and extracts compact handoff context from local agent transcripts with zero LLM token overhead.
/// </summary>
public sealed class WorktreeContextService : IWorktreeContextService
{
    private const int MaxInjectedChars = 1800;
    private const int MaxTranscriptBytesToRead = 256 * 1024;

    private readonly string _contextsDirectory;
    private readonly object _sync = new();
    private readonly Dictionary<string, AgentContextUsage> _targetUsages = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AgentContextUsage> _sessionUsages = new(StringComparer.OrdinalIgnoreCase);

    public event EventHandler? UsageChanged;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    public WorktreeContextService(string? contextsDirectory = null)
    {
        _contextsDirectory = string.IsNullOrWhiteSpace(contextsDirectory)
            ? PylonPaths.DefaultContextsDirectory
            : Path.GetFullPath(contextsDirectory.Trim());
    }

    public string GetContextFilePath(string worktreeId)
    {
        var safeId = PylonPaths.BuildSafeAsciiSegment(worktreeId, "wt");
        return Path.Combine(_contextsDirectory, $"{safeId}.md");
    }

    private string GetMetaFilePath(string worktreeId)
    {
        var safeId = PylonPaths.BuildSafeAsciiSegment(worktreeId, "wt");
        return Path.Combine(_contextsDirectory, $"{safeId}.meta.json");
    }

    public WorktreeContextSnapshot? GetSnapshot(string worktreeId)
    {
        if (string.IsNullOrWhiteSpace(worktreeId))
        {
            return null;
        }

        lock (_sync)
        {
            var mdPath = GetContextFilePath(worktreeId);
            if (!File.Exists(mdPath))
            {
                return null;
            }

            try
            {
                var content = File.ReadAllText(mdPath, Encoding.UTF8);
                ContextMeta? meta = null;
                var metaPath = GetMetaFilePath(worktreeId);
                if (File.Exists(metaPath))
                {
                    meta = JsonSerializer.Deserialize<ContextMeta>(File.ReadAllText(metaPath, Encoding.UTF8), JsonOptions);
                }

                return new WorktreeContextSnapshot(
                    worktreeId,
                    mdPath,
                    meta?.LastAgentType,
                    meta?.LastSessionId,
                    meta?.LastTranscriptPath,
                    meta?.UpdatedAt ?? File.GetLastWriteTimeUtc(mdPath),
                    content);
            }
            catch
            {
                return null;
            }
        }
    }

    public WorktreeContextSnapshot UpdateFromHook(
        WorktreeModel worktree,
        AgentType agentType,
        string? sessionId,
        string? transcriptPath,
        string? explicitSummary = null,
        string? gitStatusShort = null)
    {
        var agentLabel = AgentTypeMetadata.ToBadgeText(agentType);
        var (recentPrompts, lastAssistantNote) = ExtractTranscriptHighlights(transcriptPath);

        var sb = new StringBuilder();
        sb.AppendLine($"# Pylon Worktree Context — {worktree.Name}");
        sb.AppendLine();
        sb.AppendLine($"- **Branch**: `{worktree.BranchName}`");
        sb.AppendLine($"- **Path**: `{worktree.Path}`");
        sb.AppendLine($"- **Last Agent**: `{agentLabel}`");
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            sb.AppendLine($"- **Last Session**: `{sessionId.Trim()}`");
        }
        if (!string.IsNullOrWhiteSpace(worktree.EffectivePurpose))
        {
            sb.AppendLine($"- **Purpose**: {TruncateSingleLine(worktree.EffectivePurpose, 200)}");
        }
        sb.AppendLine($"- **Updated**: {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");

        if (recentPrompts.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Recent User Requests");
            foreach (var prompt in recentPrompts)
            {
                sb.AppendLine($"- {TruncateSingleLine(prompt, 220)}");
            }
        }

        var conclusion = !string.IsNullOrWhiteSpace(explicitSummary)
            ? explicitSummary.Trim()
            : lastAssistantNote;
        if (!string.IsNullOrWhiteSpace(conclusion))
        {
            sb.AppendLine();
            sb.AppendLine("## Last Agent Summary");
            sb.AppendLine(TruncateBlock(conclusion, 700));
        }

        if (!string.IsNullOrWhiteSpace(gitStatusShort))
        {
            sb.AppendLine();
            sb.AppendLine("## Working Tree Changes");
            sb.AppendLine("```text");
            sb.AppendLine(TruncateBlock(gitStatusShort.Trim(), 400));
            sb.AppendLine("```");
        }

        var markdown = sb.ToString().TrimEnd() + Environment.NewLine;
        var now = DateTimeOffset.Now;
        var mdPath = GetContextFilePath(worktree.Id);
        var metaPath = GetMetaFilePath(worktree.Id);

        lock (_sync)
        {
            Directory.CreateDirectory(_contextsDirectory);
            File.WriteAllText(mdPath, markdown, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            var meta = new ContextMeta(agentLabel, sessionId?.Trim(), transcriptPath?.Trim(), now);
            File.WriteAllText(metaPath, JsonSerializer.Serialize(meta, JsonOptions), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }

        return new WorktreeContextSnapshot(
            worktree.Id,
            mdPath,
            agentLabel,
            sessionId?.Trim(),
            transcriptPath?.Trim(),
            now,
            markdown);
    }

    public void Delete(string targetKey)
    {
        if (string.IsNullOrWhiteSpace(targetKey))
        {
            return;
        }

        var normalizedKey = targetKey.Trim();
        lock (_sync)
        {
            TryDeleteFile(GetContextFilePath(targetKey));
            TryDeleteFile(GetMetaFilePath(targetKey));
            if (_targetUsages.Remove(normalizedKey, out var removedUsage))
            {
                var sessionKey = !string.IsNullOrWhiteSpace(removedUsage.SessionId)
                    ? $"{removedUsage.AgentType}:{removedUsage.SessionId.Trim()}"
                    : $"{removedUsage.AgentType}:{normalizedKey}";
                _sessionUsages.Remove(sessionKey);
            }
        }
    }

    private static bool TryDeleteFile(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            File.Delete(path);
            return true;
        }
        catch
        {
            // Best effort: a locked or read-only file just stays until the next sweep.
            return false;
        }
    }

    public string? BuildSessionStartContext(
        WorktreeModel worktree,
        AgentType incomingAgent,
        bool isResume,
        string? workTitle = null,
        IReadOnlyList<(string ProjectName, WorktreeModel Worktree)>? siblingWorktrees = null)
    {
        // Resuming an existing session already restores native conversation history (0 extra tokens).
        if (isResume)
        {
            return null;
        }

        var snapshot = GetSnapshot(worktree.Id);
        var hasSiblings = siblingWorktrees is { Count: > 1 };
        if (snapshot is null && !hasSiblings)
        {
            return null;
        }

        var sb = new StringBuilder();
        var incomingLabel = AgentTypeMetadata.ToBadgeText(incomingAgent);

        if (snapshot is not null)
        {
            // Pointers only. A mechanically truncated excerpt (a few prompts cut at 220 chars, the last reply
            // cut at 700) costs tokens on every start yet rarely says enough; the agent can read the real
            // files itself when it needs the history.
            sb.AppendLine($"[Pylon Context Handoff -> {incomingLabel}]");
            sb.AppendLine($"Previous agent ({snapshot.LastAgentType ?? "unknown"}) worked on this worktree (last update {snapshot.UpdatedAt.ToLocalTime():yyyy-MM-dd HH:mm}).");
            sb.AppendLine($"Recent requests and last summary: {snapshot.ContextFilePath}");
            if (!string.IsNullOrWhiteSpace(snapshot.LastTranscriptPath) && File.Exists(snapshot.LastTranscriptPath))
            {
                sb.AppendLine($"Full conversation log: {snapshot.LastTranscriptPath}");
            }

            sb.AppendLine("Read them only if you need that history.");
        }

        if (hasSiblings && siblingWorktrees is not null)
        {
            if (sb.Length > 0)
            {
                sb.AppendLine();
            }

            sb.AppendLine($"[Pylon Work: {workTitle ?? worktree.WorkId}] Sibling worktrees:");
            foreach (var (projectName, wt) in siblingWorktrees)
            {
                var marker = string.Equals(wt.Id, worktree.Id, StringComparison.OrdinalIgnoreCase) ? " (current)" : string.Empty;
                sb.AppendLine($"- {projectName}: {wt.Path} (branch: {wt.BranchName}){marker}");
            }
        }

        var result = sb.ToString().Trim();
        if (string.IsNullOrWhiteSpace(result))
        {
            return null;
        }

        return result.Length <= MaxInjectedChars
            ? result
            : result[..MaxInjectedChars].TrimEnd() + "\n...(truncated)";
    }

    public AgentContextUsage? RecordUsageFromTranscript(
        string targetKey,
        AgentType agentType,
        string? sessionId,
        string? transcriptPath)
    {
        if (string.IsNullOrWhiteSpace(targetKey) || string.IsNullOrWhiteSpace(transcriptPath) || !File.Exists(transcriptPath))
        {
            return null;
        }

        var usage = ExtractContextUsage(transcriptPath, agentType, sessionId);
        if (usage is null)
        {
            return null;
        }

        var sessionKey = !string.IsNullOrWhiteSpace(sessionId)
            ? $"{agentType}:{sessionId.Trim()}"
            : $"{agentType}:{targetKey.Trim()}";

        lock (_sync)
        {
            _targetUsages[targetKey.Trim()] = usage;
            _sessionUsages[sessionKey] = usage;
            PruneSessionUsagesLocked();
        }

        UsageChanged?.Invoke(this, EventArgs.Empty);
        return usage;
    }

    public void RecordDirectUsage(string targetKey, AgentContextUsage usage)
    {
        if (string.IsNullOrWhiteSpace(targetKey))
        {
            return;
        }

        var sessionKey = !string.IsNullOrWhiteSpace(usage.SessionId)
            ? $"{usage.AgentType}:{usage.SessionId.Trim()}"
            : $"{usage.AgentType}:{targetKey.Trim()}";

        lock (_sync)
        {
            _targetUsages[targetKey.Trim()] = usage;
            _sessionUsages[sessionKey] = usage;
            PruneSessionUsagesLocked();
        }

        UsageChanged?.Invoke(this, EventArgs.Empty);
    }

    private const int MaxTrackedSessionUsages = 500;

    private void PruneSessionUsagesLocked()
    {
        if (_sessionUsages.Count <= MaxTrackedSessionUsages)
        {
            return;
        }

        var overflow = _sessionUsages.Count - MaxTrackedSessionUsages;
        var oldestKeys = _sessionUsages
            .OrderBy(kvp => kvp.Value.UpdatedAt)
            .Take(overflow)
            .Select(kvp => kvp.Key)
            .ToList();
        foreach (var key in oldestKeys)
        {
            _sessionUsages.Remove(key);
        }
    }

    public AgentContextUsage? GetTargetUsage(string targetKey)
    {
        if (string.IsNullOrWhiteSpace(targetKey))
        {
            return null;
        }

        lock (_sync)
        {
            return _targetUsages.TryGetValue(targetKey.Trim(), out var usage) ? usage : null;
        }
    }

    public IReadOnlyList<AgentUsageSummary> GetAgentUsageSummaries()
    {
        AgentType[] trackedAgents = [AgentType.Claude, AgentType.Codex, AgentType.Agy];
        lock (_sync)
        {
            return trackedAgents.Select(agent =>
            {
                var sessions = _sessionUsages.Values.Where(u => u.AgentType == agent).ToList();
                return new AgentUsageSummary(
                    agent,
                    SessionCount: sessions.Count,
                    TurnCount: sessions.Sum(s => s.TurnCount),
                    TotalInputTokens: sessions.Sum(s => s.TotalInputTokens),
                    TotalOutputTokens: sessions.Sum(s => s.TotalOutputTokens),
                    LastActiveAt: sessions.Count > 0 ? sessions.Max(s => s.UpdatedAt) : null);
            }).ToList();
        }
    }

    public static AgentContextUsage? ExtractContextUsage(string transcriptPath, AgentType agentType, string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(transcriptPath) || !File.Exists(transcriptPath))
        {
            return null;
        }

        long latestContextTokens = 0;
        long totalInput = 0;
        long totalOutput = 0;
        int turnCount = 0;
        string? detectedModel = null;
        string? detectedEffort = null;

        try
        {
            var raw = ReadTailText(transcriptPath, MaxTranscriptBytesToRead);
            foreach (var line in raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = line.Trim();
                if (!trimmed.StartsWith('{'))
                {
                    continue;
                }

                try
                {
                    using var doc = JsonDocument.Parse(trimmed);
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var lineModel = TryExtractModelName(root);
                    if (!string.IsNullOrWhiteSpace(lineModel))
                    {
                        detectedModel = lineModel;
                    }

                    var lineEffort = TryExtractEffort(root);
                    if (!string.IsNullOrWhiteSpace(lineEffort))
                    {
                        detectedEffort = lineEffort;
                    }

                    if (!TryFindUsageObject(root, out var usageObj))
                    {
                        continue;
                    }

                    var input = ReadLong(usageObj, "input_tokens") + ReadLong(usageObj, "prompt_tokens");
                    var cacheRead = ReadLong(usageObj, "cache_read_input_tokens")
                        + ReadLong(usageObj, "cached_input_tokens")
                        + ReadLong(usageObj, "cache_read_tokens");
                    var cacheCreate = ReadLong(usageObj, "cache_creation_input_tokens");
                    var output = ReadLong(usageObj, "output_tokens") + ReadLong(usageObj, "completion_tokens");

                    var turnContext = input + cacheRead + cacheCreate;
                    if (turnContext <= 0 && output <= 0)
                    {
                        continue;
                    }

                    turnCount++;
                    if (turnContext > 0)
                    {
                        latestContextTokens = turnContext;
                    }

                    totalInput += turnContext;
                    totalOutput += output;
                }
                catch
                {
                    // Skip malformed JSONL lines
                }
            }
        }
        catch
        {
            return null;
        }

        if (turnCount == 0)
        {
            return null;
        }

        var contextWindow = ResolveContextWindowForModel(detectedModel, agentType, latestContextTokens);

        return new AgentContextUsage(
            agentType,
            sessionId?.Trim(),
            latestContextTokens,
            contextWindow,
            totalInput,
            totalOutput,
            turnCount,
            DateTimeOffset.Now,
            FormatShortModelName(detectedModel),
            detectedEffort);
    }

    public static long ResolveContextWindowForModel(string? modelName, AgentType agentType, long observedContextTokens = 0)
    {
        var lower = (modelName ?? string.Empty).Trim().ToLowerInvariant();
        long resolved;
        if (lower.Contains("[1m]") || lower.Contains("-1m") || lower.Contains("1m") ||
            lower.Contains("gemini") ||
            lower.Contains("opus-4-6") || lower.Contains("sonnet-4-6") ||
            lower.Contains("opus-4.6") || lower.Contains("sonnet-4.6") ||
            lower.Contains("opus-5") || lower.Contains("sonnet-5"))
        {
            resolved = 1_000_000L;
        }
        else if (lower.Contains("gpt-5") || lower.Contains("codex"))
        {
            resolved = 400_000L;
        }
        else if (!string.IsNullOrWhiteSpace(lower))
        {
            resolved = 200_000L;
        }
        else
        {
            resolved = agentType switch
            {
                AgentType.Agy => 1_000_000L,
                _ => 200_000L
            };
        }

        // Guard against newer 1M models exceeding 200k without a known prefix
        if (observedContextTokens > resolved && resolved < 1_000_000L)
        {
            resolved = 1_000_000L;
        }

        return resolved;
    }

    private static string? TryExtractModelName(JsonElement root)
    {
        if (root.TryGetProperty("model", out var direct) && direct.ValueKind == JsonValueKind.String)
        {
            return direct.GetString()?.Trim();
        }

        if (root.TryGetProperty("message", out var msg) &&
            msg.ValueKind == JsonValueKind.Object &&
            msg.TryGetProperty("model", out var msgModel) &&
            msgModel.ValueKind == JsonValueKind.String)
        {
            return msgModel.GetString()?.Trim();
        }

        if (root.TryGetProperty("payload", out var payload) &&
            payload.ValueKind == JsonValueKind.Object &&
            payload.TryGetProperty("model", out var payloadModel) &&
            payloadModel.ValueKind == JsonValueKind.String)
        {
            return payloadModel.GetString()?.Trim();
        }

        return null;
    }

    private static string? TryExtractEffort(JsonElement root)
    {
        static string? ReadEffortFrom(JsonElement obj)
        {
            if (obj.TryGetProperty("effort", out var e1) && e1.ValueKind == JsonValueKind.String)
            {
                return AgentSessionStatus.NormalizeEffort(e1.GetString());
            }

            if (obj.TryGetProperty("reasoning_effort", out var e2) && e2.ValueKind == JsonValueKind.String)
            {
                return AgentSessionStatus.NormalizeEffort(e2.GetString());
            }

            if (obj.TryGetProperty("reasoning", out var reasoning) &&
                reasoning.ValueKind == JsonValueKind.Object &&
                reasoning.TryGetProperty("effort", out var e3) &&
                e3.ValueKind == JsonValueKind.String)
            {
                return AgentSessionStatus.NormalizeEffort(e3.GetString());
            }

            return null;
        }

        var direct = ReadEffortFrom(root);
        if (direct is not null)
        {
            return direct;
        }

        if (root.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.Object)
        {
            return ReadEffortFrom(payload);
        }

        return null;
    }

    private static string? FormatShortModelName(string? modelName)
    {
        if (string.IsNullOrWhiteSpace(modelName))
        {
            return null;
        }

        var trimmed = modelName.Trim();
        // Strip trailing YYYYMMDD date suffix (e.g. claude-sonnet-4-6-20260514 -> claude-sonnet-4-6)
        if (trimmed.Length > 9 && trimmed[^9] == '-' && trimmed[^8..].All(char.IsDigit))
        {
            trimmed = trimmed[..^9];
        }

        return trimmed;
    }

    private static bool TryFindUsageObject(JsonElement root, out JsonElement usageObj)
    {
        if (root.TryGetProperty("usage", out usageObj) && usageObj.ValueKind == JsonValueKind.Object)
        {
            return true;
        }

        if (root.TryGetProperty("message", out var msg) &&
            msg.ValueKind == JsonValueKind.Object &&
            msg.TryGetProperty("usage", out usageObj) &&
            usageObj.ValueKind == JsonValueKind.Object)
        {
            return true;
        }

        // Antigravity (agy) transcript lines emit token counts directly on the top-level object
        // (e.g. {"type":"PLANNER_RESPONSE","model":"gemini-...","input_tokens":4592,"cache_read_tokens":55799,"output_tokens":472}).
        if (HasNumericProperty(root, "input_tokens") ||
            HasNumericProperty(root, "prompt_tokens") ||
            HasNumericProperty(root, "cache_read_tokens") ||
            HasNumericProperty(root, "output_tokens"))
        {
            usageObj = root;
            return true;
        }

        usageObj = default;
        return false;
    }

    private static bool HasNumericProperty(JsonElement obj, string propertyName)
        => obj.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.Number;

    private static long ReadLong(JsonElement obj, string propertyName)
    {
        if (obj.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var val))
        {
            return Math.Max(0, val);
        }

        return 0;
    }

    private static (List<string> UserPrompts, string? LastAssistantText) ExtractTranscriptHighlights(string? transcriptPath)
    {
        var userPrompts = new List<string>();
        string? lastAssistant = null;

        if (string.IsNullOrWhiteSpace(transcriptPath) || !File.Exists(transcriptPath))
        {
            return (userPrompts, lastAssistant);
        }

        try
        {
            var raw = ReadTailText(transcriptPath, MaxTranscriptBytesToRead);
            var lines = raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);

            foreach (var line in lines)
            {
                var trimmed = line.Trim();
                if (!trimmed.StartsWith('{'))
                {
                    continue;
                }

                try
                {
                    using var doc = JsonDocument.Parse(trimmed);
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var role = ExtractRole(root);
                    var text = ExtractMessageText(root);
                    if (string.IsNullOrWhiteSpace(text))
                    {
                        continue;
                    }

                    if (string.Equals(role, "user", StringComparison.OrdinalIgnoreCase))
                    {
                        userPrompts.Add(text);
                    }
                    else if (string.Equals(role, "assistant", StringComparison.OrdinalIgnoreCase))
                    {
                        lastAssistant = text;
                    }
                }
                catch
                {
                    // Skip malformed or partial JSONL lines
                }
            }
        }
        catch
        {
            // Transcript parsing is best-effort
        }

        if (userPrompts.Count > 3)
        {
            userPrompts = userPrompts.Skip(userPrompts.Count - 3).ToList();
        }

        return (userPrompts, lastAssistant);
    }

    private static string ReadTailText(string filePath, int maxBytes)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (fs.Length > maxBytes)
        {
            fs.Seek(-maxBytes, SeekOrigin.End);
        }

        using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static string? ExtractRole(JsonElement root)
    {
        if (root.TryGetProperty("role", out var roleElem) && roleElem.ValueKind == JsonValueKind.String)
        {
            return roleElem.GetString();
        }

        if (root.TryGetProperty("type", out var typeElem) && typeElem.ValueKind == JsonValueKind.String)
        {
            var t = typeElem.GetString();
            if (string.Equals(t, "user", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(t, "assistant", StringComparison.OrdinalIgnoreCase))
            {
                return t;
            }
        }

        if (root.TryGetProperty("message", out var msgElem) &&
            msgElem.ValueKind == JsonValueKind.Object &&
            msgElem.TryGetProperty("role", out var msgRole) &&
            msgRole.ValueKind == JsonValueKind.String)
        {
            return msgRole.GetString();
        }

        return null;
    }

    private static string? ExtractMessageText(JsonElement root)
    {
        if (root.TryGetProperty("message", out var msgElem) && msgElem.ValueKind == JsonValueKind.Object)
        {
            var inner = ExtractContentField(msgElem);
            if (!string.IsNullOrWhiteSpace(inner))
            {
                return inner;
            }
        }

        return ExtractContentField(root);
    }

    private static string? ExtractContentField(JsonElement obj)
    {
        if (obj.TryGetProperty("content", out var contentElem))
        {
            if (contentElem.ValueKind == JsonValueKind.String)
            {
                return contentElem.GetString()?.Trim();
            }

            if (contentElem.ValueKind == JsonValueKind.Array)
            {
                var sb = new StringBuilder();
                foreach (var item in contentElem.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        sb.AppendLine(item.GetString());
                    }
                    else if (item.ValueKind == JsonValueKind.Object &&
                             item.TryGetProperty("text", out var textElem) &&
                             textElem.ValueKind == JsonValueKind.String)
                    {
                        sb.AppendLine(textElem.GetString());
                    }
                }

                var combined = sb.ToString().Trim();
                if (!string.IsNullOrWhiteSpace(combined))
                {
                    return combined;
                }
            }
        }

        if (obj.TryGetProperty("text", out var directText) && directText.ValueKind == JsonValueKind.String)
        {
            return directText.GetString()?.Trim();
        }

        return null;
    }

    private static string TruncateSingleLine(string text, int maxChars)
    {
        var single = text.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Trim();
        return single.Length <= maxChars ? single : single[..maxChars].TrimEnd() + "…";
    }

    private static string TruncateBlock(string text, int maxChars)
    {
        var trimmed = text.Trim();
        return trimmed.Length <= maxChars ? trimmed : trimmed[..maxChars].TrimEnd() + "\n…";
    }

    private sealed record ContextMeta(
        string? LastAgentType,
        string? LastSessionId,
        string? LastTranscriptPath,
        DateTimeOffset UpdatedAt);
}
