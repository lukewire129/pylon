using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Pylon.Core.Domain;

namespace Pylon.Core.Delegations;

[JsonConverter(typeof(DelegationStatusJsonConverter))]
public enum DelegationStatus
{
    Running,
    WaitingDecision,
    Done
}

[JsonConverter(typeof(DelegationActionTypeJsonConverter))]
public enum DelegationActionType
{
    ReuseSession,
    Handoff,
    Complete,
    Custom
}

public sealed record DelegationFinding(
    string Id,
    string Title,
    string Detail,
    string Severity = "medium",
    string ImpactTag = "");

public sealed record DelegationRecommendedAction(
    DelegationActionType Type,
    string Label,
    string? Prompt = null,
    string? TargetAgent = null);

public sealed record DelegationDecisionRecord(
    DelegationActionType ActionType,
    string? Prompt,
    string? TargetAgent,
    string? TargetSessionId,
    DateTimeOffset DecidedAt,
    string? Note = null);

public sealed record DelegationItem(
    string DelegationId,
    string Title,
    string Repo,
    string AgentType,
    string SessionId,
    DelegationStatus Status,
    int Progress = 0,
    bool? CiPassed = null,
    string SpeechBubble = "",
    string ReportSummary = "",
    string? ReportContext = null,
    List<DelegationFinding>? Findings = null,
    DelegationRecommendedAction? RecommendedAction = null,
    List<string>? NextTargets = null,
    string? WorkingDirectory = null,
    string? CompletionLabel = null,
    DateTimeOffset? CreatedAt = null,
    DateTimeOffset? UpdatedAt = null,
    DateTimeOffset? ReportedAt = null,
    DelegationDecisionRecord? LastDecision = null)
{
    public List<DelegationFinding> SafeFindings => Findings ?? [];
    public List<string> SafeNextTargets => NextTargets ?? [];
}

public sealed record DelegationBoardState(
    int SchemaVersion,
    string AssistantName,
    DateTimeOffset UpdatedAt,
    List<DelegationItem> Delegations)
{
    public const int CurrentSchemaVersion = 1;
    public const string DefaultAssistantName = "비서봇 그로기";

    public static DelegationBoardState Empty(string? assistantName = null) =>
        new(
            CurrentSchemaVersion,
            string.IsNullOrWhiteSpace(assistantName) ? DefaultAssistantName : assistantName.Trim(),
            DateTimeOffset.UtcNow,
            []);
}

public static class DelegationJson
{
    public static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true
    };

    public static readonly JsonSerializerOptions CompactOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };
}

public sealed class DelegationStatusJsonConverter : JsonConverter<DelegationStatus>
{
    public override DelegationStatus Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var raw = reader.GetString();
        return TryParse(raw, out var status) ? status : DelegationStatus.Running;
    }

    public override void Write(Utf8JsonWriter writer, DelegationStatus value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(ToWireValue(value));
    }

    public static string ToWireValue(DelegationStatus status) => status switch
    {
        DelegationStatus.Running => "running",
        DelegationStatus.WaitingDecision => "waiting_decision",
        DelegationStatus.Done => "done",
        _ => "running"
    };

    public static bool TryParse(string? raw, out DelegationStatus status)
    {
        switch ((raw ?? string.Empty).Trim().ToLowerInvariant())
        {
            case "running":
            case "in_progress":
            case "working":
                status = DelegationStatus.Running;
                return true;
            case "waiting_decision":
            case "waitingdecision":
            case "waiting":
            case "pending":
                status = DelegationStatus.WaitingDecision;
                return true;
            case "done":
            case "completed":
            case "complete":
                status = DelegationStatus.Done;
                return true;
            default:
                status = DelegationStatus.Running;
                return false;
        }
    }
}

