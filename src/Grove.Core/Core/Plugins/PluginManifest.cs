using System.Text.Json;
using System.Text.RegularExpressions;

namespace Grove.Core.Core.Plugins;

public sealed record PluginRunSpec(string Command, IReadOnlyList<string> Args);

public sealed record PluginCardSpec(string Title, string Entry);

/// <summary>
/// plugin.json of a Grove plugin. Plugins are out-of-process Node programs: Grove only starts/stops them.
/// </summary>
public sealed record PluginManifest(
    string Id,
    string Name,
    string Version,
    string Description,
    PluginRunSpec Run,
    int MinNodeMajor,
    PluginCardSpec? Card);

public sealed record PluginManifestParseResult(PluginManifest? Manifest, string? Error)
{
    public bool IsValid => Manifest is not null;
}

public static partial class PluginManifestParser
{
    public const string FileName = "plugin.json";
    public const int DefaultMinNodeMajor = 22;

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,39}$", RegexOptions.Compiled)]
    private static partial Regex IdRegex();

    [GeneratedRegex(@"\d+", RegexOptions.Compiled)]
    private static partial Regex DigitsRegex();

    /// <summary>
    /// Reads and validates &lt;pluginDir&gt;/plugin.json. The folder name must equal the plugin id, and the
    /// run command is restricted to "node" with a script that stays inside the plugin folder.
    /// </summary>
    public static PluginManifestParseResult ParseFile(string pluginDir)
    {
        var path = Path.Combine(pluginDir, FileName);
        if (!File.Exists(path))
        {
            return new(null, $"{FileName} 파일이 없습니다.");
        }

        try
        {
            return Parse(File.ReadAllText(path), pluginDir);
        }
        catch (Exception ex)
        {
            return new(null, $"{FileName}을(를) 읽을 수 없습니다: {ex.Message}");
        }
    }

    public static PluginManifestParseResult Parse(string json, string pluginDir)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        }
        catch (JsonException ex)
        {
            return new(null, $"{FileName} 형식 오류: {ex.Message}");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new(null, $"{FileName}의 최상위는 객체여야 합니다.");
            }

            var id = GetString(root, "id");
            if (id is null || !IdRegex().IsMatch(id))
            {
                return new(null, "id는 영문 소문자, 숫자, '-'만 사용할 수 있습니다. (최대 40자)");
            }

            var folderName = Path.GetFileName(Path.TrimEndingDirectorySeparator(pluginDir));
            if (!string.Equals(folderName, id, StringComparison.Ordinal))
            {
                return new(null, $"폴더 이름('{folderName}')과 id('{id}')가 같아야 합니다.");
            }

            var name = GetString(root, "name");
            if (string.IsNullOrWhiteSpace(name))
            {
                name = id;
            }

            if (!root.TryGetProperty("run", out var run) || run.ValueKind != JsonValueKind.Object)
            {
                return new(null, "run 항목이 필요합니다.");
            }

            var command = GetString(run, "command");
            if (!string.Equals(command, "node", StringComparison.OrdinalIgnoreCase))
            {
                return new(null, "run.command는 'node'만 지원합니다.");
            }

            var args = new List<string>();
            if (run.TryGetProperty("args", out var argsEl) && argsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in argsEl.EnumerateArray())
                {
                    if (a.ValueKind != JsonValueKind.String)
                    {
                        return new(null, "run.args는 문자열 배열이어야 합니다.");
                    }

                    args.Add(a.GetString()!);
                }
            }

            if (args.Count == 0 || string.IsNullOrWhiteSpace(args[0]) || args[0].StartsWith('-'))
            {
                return new(null, "run.args[0]에 실행할 스크립트 경로가 필요합니다.");
            }

            if (!IsInsideDirectory(pluginDir, args[0]))
            {
                return new(null, "실행 스크립트는 플러그인 폴더 안에 있어야 합니다.");
            }

            var minNode = DefaultMinNodeMajor;
            if (root.TryGetProperty("requires", out var req) && req.ValueKind == JsonValueKind.Object)
            {
                var nodeReq = GetString(req, "node");
                if (nodeReq is not null && DigitsRegex().Match(nodeReq) is { Success: true } m && int.TryParse(m.Value, out var major))
                {
                    minNode = Math.Max(major, 1);
                }
            }

            PluginCardSpec? card = null;
            if (root.TryGetProperty("card", out var cardEl) && cardEl.ValueKind == JsonValueKind.Object)
            {
                var entry = GetString(cardEl, "entry");
                if (string.IsNullOrWhiteSpace(entry) || !IsInsideDirectory(pluginDir, entry))
                {
                    return new(null, "card.entry는 플러그인 폴더 안의 파일이어야 합니다.");
                }

                card = new PluginCardSpec(GetString(cardEl, "title") ?? name, entry);
            }

            return new(
                new PluginManifest(
                    id,
                    name,
                    GetString(root, "version") ?? "0.0.0",
                    GetString(root, "description") ?? string.Empty,
                    new PluginRunSpec("node", args),
                    minNode,
                    card),
                null);
        }
    }

    public static bool IsInsideDirectory(string directory, string relativePath)
    {
        try
        {
            if (Path.IsPathRooted(relativePath))
            {
                return false;
            }

            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)) + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(Path.Combine(directory, relativePath));
            return full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string? GetString(JsonElement element, string property)
        => element.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
