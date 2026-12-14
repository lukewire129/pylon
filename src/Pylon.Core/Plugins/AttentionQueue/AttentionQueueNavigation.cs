using System.Text.Json;

namespace Pylon.Core.Plugins.AttentionQueue;

/// <summary>The place a queue row opens. Taken from the core's summary, not from the card page.</summary>
public sealed record AttentionQueuePlace(string Id, string? WorktreeId, string? ProjectId);

/// <summary>
/// Yes/No question before the queue opens a terminal that is not already there.
/// <see cref="DefaultIsYes"/> is false. A null answer means the host cannot ask, so nothing is launched.
/// </summary>
public sealed record AttentionQueuePrompt(string Title, string Message, bool DefaultIsYes);

public enum AttentionQueueOpenKind
{
    /// <summary>An open terminal tab for that folder was focused. Nothing was launched.</summary>
    Focused,

    /// <summary>A session the terminal daemon was already running was attached. Nothing new was launched.</summary>
    Attached,

    /// <summary>The person answered Yes, and the core opened the workspace the way a sidebar click does.</summary>
    Opened,

    /// <summary>The person answered No, or closed the dialog. No terminal was opened.</summary>
    Declined,

    /// <summary>The id is not in the current summary, or the worktree and project are both gone.</summary>
    Missing,

    /// <summary>The id was not safe, or this host cannot ask before launching.</summary>
    Refused
}

public sealed record AttentionQueueOpenResult(AttentionQueueOpenKind Kind, string Message)
{
    public bool ShowedTerminal => Kind is AttentionQueueOpenKind.Focused
        or AttentionQueueOpenKind.Attached
        or AttentionQueueOpenKind.Opened;
}

public static class AttentionQueueOpenPolicy
{
    /// <summary>
    /// The dialog used only when no terminal is open and none is already running.
    /// Focusing an existing tab does not use this prompt.
    /// </summary>
    public static AttentionQueuePrompt LaunchPrompt(string? placeName)
    {
        var name = AttentionQueueText.DisplayName(placeName, "작업");
        return new AttentionQueuePrompt(
            "터미널 열기",
            $"'{name}'의 터미널이 열려 있지 않습니다.\n새 터미널을 열면 이 작업의 에이전트가 이어질 수 있습니다.\n열까요? 기본은 아니오입니다.",
            DefaultIsYes: false);
    }
}

/// <summary>
/// Opens a queue row. The page only sends an id. The worktree or project id is read from the
/// authoritative summary the core wrote, so a plugin cannot aim the navigation at a different place
/// by editing its own items.json. Opening a new terminal is the shell's job, and it asks first.
/// </summary>
public static class AttentionQueueNavigation
{
    public static Func<AttentionQueuePlace, Task<AttentionQueueOpenResult>>? Open { get; set; }

    public static Action? Refresh { get; set; }

    public static void RequestRefresh() => Refresh?.Invoke();

    public static async Task<AttentionQueueOpenResult> OpenAsync(string? itemId)
    {
        if (!AttentionQueueSchema.IsItemId(itemId))
        {
            return new AttentionQueueOpenResult(
                AttentionQueueOpenKind.Refused,
                "어떤 항목인지 알 수 없습니다.");
        }

        if (string.IsNullOrWhiteSpace(AttentionQueueStore.ConfiguredStateFile))
        {
            return new AttentionQueueOpenResult(
                AttentionQueueOpenKind.Refused,
                "대기 요약을 찾을 수 없습니다.");
        }

        var place = Find(AttentionQueueStore.ConfiguredStateFile, itemId!.Trim());
        if (place is null)
        {
            return new AttentionQueueOpenResult(
                AttentionQueueOpenKind.Missing,
                "그 항목을 요약에서 찾지 못했습니다. 목록이 갱신되었을 수 있습니다.");
        }

        var open = Open;
        if (open is null)
        {
            return new AttentionQueueOpenResult(
                AttentionQueueOpenKind.Refused,
                "대기 항목을 여는 기능은 Pylon 앱에서만 동작합니다.");
        }

        return await open(place);
    }

    public static AttentionQueuePlace? Find(string stateFilePath, string itemId)
    {
        if (!AttentionQueueSchema.IsItemId(itemId))
        {
            return null;
        }

        try
        {
            var path = AttentionQueuePaths.AuthoritativeSummary(stateFilePath);
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > AttentionQueueSchema.MaxFileBytes)
            {
                return null;
            }

            var json = File.ReadAllText(path);
            if (!AttentionQueueSchema.TryValidate(json, out _))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            foreach (var item in items.EnumerateArray())
            {
                if (!item.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                if (!string.Equals(idEl.GetString(), itemId, StringComparison.Ordinal))
                {
                    continue;
                }

                var worktreeId = Optional(item, "worktreeId");
                var projectId = Optional(item, "projectId");
                if (worktreeId is null && projectId is null)
                {
                    return null;
                }

                return new AttentionQueuePlace(itemId, worktreeId, projectId);
            }
        }
        catch (IOException)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }

        return null;
    }

    private static string? Optional(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var text = value.GetString();
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }
}