public sealed class DelegationActionTypeJsonConverter : JsonConverter<DelegationActionType>
{
    public override DelegationActionType Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var raw = reader.GetString();
        return TryParse(raw, out var action) ? action : DelegationActionType.ReuseSession;
    }

    public override void Write(Utf8JsonWriter writer, DelegationActionType value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(ToWireValue(value));
    }

    public static string ToWireValue(DelegationActionType action) => action switch
    {
        DelegationActionType.ReuseSession => "reuse_session",
        DelegationActionType.Handoff => "handoff",
        DelegationActionType.Complete => "complete",
        DelegationActionType.Custom => "custom",
        _ => "reuse_session"
    };

    public static bool TryParse(string? raw, out DelegationActionType action)
    {
        switch ((raw ?? string.Empty).Trim().ToLowerInvariant())
        {
            case "reuse_session":
            case "reusesession":
            case "reuse":
                action = DelegationActionType.ReuseSession;
                return true;
            case "handoff":
            case "delegate":
                action = DelegationActionType.Handoff;
                return true;
            case "complete":
            case "done":
            case "finish":
                action = DelegationActionType.Complete;
                return true;
            case "custom":
            case "comment":
                action = DelegationActionType.Custom;
                return true;
            default:
                action = DelegationActionType.ReuseSession;
                return false;
        }
    }
}

/// <summary>
/// Maps between delegation spec agent names (claude, antigravity, grok-build, codex)
/// and Pylon's internal <see cref="AgentType"/> / CLI command names.
/// </summary>
public static class DelegationAgentNames
{
    public static string NormalizeWireKey(string? raw) =>
        (raw ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "claude" or "claude-code" => "claude",
            "agy" or "antigravity" or "antigravity-cli" => "antigravity",
            "grok" or "grok-build" or "grokbuild" => "grok-build",
            "codex" or "openai-codex" => "codex",
            var other when !string.IsNullOrWhiteSpace(other) => other,
            _ => "claude"
        };

    public static string ToDisplayName(string? raw) =>
        NormalizeWireKey(raw) switch
        {
            "claude" => "Claude",
            "antigravity" => "Antigravity",
            "grok-build" => "Grok Build",
            "codex" => "Codex",
            var other => other
        };

    public static bool TryToAgentType(string? raw, out AgentType agentType)
    {
        switch (NormalizeWireKey(raw))
        {
            case "claude":
                agentType = AgentType.Claude;
                return true;
            case "antigravity":
                agentType = AgentType.Agy;
                return true;
            case "grok-build":
                agentType = AgentType.Grok;
                return true;
            case "codex":
                agentType = AgentType.Codex;
                return true;
            default:
                return AgentTypeMetadata.TryParseAgentType(raw, out agentType);
        }
    }

    public static string FromAgentType(AgentType agentType) => agentType switch
    {
        AgentType.Claude => "claude",
        AgentType.Agy => "antigravity",
        AgentType.Grok => "grok-build",
        AgentType.Codex => "codex",
        _ => AgentTypeMetadata.ToBadgeText(agentType)
    };

    /// <summary>
    /// Builds an interactive launch command for a handoff agent terminal that starts the agent
    /// with an initial instruction pointing at <paramref name="handoffFilePath"/>.
    /// </summary>
    public static string? BuildHandoffLaunchCommand(AgentType agentType, string handoffFilePath)
    {
        if (string.IsNullOrWhiteSpace(handoffFilePath) || handoffFilePath.Any(char.IsControl))
        {
            return null;
        }

        var prompt = $"Pylon 비서봇 핸드오프 작업입니다. 먼저 이 파일을 읽고 지시에 따라 진행하세요: {handoffFilePath}";
        var quoted = "'" + prompt.Replace("'", "''") + "'";
        return agentType switch
        {
            AgentType.Claude => $"claude {quoted}",
            AgentType.Codex => $"codex {quoted}",
            AgentType.Agy => $"agy {quoted}",
            AgentType.Grok => $"grok {quoted}",
            _ => null
        };
    }

    public static IReadOnlyList<string> DefaultNextTargets(string? currentAgentType)
    {
        var current = NormalizeWireKey(currentAgentType);
        string[] all = ["claude", "antigravity", "grok-build", "codex"];
        return all.Where(a => !string.Equals(a, current, StringComparison.OrdinalIgnoreCase)).ToList();
    }
}

