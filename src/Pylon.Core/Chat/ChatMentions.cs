using System.Text;
using Pylon.Core.Domain;
using Pylon.Core.Scratch;

namespace Pylon.Core.Chat;

public static class ChatMentionKinds
{
    public const string Scratch = "scratch";
    public const string Agent = "agent";
    public const string Workspace = "workspace";
}

/// <summary>One item shown in the ChatMode '@' autocomplete menu.</summary>
public sealed record ChatMentionOption(
    string Kind,
    string Id,
    string Label,
    string Detail,
    string? Path = null,
    string? AgentKey = null,
    string? AgentLabel = null,
    string? OpenChatTabKey = null,
    bool IsWorktree = false,
    string? BranchName = null);

/// <summary>One '@' mention selected by the user in the Chat composer.</summary>
public sealed record ChatMentionSelection(
    string Kind,
    string Id,
    string Label,
    string? Path = null,
    string? Mode = null);

public sealed record ChatForwardedTarget(
    string TabKey,
    string Title,
    string Label,
    string AgentLabel,
    string Path);

public sealed record ChatGuestExchange(
    string GuestId,
    string Label,
    string Question,
    string Answer);

/// <summary>Describes a read-only 1-turn inline guest call inside an existing Chat tab.</summary>
public sealed record ChatGuestRequest(
    string Kind,
    string Label,
    AgentType Agent,
    string WorkingDirectory,
    string DisplayText,
    string PromptText,
    string? ScratchFolderPath = null);

public sealed record ChatMentionDispatchResult(
    bool Ok,
    string? Message = null,
    string? Kind = null);

public static class ChatMentionPromptBuilder
{
    public const int MaxGuestBridgeChars = 1600;
    public const int MaxRecentContextChars = 2400;

    public static string BuildPathReferenceBlock(IReadOnlyList<ChatMentionOption> references)
    {
        if (references.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        sb.AppendLine("[Pylon @작업공간 참조]");
        sb.AppendLine("사용자가 아래 작업공간 경로를 명시적으로 참조했습니다. 필요한 파일은 해당 경로에서 직접 읽으세요.");
        foreach (var item in references)
        {
            if (string.IsNullOrWhiteSpace(item.Path))
            {
                continue;
            }

            sb.Append("- ").Append(item.Label);
            if (!string.IsNullOrWhiteSpace(item.BranchName))
            {
                sb.Append(" (branch: ").Append(item.BranchName).Append(')');
            }

            sb.Append(": ").AppendLine(item.Path);
        }

        return sb.ToString().TrimEnd();
    }

    public static string AppendPathReferences(string prompt, string? referenceBlock)
    {
        var trimmed = (prompt ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(referenceBlock))
        {
            return trimmed;
        }

        return string.IsNullOrEmpty(trimmed)
            ? referenceBlock.Trim()
            : trimmed + Environment.NewLine + Environment.NewLine + referenceBlock.Trim();
    }

    public static string BuildForwardMessage(string sourceTitle, string body, string? pathReferenceBlock = null)
    {
        var sb = new StringBuilder();
        sb.Append("[Pylon @전달 · 출처: ").Append(sourceTitle.Trim()).AppendLine("]");
        sb.AppendLine(body.Trim());
        if (!string.IsNullOrWhiteSpace(pathReferenceBlock))
        {
            sb.AppendLine();
            sb.AppendLine(pathReferenceBlock.Trim());
        }

        return sb.ToString().TrimEnd();
    }

    public static string BuildGuestPrompt(
        string kind,
        string label,
        string userRequest,
        string? scratchFolderPath,
        string? recentContext,
        string? handoffPath,
        string? pathReferenceBlock)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[Pylon @게스트 1턴 호출 · 읽기 전용]");
        sb.AppendLine("현재 진행 중인 대화에 게스트로 초대되어 1턴 답변합니다. 파일을 수정하거나 파괴적인 명령을 실행하지 말고, 분석·검토·조언만 간결하게 답하세요.");

        if (string.Equals(kind, ChatMentionKinds.Scratch, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(scratchFolderPath))
        {
            sb.AppendLine();
            sb.Append("낙서장 봇 이름: ").AppendLine(label);
            sb.Append("낙서장 폴더: ").AppendLine(scratchFolderPath);
            var scratchCtx = ScratchContext.BuildSessionStartContext(scratchFolderPath, isResume: false);
            if (!string.IsNullOrWhiteSpace(scratchCtx))
            {
                sb.AppendLine();
                sb.AppendLine(scratchCtx);
            }
        }
        else
        {
            sb.Append("호출된 에이전트: ").AppendLine(label);
        }

        if (!string.IsNullOrWhiteSpace(recentContext))
        {
            sb.AppendLine();
            sb.AppendLine("## 현재 대화 최근 맥락");
            sb.AppendLine(recentContext.Trim());
        }

        if (!string.IsNullOrWhiteSpace(handoffPath))
        {
            sb.AppendLine();
            sb.Append("전체 대화 스냅샷(필요 시 읽기): ").AppendLine(handoffPath);
        }

        if (!string.IsNullOrWhiteSpace(pathReferenceBlock))
        {
            sb.AppendLine();
            sb.AppendLine(pathReferenceBlock.Trim());
        }

        sb.AppendLine();
        sb.AppendLine("## 사용자 요청");
        sb.AppendLine(userRequest.Trim());
        return sb.ToString().TrimEnd();
    }

    public static string PrependGuestBridge(string userPrompt, IReadOnlyList<ChatGuestExchange> exchanges)
    {
        if (exchanges.Count == 0)
        {
            return userPrompt;
        }

        var sb = new StringBuilder();
        sb.AppendLine("[대화 중 @게스트 응답 참고]");
        foreach (var ex in exchanges)
        {
            var answer = ex.Answer.Trim();
            if (answer.Length > MaxGuestBridgeChars)
            {
                answer = answer[..MaxGuestBridgeChars].TrimEnd() + "\n…";
            }

            sb.Append("- 사용자 → @").Append(ex.Label).Append(": ").AppendLine(SingleLine(ex.Question, 240));
            sb.Append("- @").Append(ex.Label).AppendLine(" 응답:");
            sb.AppendLine(answer);
            sb.AppendLine();
        }

        sb.AppendLine("[현재 사용자 메시지]");
        sb.Append(userPrompt.Trim());
        return sb.ToString().TrimEnd();
    }

    private static string SingleLine(string text, int maxChars)
    {
        var compact = (text ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
        return compact.Length <= maxChars ? compact : compact[..maxChars] + "…";
    }
}
