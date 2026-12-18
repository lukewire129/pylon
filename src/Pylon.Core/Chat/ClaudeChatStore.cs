using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Pylon.Core.Services;

namespace Pylon.Core.Chat;

public sealed record ClaudeChatSnapshot(string? SessionId, string? PermissionMode, List<JsonObject> Events, string? Model = null)
{
    public static ClaudeChatSnapshot Empty => new(null, null, new List<JsonObject>());
}

/// <summary>
/// 폴더별 대화 기록(화면 이벤트 + Claude 세션 id + 권한 모드)을 `~/.pylon/chats/` 에 저장한다.
/// 탭을 닫았다 다시 열거나 앱을 다시 켜도 대화가 이어지게 한다. 읽기/쓰기 실패는 대화를 막지 않는다.
/// </summary>
public sealed class ClaudeChatStore
{
    private readonly string _root;
    private readonly object _ioGate = new();

    public ClaudeChatStore(string root)
    {
        _root = root;
    }

    /// <summary>앱이 쓰는 저장소. 테스트는 임시 폴더 저장소로 바꿔 끼운다.</summary>
    public static ClaudeChatStore Default { get; set; } = new(Path.Combine(PylonPaths.UserRootDirectory, "chats"));

    public string RootDirectory => _root;

    public string HandoffsDirectory => Path.Combine(_root, "handoffs");

    public string PathFor(string workingDirectory, string? conversationId = null)
    {
        var key = workingDirectory.Trim().TrimEnd('\\', '/').ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(conversationId))
        {
            key += "\n" + conversationId.Trim();
        }

        var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(key)))[..16].ToLowerInvariant();
        return Path.Combine(_root, hash + ".json");
    }

    public ClaudeChatSnapshot Load(string workingDirectory, string? conversationId = null)
    {
        try
        {
            var path = PathFor(workingDirectory, conversationId);
            lock (_ioGate)
            {
                if (!File.Exists(path))
                {
                    return ClaudeChatSnapshot.Empty;
                }

                if (JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) is not JsonObject root)
                {
                    return ClaudeChatSnapshot.Empty;
                }

                var events = new List<JsonObject>();
                if (root["events"] is JsonArray array)
                {
                    foreach (var item in array)
                    {
                        if (item is JsonObject obj)
                        {
                            events.Add((JsonObject)obj.DeepClone());
                        }
                    }
                }

                return new ClaudeChatSnapshot(
                    root["sessionId"]?.GetValue<string>(),
                    root["permissionMode"]?.GetValue<string>(),
                    events,
                    root["model"]?.GetValue<string>());
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or UnauthorizedAccessException)
        {
            return ClaudeChatSnapshot.Empty;
        }
    }

    public void Save(string workingDirectory, ClaudeChatSnapshot snapshot, string? conversationId = null)
    {
        try
        {
            var root = new JsonObject
            {
                ["workingDirectory"] = workingDirectory,
                ["conversationId"] = conversationId,
                ["sessionId"] = snapshot.SessionId,
                ["permissionMode"] = snapshot.PermissionMode,
                ["model"] = snapshot.Model
            };
            var events = new JsonArray();
            foreach (var evt in snapshot.Events)
            {
                events.Add(evt.DeepClone());
            }

            root["events"] = events;

            var path = PathFor(workingDirectory, conversationId);
            lock (_ioGate)
            {
                Directory.CreateDirectory(_root);
                var temp = path + ".tmp";
                File.WriteAllText(temp, root.ToJsonString(), new UTF8Encoding(false));
                File.Move(temp, path, overwrite: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 저장 실패는 대화를 막지 않는다.
        }
    }
}
