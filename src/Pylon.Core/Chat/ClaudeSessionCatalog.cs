using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Pylon.Core.Chat;

public sealed record ClaudeSessionInfo(string Id, DateTime LastWriteUtc, string Preview, string FilePath);

/// <summary>`~/.claude/projects/&lt;폴더 이름&gt;/*.jsonl` — 이 폴더에서 있었던 Claude 대화 목록.</summary>
public static class ClaudeSessionCatalog
{
    private const int PreviewLength = 90;
    private const int MaxLinesToScanForPreview = 400;

    /// <summary>Claude가 폴더 경로를 디렉터리 이름으로 바꾸는 규칙: 영숫자 외 모든 문자를 '-' 로.</summary>
    public static string EncodeProjectDirectory(string workingDirectory) =>
        Regex.Replace(workingDirectory.Trim().TrimEnd('\\', '/'), "[^A-Za-z0-9]", "-");

    public static string ProjectDirectoryFor(string workingDirectory, string? userProfile = null) =>
        Path.Combine(
            userProfile ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".claude", "projects", EncodeProjectDirectory(workingDirectory));

    public static string? FindTranscript(string workingDirectory, string sessionId, string? userProfile = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || sessionId.IndexOfAny(['\\', '/', ':']) >= 0)
        {
            return null;
        }