/// <summary>
/// Builds structured markdown handoff context when delegating follow-up work to another agent.
/// </summary>
public static class DelegationHandoffFormatter
{
    public static string FormatMarkdown(
        DelegationItem source,
        string targetAgent,
        string? customInstruction = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Pylon 위임 핸드오프 · {source.Title}");
        sb.AppendLine();
        sb.AppendLine($"- **위임 ID**: `{source.DelegationId}`");
        sb.AppendLine($"- **레포지토리**: `{source.Repo}`");
        sb.AppendLine($"- **이전 담당 에이전트**: {DelegationAgentNames.ToDisplayName(source.AgentType)} (`{source.SessionId}`)");
        sb.AppendLine($"- **인수 에이전트**: {DelegationAgentNames.ToDisplayName(targetAgent)}");
        if (source.CiPassed.HasValue)
        {
            sb.AppendLine($"- **CI 상태**: {(source.CiPassed.Value ? "통과" : "실패/미통과")}");
        }

        sb.AppendLine();
        sb.AppendLine("## 비서 핵심 결론");
        sb.AppendLine(string.IsNullOrWhiteSpace(source.ReportSummary) ? source.SpeechBubble : source.ReportSummary);

        if (!string.IsNullOrWhiteSpace(source.ReportContext))
        {
            sb.AppendLine();
            sb.AppendLine(source.ReportContext.Trim());
        }

        if (source.SafeFindings.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## 발견된 이슈 (Findings)");
            foreach (var f in source.SafeFindings)
            {
                var tag = string.IsNullOrWhiteSpace(f.ImpactTag) ? string.Empty : $" · {f.ImpactTag}";
                sb.AppendLine($"- **[{f.Id}] {f.Title}** (`{f.Severity}`{tag})");
                if (!string.IsNullOrWhiteSpace(f.Detail))
                {
                    sb.AppendLine($"  - {f.Detail}");
                }
            }
        }

        sb.AppendLine();
        sb.AppendLine("## 후속 지시");
        var instruction = !string.IsNullOrWhiteSpace(customInstruction)
            ? customInstruction.Trim()
            : !string.IsNullOrWhiteSpace(source.RecommendedAction?.Prompt)
                ? source.RecommendedAction.Prompt.Trim()
                : "위 요약과 발견된 이슈를 검토하고 후속 수정을 진행해 주세요.";
        sb.AppendLine(instruction);

        return sb.ToString().TrimEnd() + Environment.NewLine;
    }

