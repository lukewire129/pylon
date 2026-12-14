using System.Text.Json;

namespace Pylon.Core.Plugins.SessionJournal;

/// <summary>The place a briefing row opens. Taken from the core's summary, not from the card page.</summary>
public sealed record SessionJournalPlace(string? WorktreeId, string? ProjectId, string? SessionId);

/// <summary>
/// Opens a briefing row. The page only sends an id. The worktree or project id is read from the
/// authoritative summary the core wrote, so a plugin cannot aim the navigation at a different place
/// by editing its own items.json.
/// </summary>
public static class SessionJournalNavigation
{
    public static Action<SessionJournalPlace>? Open { get; set; }

    public static bool TryOpen(string? itemId, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(itemId))
        {
            error = "어떤 세션인지 알 수 없습니다.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(SessionJournalStore.ConfiguredStateFile))
        {
            error = "세션 요약을 찾을 수 없습니다.";
            return false;
        }

        var place = Find(SessionJournalStore.ConfiguredStateFile, itemId.Trim());
        if (place is null)
        {
            error = "그 세션을 요약에서 찾지 못했습니다. 목록이 갱신되었을 수 있습니다.";
            return false;
        }

        if (Open is null)
        {
            error = "세션을 여는 기능은 Pylon 앱에서만 동작합니다.";
            return false;
        }

        Open(place);
        return true;
    }

    public static SessionJournalPlace? Find(string stateFilePath, string itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId) || itemId.Contains('/') || itemId.Contains('\\') || itemId.Contains("..", StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            var path = SessionJournalPaths.AuthoritativeSummary(stateFilePath);
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > SessionJournalSchema.MaxFileBytes)
            {
                return null;
            }

            var json = File.ReadAllText(path);
            if (!SessionJournalSchema.TryValidate(json, out _))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("sessions", out var sessions) || sessions.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            foreach (var session in sessions.EnumerateArray())
            {
                if (!session.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                if (!string.Equals(idEl.GetString(), itemId, StringComparison.Ordinal))
                {
                    continue;
                }

                var worktreeId = Optional(session, "worktreeId");
                var projectId = Optional(session, "projectId");
                if (worktreeId is null && projectId is null)
                {
                    return null;
                }

                return new SessionJournalPlace(worktreeId, projectId, Optional(session, "sessionId"));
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