        var path = Path.Combine(ProjectDirectoryFor(workingDirectory, userProfile), sessionId + ".jsonl");
        return File.Exists(path) ? path : null;
    }

    public static IReadOnlyList<ClaudeSessionInfo> List(string workingDirectory, string? userProfile = null, int max = 30)
    {
        var dir = ProjectDirectoryFor(workingDirectory, userProfile);
        if (!Directory.Exists(dir))
        {
            return [];
        }

        var result = new List<ClaudeSessionInfo>();
        IEnumerable<FileInfo> files;
        try
        {
            files = new DirectoryInfo(dir).EnumerateFiles("*.jsonl")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Take(max * 2)
                .ToList();
        }
        catch (IOException)
        {
            return [];
        }

        foreach (var file in files)
        {
            var preview = FirstUserText(file.FullName);
            if (preview is null)
            {
                continue; // 사람이 말한 적 없는 세션(빈 세션, 내부 호출)은 목록에서 뺀다.
            }

            result.Add(new ClaudeSessionInfo(
                Path.GetFileNameWithoutExtension(file.Name),
                file.LastWriteTimeUtc,
                preview.Length > PreviewLength ? preview[..PreviewLength] + "…" : preview,
                file.FullName));
            if (result.Count >= max)
            {
                break;
            }
        }

        return result;
    }

    private static string? FirstUserText(string path)
    {
        try
        {
            using var reader = new StreamReader(path, Encoding.UTF8);
            for (var i = 0; i < MaxLinesToScanForPreview && reader.ReadLine() is { } line; i++)
            {
                if (!line.Contains("\"type\":\"user\"", StringComparison.Ordinal))
                {
                    continue;
                }

                using var doc = JsonDocument.Parse(line);
                if (ClaudeTranscriptReader.HumanText(doc.RootElement) is { Length: > 0 } text)
                {
                    return text.Replace('\n', ' ').Trim();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // 읽을 수 없는 파일은 건너뛴다.
        }

        return null;
    }
}

/// <summary>Claude 세션 파일(jsonl)을 대화 화면 이벤트로 바꾼다. 서브에이전트(sidechain) 줄과 내부 기록은 건너뛴다.</summary>
public static class ClaudeTranscriptReader
{
    public const string CompactionNoticeText = "이전 대화가 요약되어 이어집니다";
    private const string CompactionSummaryPrefix = "This session is being continued from a previous conversation";

    public static JsonObject CreateCompactionNoticeEvent() => new()
    {
        ["type"] = "systemNotice",
        ["text"] = CompactionNoticeText
    };

    public static bool IsCompactionSummaryText(string? text) =>
        !string.IsNullOrWhiteSpace(text) &&
        text.TrimStart().StartsWith(CompactionSummaryPrefix, StringComparison.OrdinalIgnoreCase);

    public static JsonObject NormalizeRestoredEvent(JsonObject evt)
    {
        if (string.Equals(evt["type"]?.GetValue<string>(), "userMessage", StringComparison.Ordinal) &&
            IsCompactionSummaryText(evt["text"]?.GetValue<string>()))
        {
            return CreateCompactionNoticeEvent();
        }

        return evt;
    }

    /// <summary>
    /// 저장된 화면 기록을 복원할 때 예전 버전에서 남긴 기록을 정리한다.
    /// - 자동 압축 요약이 userMessage 로 저장된 경우 systemNotice 로 바꾼다.
    /// - 답변 중에 보낸 메시지가 queued:true 로 저장된 경우:
    ///   - turnEnd 뒤에 이어진 에이전트 응답이 있으면 별도 턴으로 실행된 것이므로 해당 turnEnd 뒤로 옮기고 queued 를 뗀다.
    ///   - turnEnd 뒤에 이어진 응답이 없으면 진행 중인 턴에 흡수된 것이므로 원래 위치에 두고 queued 만 뗀다.
    /// </summary>
    public static List<JsonObject> NormalizeRestoredEvents(IReadOnlyList<JsonObject> rawEvents)
    {
        var normalized = new List<JsonObject>(rawEvents.Count);
        foreach (var evt in rawEvents)
        {
            normalized.Add(NormalizeRestoredEvent((JsonObject)evt.DeepClone()));
        }

        var deferredAfterTurnEnd = new Dictionary<int, List<JsonObject>>();
        var result = new List<JsonObject>(normalized.Count);

        for (var i = 0; i < normalized.Count; i++)
        {
            var evt = normalized[i];
            if (string.Equals(evt["type"]?.GetValue<string>(), "userMessage", StringComparison.Ordinal) &&
                evt["queued"]?.GetValue<bool>() == true)
            {
                evt.Remove("queued");
                var candidate = FindNextTurnEndIndex(normalized, i + 1);
                while (candidate >= 0 && deferredAfterTurnEnd.ContainsKey(candidate))
                {
                    var nextCandidate = FindNextTurnEndIndex(normalized, candidate + 1);
                    if (nextCandidate < 0)
                    {
                        break;
                    }

                    candidate = nextCandidate;
                }

                if (candidate >= 0 && HasAssistantResponseBeforeNextUser(normalized, candidate + 1))
                {
                    if (!deferredAfterTurnEnd.TryGetValue(candidate, out var list))
                    {
                        list = [];
                        deferredAfterTurnEnd[candidate] = list;
                    }

                    list.Add(evt);
                    continue;
                }
            }

            result.Add(evt);
            if (deferredAfterTurnEnd.TryGetValue(i, out var ready))
            {
                result.AddRange(ready);
            }
        }

        return result;
    }

    private static int FindNextTurnEndIndex(IReadOnlyList<JsonObject> events, int startIndex)
    {
        for (var i = startIndex; i < events.Count; i++)
        {
            if (string.Equals(events[i]["type"]?.GetValue<string>(), "turnEnd", StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    private static bool HasAssistantResponseBeforeNextUser(IReadOnlyList<JsonObject> events, int startIndex)
    {
        for (var i = startIndex; i < events.Count; i++)
        {
            var type = events[i]["type"]?.GetValue<string>();
            if (type is "userMessage" or "turnEnd")
            {
                return false;
            }

            if (type is "blockStart" or "textDelta" or "assistantText" or "toolInput" or "toolResult" or "permission")
            {
                return true;
            }
        }

        return false;
    }

    public static List<JsonObject> ReadEvents(string path)
    {
        var events = new List<JsonObject>();
        var translator = new ClaudeStreamTranslator();
        try
        {
            foreach (var line in File.ReadLines(path, Encoding.UTF8))
            {
                var isUser = line.Contains("\"type\":\"user\"", StringComparison.Ordinal);
                var isAssistant = !isUser && line.Contains("\"type\":\"assistant\"", StringComparison.Ordinal);
                var isSystemCompact = !isUser && !isAssistant &&
                    line.Contains("\"type\":\"system\"", StringComparison.Ordinal) &&
                    line.Contains("\"compact_boundary\"", StringComparison.Ordinal);
                if (!isUser && !isAssistant && !isSystemCompact)
                {
                    continue;
                }

                if (line.Contains("\"isSidechain\":true", StringComparison.Ordinal))
                {
                    continue;
                }

                if (isSystemCompact)
                {
                    AppendSystemNoticeIfNotDuplicate(events, CompactionNoticeText);
                    continue;
                }

                if (isUser)
                {
                    using var doc = JsonDocument.Parse(line);
                    if (IsCompactionSummary(doc.RootElement))
                    {
                        AppendSystemNoticeIfNotDuplicate(events, CompactionNoticeText);
                        continue;
                    }

                    if (HumanText(doc.RootElement) is { } text)
                    {
                        events.Add(new JsonObject { ["type"] = "userMessage", ["text"] = text });
                        continue;
                    }
                }

                events.AddRange(translator.Translate(line));
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // 읽은 데까지만 보여준다.
        }

        return events;
    }

    /// <summary>사람이 입력한 프롬프트 텍스트. 도구 결과, 메타 메시지, 자동 압축 요약, 슬래시 명령 흔적이면 null.</summary>
    public static string? HumanText(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            (root.TryGetProperty("isMeta", out var meta) && meta.ValueKind == JsonValueKind.True) ||
            (root.TryGetProperty("isCompactSummary", out var compact) && compact.ValueKind == JsonValueKind.True))
        {
            return null;
        }

        var text = ExtractMessageText(root);
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        text = text.Trim();
        if (IsCompactionSummaryText(text))
        {
            return null;
        }

        // 하니스가 끼워 넣는 태그/주의문은 사람이 쓴 말이 아니다.
        return text.StartsWith('<') || text.StartsWith("Caveat:", StringComparison.Ordinal) ? null : text;
    }

    private static bool IsCompactionSummary(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (root.TryGetProperty("isCompactSummary", out var compact) && compact.ValueKind == JsonValueKind.True)
        {
            return true;
        }

        return IsCompactionSummaryText(ExtractMessageText(root));
    }

    private static string? ExtractMessageText(JsonElement root)
    {
        if (!root.TryGetProperty("message", out var message) ||
            !message.TryGetProperty("content", out var content))
        {
            return null;
        }

        if (content.ValueKind == JsonValueKind.String)
        {
            return content.GetString();
        }

        if (content.ValueKind == JsonValueKind.Array)
        {
            var parts = new List<string>();
            foreach (var block in content.EnumerateArray())
            {
                var type = block.TryGetProperty("type", out var t) ? t.GetString() : null;
                if (type == "tool_result")
                {
                    return null;
                }

                if (type == "text" && block.TryGetProperty("text", out var tx) && tx.GetString() is { } s)
                {
                    parts.Add(s);
                }
            }

            return string.Join("\n", parts);
        }

        return null;
    }

    private static void AppendSystemNoticeIfNotDuplicate(List<JsonObject> events, string text)
    {
        if (events.Count > 0 &&
            string.Equals(events[^1]["type"]?.GetValue<string>(), "systemNotice", StringComparison.Ordinal) &&
            string.Equals(events[^1]["text"]?.GetValue<string>(), text, StringComparison.Ordinal))
        {
            return;
        }

        events.Add(new JsonObject { ["type"] = "systemNotice", ["text"] = text });
    }
}
