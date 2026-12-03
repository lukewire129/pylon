using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AgentIde.Core.Core.Domain;

namespace AgentIde.Core.Core.Services;

public interface IAppStateStore
{
    string StateFilePath { get; }
    AppPersistedState? Load();
    void Save(AppPersistedState state);
}

public interface IBotSessionStore
{
    string GetSessionFilePath(BotModel bot);
    BotSessionState? Load(BotModel bot);
    void Save(BotModel bot, BotSessionState state);
}

public sealed class JsonAppStateStore : IAppStateStore
{
    private const string LegacyTicketsKey = "jobs";
    private const string LegacyTicketIdKey = "jobId";
    private const string LegacyLastSelectedTicketIdKey = "lastSelectedJobId";
    private const string LegacySelectedTicketIdKey = "selectedJobId";
    private const string LegacyTicketGraphKind = "jobGraph";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly object _sync = new();

    public string StateFilePath { get; }

    public JsonAppStateStore(string? stateFilePath = null)
    {
        if (!string.IsNullOrWhiteSpace(stateFilePath))
        {
            StateFilePath = Path.GetFullPath(stateFilePath.Trim());
            return;
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        StateFilePath = Path.Combine(userProfile, ".agentide", "state.json");
    }

    public AppPersistedState? Load()
    {
        lock (_sync)
        {
            if (!File.Exists(StateFilePath))
            {
                return null;
            }

            try
            {
                var json = File.ReadAllText(StateFilePath, Encoding.UTF8);
                var node = JsonNode.Parse(json);
                if (node is JsonObject root)
                {
                    MigrateLegacySchema(root);
                    return root.Deserialize<AppPersistedState>(JsonOptions);
                }

                return JsonSerializer.Deserialize<AppPersistedState>(json, JsonOptions);
            }
            catch
            {
                return null;
            }
        }
    }

    // Automatically migrates pre-Ticket state.json payloads in memory; subsequent Save writes the new Ticket schema.
    private static void MigrateLegacySchema(JsonObject root)
    {
        MigratePropertyIfMissing(root, "tickets", LegacyTicketsKey);

        MigrateArrayItems(root, "bots", item =>
        {
            if (!TryGetPropertyCaseInsensitive(item, "isChief", out _, out _))
            {
                var isChiefId = TryGetPropertyCaseInsensitive(item, "id", out _, out var idNode) &&
                    idNode is JsonValue idVal &&
                    idVal.TryGetValue<string>(out var idStr) &&
                    string.Equals(idStr, DefaultBotIds.Chief, StringComparison.OrdinalIgnoreCase);
                item["isChief"] = isChiefId;
            }
        });

        if (!TryGetPropertyCaseInsensitive(root, "workflowRules", out _, out var rulesNode) || rulesNode is null)
        {
            root["workflowRules"] = new JsonArray();
        }

        MigrateArrayItems(root, "worktrees", item =>
        {
            MigratePropertyIfMissing(item, "ticketId", LegacyTicketIdKey);
            MigrateLegacyWorktreePrimaryBot(item);
        });

        MigrateArrayItems(root, "subtasks", item =>
        {
            MigratePropertyIfMissing(item, "ticketId", LegacyTicketIdKey);
        });

        // Strip legacy removed collections cleanly on load.
        if (TryGetPropertyCaseInsensitive(root, "a2AEvents", out var a2aKey, out _))
        {
            root.Remove(a2aKey);
        }

        if (TryGetPropertyCaseInsensitive(root, "botProposals", out var propKey, out _))
        {
            root.Remove(propKey);
        }

        if (TryGetPropertyCaseInsensitive(root, "ui", out _, out var uiNode) && uiNode is JsonObject uiObj)
        {
            MigratePropertyIfMissing(
                uiObj,
                "lastSelectedTicketId",
                "selectedTicketId",
                LegacyLastSelectedTicketIdKey,
                LegacySelectedTicketIdKey);

            MigrateArrayItems(uiObj, "openTabs", tab =>
            {
                MigratePropertyIfMissing(tab, "ticketId", LegacyTicketIdKey);

                if (TryGetPropertyCaseInsensitive(tab, "kind", out var kindKey, out var kindNode) &&
                    kindNode is JsonValue kindVal &&
                    kindVal.TryGetValue<string>(out var kindStr) &&
                    string.Equals(kindStr, LegacyTicketGraphKind, StringComparison.OrdinalIgnoreCase))
                {
                    tab[kindKey] = "ticketGraph";
                }
            });
        }
    }

    private static void MigrateLegacyWorktreePrimaryBot(JsonObject item)
    {
        var hasAssigned = TryGetPropertyCaseInsensitive(item, "assignedBotId", out _, out var assignedNode) &&
            assignedNode is JsonValue assignedVal &&
            assignedVal.TryGetValue<string>(out var assignedStr) &&
            !string.IsNullOrWhiteSpace(assignedStr);

        if (TryGetPropertyCaseInsensitive(item, "participantBotIds", out var existingKey, out var existingValue))
        {
            if (!hasAssigned && existingValue is JsonArray array)
            {
                foreach (var elem in array)
                {
                    if (elem is JsonValue v && v.TryGetValue<string>(out var candidate) && !string.IsNullOrWhiteSpace(candidate))
                    {
                        item["assignedBotId"] = candidate.Trim();
                        break;
                    }
                }
            }

            if (!string.IsNullOrEmpty(existingKey))
            {
                item.Remove(existingKey);
            }
        }
    }

    private static void MigrateArrayItems(JsonObject parent, string arrayPropertyName, Action<JsonObject> migrateItem)
    {
        if (!TryGetPropertyCaseInsensitive(parent, arrayPropertyName, out _, out var node) ||
            node is not JsonArray array)
        {
            return;
        }

        foreach (var element in array)
        {
            if (element is JsonObject item)
            {
                migrateItem(item);
            }
        }
    }

    private static void MigratePropertyIfMissing(JsonObject obj, string targetName, params string[] legacyNames)
    {
        var hasTargetValue = TryGetPropertyCaseInsensitive(obj, targetName, out var existingTargetKey, out var existingTargetValue) &&
            existingTargetValue is not null;

        if (!hasTargetValue)
        {
            foreach (var legacyName in legacyNames)
            {
                if (!TryGetPropertyCaseInsensitive(obj, legacyName, out var matchedKey, out var legacyValue))
                {
                    continue;
                }

                obj.Remove(matchedKey);
                if (!string.IsNullOrEmpty(existingTargetKey))
                {
                    obj.Remove(existingTargetKey);
                }

                obj[targetName] = legacyValue;
                break;
            }
        }

        foreach (var legacyName in legacyNames)
        {
            if (TryGetPropertyCaseInsensitive(obj, legacyName, out var leftoverKey, out _))
            {
                obj.Remove(leftoverKey);
            }
        }
    }

    private static bool TryGetPropertyCaseInsensitive(
        JsonObject obj,
        string propertyName,
        out string matchedKey,
        out JsonNode? value)
    {
        foreach (var kvp in obj)
        {
            if (string.Equals(kvp.Key, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                matchedKey = kvp.Key;
                value = kvp.Value;
                return true;
            }
        }

        matchedKey = string.Empty;
        value = null;
        return false;
    }

    public void Save(AppPersistedState state)
    {
        lock (_sync)
        {
            var directory = Path.GetDirectoryName(StateFilePath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var json = JsonSerializer.Serialize(state, JsonOptions);
            AtomicFileWriter.WriteAllText(StateFilePath, json);
        }
    }
}

public sealed class BotSessionStore : IBotSessionStore
{
    public const string SessionFileName = "session.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly object _sync = new();
    private readonly IBotHarnessService _botHarnessService;

    public BotSessionStore(IBotHarnessService? botHarnessService = null)
    {
        _botHarnessService = botHarnessService ?? new BotHarnessService();
    }

    public string GetSessionFilePath(BotModel bot)
    {
        var harnessDir = string.IsNullOrWhiteSpace(bot.HarnessPath)
            ? _botHarnessService.GetDefaultHarnessPath(bot.Name)
            : Path.GetFullPath(bot.HarnessPath.Trim());

        return Path.Combine(harnessDir, SessionFileName);
    }

    public BotSessionState? Load(BotModel bot)
    {
        var path = GetSessionFilePath(bot);
        lock (_sync)
        {
            if (!File.Exists(path))
            {
                return null;
            }

            try
            {
                var json = File.ReadAllText(path, Encoding.UTF8);
                return JsonSerializer.Deserialize<BotSessionState>(json, JsonOptions);
            }
            catch
            {
                return null;
            }
        }
    }

    public void Save(BotModel bot, BotSessionState state)
    {
        var path = GetSessionFilePath(bot);
        lock (_sync)
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var json = JsonSerializer.Serialize(state, JsonOptions);
            AtomicFileWriter.WriteAllText(path, json);
        }
    }
}

internal static class AtomicFileWriter
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    public static void WriteAllText(string targetPath, string content)
    {
        var directory = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, Utf8NoBom))
            {
                writer.Write(content);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, targetPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch
                {
                    // Best-effort cleanup of orphaned temp file.
                }
            }
        }
    }
}