    public static string WriteHandoffFile(
        DelegationItem source,
        string targetAgent,
        string? customInstruction = null,
        string? handoffsDirectory = null)
    {
        var dir = string.IsNullOrWhiteSpace(handoffsDirectory)
            ? Pylon.Core.Services.PylonPaths.DefaultDelegationHandoffsDirectory
            : handoffsDirectory;
        Directory.CreateDirectory(dir);
        var safeId = Pylon.Core.Services.PylonPaths.BuildSafeAsciiSegment(source.DelegationId, "del");
        var safeTarget = Pylon.Core.Services.PylonPaths.BuildSafeAsciiSegment(targetAgent, "agent");
        var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff");
        var unique = Guid.NewGuid().ToString("N")[..6];
        var filePath = Path.Combine(dir, $"{safeId}-{safeTarget}-{stamp}-{unique}.md");
        File.WriteAllText(filePath, FormatMarkdown(source, targetAgent, customInstruction), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return filePath;
    }
}

/// <summary>
/// Built-in sample scenario matching the product specification for interactive UX preview
/// when no live delegations exist yet.
/// </summary>
public static class DelegationSampleSeed
{
    public static DelegationBoardState CreateSampleBoard(DateTimeOffset? now = null)
    {
        var ts = now ?? DateTimeOffset.UtcNow;
        return new DelegationBoardState(
            DelegationBoardState.CurrentSchemaVersion,
            DelegationBoardState.DefaultAssistantName,
            ts,
            [
                new DelegationItem(
                    DelegationId: "del_20261226_01",
                    Title: "PR #41 리뷰",
                    Repo: "pylon",
                    AgentType: "claude",
                    SessionId: "tab-claude-041",
                    Status: DelegationStatus.WaitingDecision,
                    Progress: 100,
                    CiPassed: true,
                    SpeechBubble: "PR #41 리뷰 끝! Medium 2건 어떡할까요?",
                    ReportSummary: "High 버그 없음 — Medium 2건 이어서 수정할까요?",
                    ReportContext: "Claude가 PR #41 리뷰를 마쳤습니다. 아래 두 건은 리뷰를 진행한 같은 세션에 맥락이 남아 있어, 이어서 맡기는 편이 가장 빠릅니다.",
                    Findings:
                    [
                        new DelegationFinding(
                            "01",
                            "LoadPreviousSession 배너 불일치",
                            "이전 세션을 불러올 때 배너가 실제 상태와 다르게 표시됩니다",
                            "medium",
                            "세션 복원 · UI"),
                        new DelegationFinding(
                            "02",
                            "Dismiss 파일 잠금 시 메모 삭제 위험",
                            "파일이 잠긴 상태에서 닫으면 메모가 지워질 수 있습니다",
                            "medium",
                            "데이터 손실 위험")
                    ],
                    RecommendedAction: new DelegationRecommendedAction(
                        DelegationActionType.ReuseSession,
                        "같은 Claude 세션에 수정 지시",
                        "위 Medium 2건(LoadPreviousSession 배너, Dismiss 파일 잠금)을 현재 세션에서 이어서 수정해줘."),
                    NextTargets: ["antigravity", "grok-build"],
                    CreatedAt: ts.AddMinutes(-18),
                    UpdatedAt: ts.AddMinutes(-4),
                    ReportedAt: ts.AddMinutes(-4)),
                new DelegationItem(
                    DelegationId: "del_20261226_02",
                    Title: "WSS 전송 계층",
                    Repo: "pylon",
                    AgentType: "antigravity",
                    SessionId: "tab-agy-002",
                    Status: DelegationStatus.Running,
                    Progress: 68,
                    CiPassed: null,
                    SpeechBubble: "WSS 핸드셰이크 테스트 작성 중...",
                    ReportSummary: "WSS 전송 계층 구현 및 핸드셰이크 테스트 작성 중입니다.",
                    ReportContext: "코어 프레임 인코딩 구현을 마치고 단위 테스트 커버리지를 보강하고 있습니다.",
                    Findings: [],
                    RecommendedAction: null,
                    NextTargets: ["claude", "grok-build"],
                    CreatedAt: ts.AddMinutes(-11),
                    UpdatedAt: ts.AddSeconds(-35)),
                new DelegationItem(
                    DelegationId: "del_20261226_03",
                    Title: "PR #39 후속",
                    Repo: "pylon",
                    AgentType: "grok-build",
                    SessionId: "tab-grok-039",
                    Status: DelegationStatus.Done,
                    Progress: 100,
                    CiPassed: true,
                    SpeechBubble: "PR #39 후속 반영 완료",
                    ReportSummary: "PR #39 리뷰 지적 사항 반영 및 1313개 테스트 통과 완료.",
                    ReportContext: "모든 CI 체크가 통과해 머지 준비가 끝났습니다.",
                    Findings: [],
                    CompletionLabel: "PR #39 완료",
                    CreatedAt: ts.AddHours(-3),
                    UpdatedAt: ts.AddMinutes(-45)),
                new DelegationItem(
                    DelegationId: "del_20261226_04",
                    Title: "새 탭 전환",
                    Repo: "pylon",
                    AgentType: "grok-build",
                    SessionId: "tab-grok-040",
                    Status: DelegationStatus.Done,
                    Progress: 100,
                    CiPassed: true,
                    SpeechBubble: "새 탭 전환 main 머지 완료",
                    ReportSummary: "새 탭 전환 구현 및 main 브랜치 머지를 완료했습니다.",
                    Findings: [],
                    CompletionLabel: "새 탭 머지 완료",
                    CreatedAt: ts.AddHours(-5),
                    UpdatedAt: ts.AddHours(-1))
            ]);
    }
}
