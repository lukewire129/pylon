using System.Text.Json;

namespace Pylon.Core.Plugins.UsageLedger;

/// <summary>The registered place a usage row opens. Taken from the core's index, not from the card page.</summary>
public sealed record UsageLedgerPlaceRef(string? WorktreeId, string? ProjectId);

/// <summary>
/// Opens a usage row. A row is one place, and the page only sends that row's id. The worktree or
/// project id is read from the index the core kept beside state.json, so a plugin cannot aim
/// navigation at a path. Sessions inside a row have no id and cannot be opened on their own.
/// Opening a place selects it. This card does not delete anything, so there is no confirm step.
/// </summary>
public static class UsageLedgerNavigation
{
    public static Action<UsageLedgerPlaceRef>? Open { get; set; }

    public static Action? Refresh { get; set; }

    public static void RequestRefresh() => Refresh?.Invoke();

    public static bool TryOpen(string? itemId, out string? error)
    {
        error = null;
        if (!UsageLedgerSchema.IsId(itemId))
        {
            error = "어떤 사용량인지 알 수 없습니다.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(UsageLedgerStore.ConfiguredStateFile))
        {
            error = "사용량 요약을 찾을 수 없습니다.";
            return false;
        }

        var place = Find(UsageLedgerStore.ConfiguredStateFile, itemId!);
        if (place is null)
        {
            error = "이 사용량은 등록된 작업에 연결되어 있지 않습니다.";
            return false;
        }

        if (Open is null)
        {
            error = "작업을 여는 기능은 Pylon 앱에서만 동작합니다.";
            return false;
        }

        Open(place);
        return true;
    }

    public static UsageLedgerPlaceRef? Find(string stateFilePath, string itemId)
    {
        if (!UsageLedgerSchema.IsId(itemId))
        {
            return null;
        }

        try
        {
            var path = UsageLedgerPaths.IndexFile(stateFilePath);
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > UsageLedgerSchema.MaxFileBytes)
            {
                return null;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("version", out var version) ||
                !version.TryGetInt32(out var versionNumber) ||
                versionNumber != UsageLedgerSchema.Version ||
                !root.TryGetProperty("places", out var places) ||
                places.ValueKind != JsonValueKind.Object ||
                !places.TryGetProperty(itemId, out var entry) ||
                entry.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var projectId = Text(entry, "projectId");
            var worktreeId = Text(entry, "worktreeId");
            if (!UsageLedgerSchema.IsPlaceId(projectId) || (worktreeId is not null && !UsageLedgerSchema.IsPlaceId(worktreeId)))
            {
                return null;
            }

            return new UsageLedgerPlaceRef(worktreeId, projectId);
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
    }

    private static string? Text(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var text = value.GetString();
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }
}
