using System.Text;
using Pylon.Core.Services;

namespace Pylon.Core.Chat;

/// <summary>
/// Chat 대화를 파일로 남기고, 받는 쪽에는 그 파일을 가리키는 짧은 안내만 보낸다.
/// </summary>
public static class ClaudeChatHandoff
{
    public static string DefaultDirectory =>
        Path.Combine(PylonPaths.UserRootDirectory, "chats", "handoffs");

    public static string Write(
        string directory,
        string markdown,
        string? sourceTitle = null,
        string? workingDirectory = null,
        string? conversationId = null)
    {
        Directory.CreateDirectory(directory);
        var stamp = DateTimeOffset.Now.ToString("yyyyMMddHHmmssfff");
        var id = string.IsNullOrWhiteSpace(conversationId) ? "main" : PylonPaths.BuildSafeAsciiSegment(conversationId, "chat");
        var path = Path.Combine(directory, $"{stamp}-{id}.md");

        var sb = new StringBuilder();
        sb.AppendLine("# Pylon Chat Handoff");
        sb.AppendLine();
        if (!string.IsNullOrWhiteSpace(sourceTitle))
        {
            sb.AppendLine($"From: {sourceTitle.Trim()}");
        }

        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            sb.AppendLine($"Folder: {workingDirectory.Trim()}");
        }

        sb.AppendLine($"Conversation: {(string.IsNullOrWhiteSpace(conversationId) ? "main" : conversationId.Trim())}");
        sb.AppendLine();
        sb.Append(markdown.TrimEnd());
        sb.AppendLine();

        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        return path;
    }

    public static string PointerPrompt(string handoffPath) =>
        "[Pylon Chat Handoff]" + Environment.NewLine +
        "다른 Chat에서 작업을 넘겼습니다. 먼저 이 파일을 읽고 이어서 진행하세요: " + handoffPath;
}
