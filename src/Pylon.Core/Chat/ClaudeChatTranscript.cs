using System.Text;
using System.Text.Json.Nodes;

namespace Pylon.Core.Chat;

/// <summary>
/// Chat 화면 기록을 사람이 읽을 수 있는 대화와, 보내기/핸드오프에 쓸 마지막 글로 바꾼다.
/// </summary>
public static class ClaudeChatTranscript
{
    public const string SendPrefix = "[Chat에서 보냄]";

    public static string ExportMarkdown(
        IEnumerable<JsonObject> events,
        string? title = null,
        string? workingDirectory = null)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(title))
        {
            sb.AppendLine($"# {title.Trim()}");
            sb.AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            sb.AppendLine($"Folder: {workingDirectory.Trim()}");
            sb.AppendLine();
        }

        string? openRole = null;
        var body = new StringBuilder();

        void Flush()
        {
            if (openRole is null)
            {
                return;
            }

            var text = body.ToString().Trim();
            if (text.Length > 0)
            {
                sb.AppendLine($"## {openRole}");
                sb.AppendLine(text);
                sb.AppendLine();
            }

            openRole = null;
            body.Clear();
        }

        void Append(string role, string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            if (!string.Equals(openRole, role, StringComparison.Ordinal))
            {
                Flush();
                openRole = role;
            }
            else if (body.Length > 0)
            {
                body.AppendLine();
            }

            body.Append(text.Trim());
        }

        var guestLabels = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var evt in events)
        {
            var type = TypeOf(evt);
            switch (type)
            {
                case "userMessage":
                    Flush();
                    Append("User", TextOf(evt));
                    Flush();
                    break;
                case "textDelta":
                case "assistantText":
                    Append("Assistant", TextOf(evt));
                    break;
                case "guestStart":
                    Flush();
                    var gId = evt["id"]?.GetValue<string>() ?? string.Empty;
                    var gLabel = evt["label"]?.GetValue<string>() ?? "Guest";
                    guestLabels[gId] = gLabel;
                    break;
                case "guestDelta":
                    var dId = evt["id"]?.GetValue<string>() ?? string.Empty;
                    var roleLabel = guestLabels.TryGetValue(dId, out var gl) ? $"Guest (@{gl})" : "Guest";
                    Append(roleLabel, TextOf(evt));
                    break;
                case "guestEnd":
                    Flush();
                    break;
                case "toolInput":
                    Flush();
                    var name = evt["name"]?.GetValue<string>();
                    Append("Tool", string.IsNullOrWhiteSpace(name) ? "tool" : name);
                    Flush();
                    break;
            }
        }

        Flush();
        return sb.ToString().TrimEnd() + Environment.NewLine;
    }

    public static string? LastUserText(IEnumerable<JsonObject> events) =>
        LastText(events, "userMessage");

    public static string? LastAssistantText(IEnumerable<JsonObject> events)
    {
        string? last = null;
        foreach (var evt in events)
        {
            var type = TypeOf(evt);
            if (type is "textDelta" or "assistantText")
            {
                var text = TextOf(evt);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    last = text.Trim();
                }
            }
        }

        return last;
    }

    public static string ComposeSendText(string body) =>
        SendPrefix + Environment.NewLine + body.Trim();

    /// <summary>Extracts the tail of the conversation within <paramref name="maxChars"/> for guest context.</summary>
    public static string RecentSummary(IEnumerable<JsonObject> events, int maxChars = 2400)
    {
        var markdown = ExportMarkdown(events).Trim();
        if (markdown.Length <= maxChars)
        {
            return markdown;
        }

        return "…\n" + markdown[^maxChars..].TrimStart();
    }

    private static string? LastText(IEnumerable<JsonObject> events, string type)
    {
        string? last = null;
        foreach (var evt in events)
        {
            if (TypeOf(evt) == type)
            {
                var text = TextOf(evt);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    last = text.Trim();
                }
            }
        }

        return last;
    }

    private static string TypeOf(JsonObject evt) => evt["type"]?.GetValue<string>() ?? string.Empty;

    private static string TextOf(JsonObject evt) => evt["text"]?.GetValue<string>() ?? string.Empty;
}
