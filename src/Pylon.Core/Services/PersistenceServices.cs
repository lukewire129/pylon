using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Pylon.Core.Domain;

namespace Pylon.Core.Services;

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
    private const string LegacyWorksKey = "jobs";
    private const string LegacyWorkIdKey = "jobId";
    private const string LegacyLastSelectedWorkIdKey = "lastSelectedJobId";
    private const string LegacySelectedWorkIdKey = "selectedJobId";
    private const string LegacyWorkGraphKind = "jobGraph";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly object _sync = new();
    private readonly string _mutexName;

    public string StateFilePath { get; }

    /// <summary>
    /// Set when a save was skipped because the file on disk was written by a newer Pylon
    /// (higher schema version). Writing it with this build's model would drop what it doesn't know.
    /// </summary>
    public int? SkippedSaveForNewerSchemaVersion { get; private set; }

    public JsonAppStateStore(string? stateFilePath = null)
    {
        if (!string.IsNullOrWhiteSpace(stateFilePath))
        {
            StateFilePath = Path.GetFullPath(stateFilePath.Trim());
        }
        else
        {
            StateFilePath = PylonPaths.DefaultStateFilePath;
        }

        _mutexName = BuildStateMutexName(StateFilePath);
    }

    private static string BuildStateMutexName(string path)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToLowerInvariant())))[..16];
        return $"Local\\PylonStateStore_{hash}";
    }

    // requireLock: a read-modify-write must not run unlocked — another process could write between
    // our read and our write and lose its change. On timeout it returns onTimeout instead of running.
    // Plain reads and whole-snapshot saves still run (the write itself is an atomic replace).
    private T WithCrossProcessLock<T>(Func<T> action, bool requireLock = false, T onTimeout = default!)
    {
        lock (_sync)
        {
            using var mutex = new Mutex(initiallyOwned: false, _mutexName);
            var acquired = false;
            try
            {
                try
                {
                    acquired = mutex.WaitOne(TimeSpan.FromSeconds(3));
                }
                catch (AbandonedMutexException)
                {
                    acquired = true;
                }

                if (!acquired && requireLock)
                {
                    return onTimeout;
                }

                return action();
            }
            finally
            {
                if (acquired)
                {
                    try { mutex.ReleaseMutex(); } catch { }
                }
            }
        }
    }

    public bool Update(Func<AppPersistedState, AppPersistedState?> mutator)
    {
        ArgumentNullException.ThrowIfNull(mutator);
        return WithCrossProcessLock(() =>
        {
            var current = LoadUnlocked();
            if (current is null)
            {
                return false;
            }

            var updated = mutator(current);
            if (updated is null)
            {
                return false;
            }

            SaveUnlocked(updated);
            return true;
        }, requireLock: true, onTimeout: false);
    }

    private enum LoadOutcome
    {
        Loaded,
        Missing,
        CorruptQuarantined,
        TransientError
    }

    internal bool SaveOrUpdate(
        Func<AppPersistedState?, AppPersistedState> buildNext,
        bool allowOverwriteUnreadable = false)
    {
        ArgumentNullException.ThrowIfNull(buildNext);
        return WithCrossProcessLock(() =>
        {
            var current = LoadUnlockedWithOutcome(out var outcome);
            if (outcome == LoadOutcome.TransientError)
            {
                return false;
            }

            if (outcome == LoadOutcome.CorruptQuarantined && !allowOverwriteUnreadable)
            {
                return false;
            }

            var next = buildNext(current);
            SaveUnlocked(next);
            return true;
        }, requireLock: true, onTimeout: false);
    }

    public AppPersistedState? Load()
    {
        return WithCrossProcessLock(LoadUnlocked);
    }

    private AppPersistedState? LoadUnlocked() => LoadUnlockedWithOutcome(out _);

    private AppPersistedState? LoadUnlockedWithOutcome(out LoadOutcome outcome)
    {
        var sourcePath = StateFilePath;
        if (!File.Exists(sourcePath))
        {
            outcome = LoadOutcome.Missing;
            return null;
        }

        const int maxAttempts = 5;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                var json = ReadAllTextShared(sourcePath);
                if (string.IsNullOrWhiteSpace(json))
                {
                    if (attempt < maxAttempts - 1)
                    {
                        Thread.Sleep(25);
                        continue;
                    }

                    outcome = LoadOutcome.TransientError;
                    return null;
                }

                var node = JsonNode.Parse(json);
                AppPersistedState? parsed;
                if (node is JsonObject root)
                {
                    MigrateLegacySchema(root);
                    parsed = root.Deserialize<AppPersistedState>(JsonOptions);
                }
                else
                {
                    parsed = JsonSerializer.Deserialize<AppPersistedState>(json, JsonOptions);
                }

                if (parsed is null)
                {
                    QuarantineUnreadableState(sourcePath);
                    outcome = LoadOutcome.CorruptQuarantined;
                    return null;
                }

                outcome = LoadOutcome.Loaded;
                return parsed;
            }
            catch (FileNotFoundException)
            {
                outcome = LoadOutcome.Missing;
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt < maxAttempts - 1)
                {
                    Thread.Sleep(25);
                    continue;
                }

                outcome = LoadOutcome.TransientError;
                return null;
            }
            catch (JsonException) when (attempt < maxAttempts - 1)
            {
                Thread.Sleep(25);
            }
            catch
            {
                // Callers treat null as "no state yet" and write a fresh one over this file.
                // Keep a copy first so an unreadable state.json is never lost to that overwrite.
                QuarantineUnreadableState(sourcePath);
                outcome = LoadOutcome.CorruptQuarantined;
                return null;
            }
        }

        outcome = LoadOutcome.TransientError;
        return null;
    }

    private static string ReadAllTextShared(string path)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    /// <summary>Path of the last copy kept of a state file that could not be read, if any.</summary>
    public string? LastQuarantinedStatePath { get; private set; }

    private void QuarantineUnreadableState(string sourcePath)
    {
        try
        {
            var source = new FileInfo(sourcePath);
            if (!source.Exists || source.Length == 0)
            {
                return;
            }

            var directory = source.DirectoryName ?? ".";
            var baseName = Path.GetFileNameWithoutExtension(source.Name);
            var extension = source.Extension;

            // File.Copy keeps the write time, so an earlier copy of this same file is recognizable:
            // repeated failed loads (this process or the CLI) don't pile up duplicates.
            foreach (var existing in new DirectoryInfo(directory).EnumerateFiles($"{baseName}.corrupt.*{extension}"))
            {
                if (existing.Length == source.Length && existing.LastWriteTimeUtc == source.LastWriteTimeUtc)
                {
                    LastQuarantinedStatePath = existing.FullName;
                    return;
                }
            }

            var target = Path.Combine(directory, $"{baseName}.corrupt.{DateTime.UtcNow:yyyyMMdd-HHmmssfff}{extension}");
            File.Copy(sourcePath, target, overwrite: false);
            LastQuarantinedStatePath = target;
        }
        catch
        {
            // Best effort: failing to keep a copy must not block startup.
        }
    }

    // Automatically migrates pre-Work state.json payloads in memory; subsequent Save writes the new Work schema.
    private static void MigrateLegacySchema(JsonObject root)
    {
        MigratePropertyIfMissing(root, "works", LegacyWorksKey);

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

        MigrateArrayItems(root, "worktrees", item =>
        {
            MigratePropertyIfMissing(item, "workId", LegacyWorkIdKey);
            MigrateLegacyWorktreePrimaryBot(item);
        });

        MigrateArrayItems(root, "subtasks", item =>
        {
            MigratePropertyIfMissing(item, "workId", LegacyWorkIdKey);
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
                "lastSelectedWorkId",
                LegacyLastSelectedWorkIdKey,
                LegacySelectedWorkIdKey);

            MigrateArrayItems(uiObj, "openTabs", tab =>
            {
                MigratePropertyIfMissing(tab, "workId", LegacyWorkIdKey);

                if (TryGetPropertyCaseInsensitive(tab, "kind", out var kindKey, out var kindNode) &&
                    kindNode is JsonValue kindVal &&
                    kindVal.TryGetValue<string>(out var kindStr) &&
                    string.Equals(kindStr, LegacyWorkGraphKind, StringComparison.OrdinalIgnoreCase))
                {
                    tab[kindKey] = "workGraph";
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

    /// <summary>The "schemaVersion" of a state file, or null when the file is missing or unreadable.</summary>
    public static int? ReadSchemaVersion(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(ReadAllTextShared(path));
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                   TryGetPropertyCaseInsensitive(doc.RootElement, "schemaVersion", out var v) &&
                   v.TryGetInt32(out var version)
                ? version
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static bool TryGetPropertyCaseInsensitive(JsonElement obj, string name, out JsonElement value)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    public void Save(AppPersistedState state)
    {
        WithCrossProcessLock(() =>
        {
            SaveUnlocked(state);
            return true;
        }, requireLock: true, onTimeout: false);
    }

    private void SaveUnlocked(AppPersistedState state)
    {
        if (ReadSchemaVersion(StateFilePath) is { } onDisk && onDisk > AppPersistedState.CurrentSchemaVersion)
        {
            SkippedSaveForNewerSchemaVersion = onDisk;
            return;
        }

        var directory = Path.GetDirectoryName(StateFilePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var json = JsonSerializer.Serialize(state, JsonOptions);
        AtomicFileWriter.WriteAllText(StateFilePath, json);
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
    private static readonly int[] ReplaceRetryDelaysMs = [5, 10, 20];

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

            MoveWithRetryOrFallback(tempPath, targetPath, content);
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

    private static void MoveWithRetryOrFallback(string tempPath, string targetPath, string content)
    {
        Exception? lastError = null;
        var deadline = Environment.TickCount64 + 400;
        var ioRetries = 0;
        var spinCount = 0;

        while (true)
        {
            try
            {
                File.Move(tempPath, targetPath, overwrite: true);
                return;
            }
            catch (UnauthorizedAccessException ex) when (OperatingSystem.IsWindows())
            {
                lastError = ex;
                if (IsReadOnlyFile(targetPath) || Environment.TickCount64 >= deadline)
                {
                    break;
                }

                if (spinCount < 32)
                {
                    spinCount++;
                    Thread.Yield();
                }
                else
                {
                    Thread.Sleep(1);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                lastError = ex;
                if (ioRetries >= ReplaceRetryDelaysMs.Length)
                {
                    break;
                }

                Thread.Sleep(ReplaceRetryDelaysMs[ioRetries++]);
            }
        }

        // On Windows, a synchronous reader holding FileShare.ReadWrite (without FileShare.Delete)
        // rejects File.Move(..., overwrite: true) with UnauthorizedAccessException while permitting
        // in-place writes. Hold a mandatory exclusive byte-range lock across Write + SetLength + Flush
        // so concurrent readers get IOException (ERROR_LOCK_VIOLATION) instead of torn JSON.
        if (OperatingSystem.IsWindows() && lastError is UnauthorizedAccessException && File.Exists(targetPath))
        {
            var bytes = Utf8NoBom.GetBytes(content);
            using var stream = new FileStream(targetPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            LockWholeFileWithRetry(stream);
            try
            {
                stream.Write(bytes, 0, bytes.Length);
                if (stream.Length > bytes.Length)
                {
                    stream.SetLength(bytes.Length);
                }

                stream.Flush(flushToDisk: true);
            }
            finally
            {
                stream.Unlock(0, long.MaxValue);
            }
            return;
        }

        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(lastError!).Throw();
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void LockWholeFileWithRetry(FileStream stream)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                stream.Lock(0, long.MaxValue);
                return;
            }
            catch (IOException) when (attempt < 20)
            {
                Thread.Sleep(5);
            }
        }
    }

    private static bool IsReadOnlyFile(string path)
    {
        try
        {
            return File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReadOnly) != 0;
        }
        catch
        {
            return false;
        }
    }
}
