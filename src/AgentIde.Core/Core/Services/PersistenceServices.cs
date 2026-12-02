using System.Text;
using System.Text.Json;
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
                return JsonSerializer.Deserialize<AppPersistedState>(json, JsonOptions);
            }
            catch
            {
                return null;
            }
        }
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
