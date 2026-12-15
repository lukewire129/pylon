using System.Text.Json;
using System.Text.RegularExpressions;

namespace Pylon.Core.Plugins;

public sealed record PluginRunSpec(string Command, IReadOnlyList<string> Args);

public sealed record PluginCardSpec(string Title, string Entry);

public enum PluginConfigFieldType
{
    String,
    Number,
    Select,
    /// <summary>On/off toggle; stored as a JSON boolean.</summary>
    Boolean,
    /// <summary>One value per line; stored as a JSON string array.</summary>
    Lines,
    /// <summary>A list of sub-items the user adds and removes; each item has the fields of <see cref="PluginConfigField.ItemFields"/>. Stored as a JSON array of objects.</summary>
    List
}

/// <summary>One input of the settings form Pylon draws for a plugin. Values end up in &lt;data dir&gt;/config.json.</summary>
public sealed record PluginConfigField(
    string Key,
    string Label,
    string Description,
    PluginConfigFieldType Type,
    IReadOnlyList<string> Options,
    string? Default,
    double? Min,
    bool Required,
    string? ShowWhenKey,
    string? ShowWhenValue,
    /// <summary>Lines field only: the form offers "목록에서 고르기", filled by the plugin's discover script.</summary>
    bool Picker = false,
    /// <summary>List field only: the fields of every item (no nested lists).</summary>
    IReadOnlyList<PluginConfigField>? ItemFields = null,
    /// <summary>List field only: how an item is titled, e.g. "{kind} {host}" (a field key in braces is replaced by its value).</summary>
    string? ItemTitle = null,
    /// <summary>List field only: text of the add button.</summary>
    string? AddLabel = null,
    /// <summary>Not in Pylon's settings form: the plugin's own card page edits it (see "config-save"). Kept as is when the form is saved.</summary>
    bool Hidden = false);

/// <summary>
/// A command-line tool the plugin needs (only allow-listed names, see <see cref="PluginToolChecker"/>).
/// It is required only while config[WhenKey] == WhenValue (always when WhenKey is null).
/// </summary>
public sealed record PluginToolRequirement(string Name, string? WhenKey, string? WhenValue, string? HostConfigKey, string? EachIn = null);

/// <summary>
/// plugin.json of a Pylon plugin. Plugins are out-of-process Node programs: Pylon only starts/stops them.
/// </summary>
public sealed record PluginManifest(
    string Id,
    string Name,
    string Version,
    string Description,
    PluginRunSpec Run,
    int MinNodeMajor,
    PluginCardSpec? Card,
    IReadOnlyList<PluginConfigField>? Config = null,
    IReadOnlyList<PluginToolRequirement>? Tools = null,
    string? Image = null,
    string? Discover = null,
    /// <summary>The "pylon" number of plugin.json: says the file is a Pylon plugin and which manifest format it follows. 0 = not given.</summary>
    int Signature = 0)
{
    public IReadOnlyList<PluginConfigField> ConfigFields => Config ?? [];
    public IReadOnlyList<PluginToolRequirement> ToolRequirements => Tools ?? [];
}

public sealed record PluginManifestParseResult(PluginManifest? Manifest, string? Error)
{
    public bool IsValid => Manifest is not null;
}

public static partial class PluginManifestParser
{
    public const string FileName = "plugin.json";
    public const int DefaultMinNodeMajor = 22;

    /// <summary>The key that marks a plugin.json as a Pylon plugin, e.g. <c>"pylon": 1</c>.</summary>
    public const string SignatureKey = "pylon";

    /// <summary>The newest manifest format this build reads.</summary>
    public const int CurrentSignature = 1;

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,39}$", RegexOptions.Compiled)]
    private static partial Regex IdRegex();

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9_]{0,39}$", RegexOptions.Compiled)]
    private static partial Regex KeyRegex();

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

            // Other tools use a plugin.json too; "pylon": <format> is what says this one is ours.
            var signature = 0;
            if (root.TryGetProperty(SignatureKey, out var sig))
            {
                if (sig.ValueKind != JsonValueKind.Number || !sig.TryGetInt32(out signature) || signature < 1)
                {
                    return new(null, $"\"{SignatureKey}\" 값은 1 이상의 정수여야 합니다.");
                }

                if (signature > CurrentSignature)
                {
                    return new(null, $"이 플러그인은 더 새 Pylon이 필요합니다. (\"{SignatureKey}\": {signature})");
                }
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

            var tools = new List<PluginToolRequirement>();
            if (root.TryGetProperty("requires", out var req2)
                && req2.ValueKind == JsonValueKind.Object
                && req2.TryGetProperty("tools", out var toolsEl)
                && toolsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var t in toolsEl.EnumerateArray())
                {
                    var toolName = GetString(t, "name");
                    if (toolName is null || !PluginToolChecker.AllowedTools.Contains(toolName))
                    {
                        return new(null, $"requires.tools에는 {string.Join(", ", PluginToolChecker.AllowedTools)}만 쓸 수 있습니다.");
                    }

                    string? whenKey = null, whenValue = null;
                    if (t.TryGetProperty("when", out var when) && when.ValueKind == JsonValueKind.Object)
                    {
                        var first = when.EnumerateObject().FirstOrDefault();
                        if (first.Value.ValueKind == JsonValueKind.String)
                        {
                            whenKey = first.Name;
                            whenValue = first.Value.GetString();
                        }
                    }

                    // "eachIn": a list field; the tool is needed once per item whose [when] matches, with the item's [hostConfigKey] as host.
                    tools.Add(new PluginToolRequirement(toolName, whenKey, whenValue, GetString(t, "hostConfigKey"), GetString(t, "eachIn")));
                }
            }

            var configFields = new List<PluginConfigField>();
            if (root.TryGetProperty("config", out var cfgEl) && cfgEl.ValueKind == JsonValueKind.Array)
            {
                var fieldError = ParseConfigFields(cfgEl, configFields, allowList: true);
                if (fieldError is not null)
                {
                    return new(null, fieldError);
                }
            }

            string? discover = null;
            if (root.TryGetProperty("discover", out var discEl) && discEl.ValueKind == JsonValueKind.Object)
            {
                discover = GetString(discEl, "entry");
                if (string.IsNullOrWhiteSpace(discover) || !IsInsideDirectory(pluginDir, discover) || discover.StartsWith('-'))
                {
                    return new(null, "discover.entry는 플러그인 폴더 안의 스크립트여야 합니다.");
                }
            }

            if (discover is null && configFields.Any(c => c.Picker || (c.ItemFields?.Any(n => n.Picker) ?? false)))
            {
                return new(null, "config의 picker를 쓰려면 discover.entry가 필요합니다.");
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
                    card,
                    configFields,
                    tools,
                    ImageRelativePath(root, pluginDir),
                    discover,
                    signature),
                null);
        }
    }

    /// <summary>Parses a config[] (or a list field's fields[]) array into <paramref name="into"/>; returns an error text or null.</summary>
    private static string? ParseConfigFields(JsonElement array, List<PluginConfigField> into, bool allowList)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in array.EnumerateArray())
        {
            var key = GetString(f, "key");
            if (key is null || !KeyRegex().IsMatch(key))
            {
                return "config[].key는 영문, 숫자, '_'만 사용할 수 있습니다.";
            }

            if (!keys.Add(key))
            {
                return $"config key '{key}'가 중복됩니다.";
            }

            var type = (GetString(f, "type") ?? "string").ToLowerInvariant() switch
            {
                "string" => PluginConfigFieldType.String,
                "number" => PluginConfigFieldType.Number,
                "select" => PluginConfigFieldType.Select,
                "boolean" => PluginConfigFieldType.Boolean,
                "lines" => PluginConfigFieldType.Lines,
                "list" when allowList => PluginConfigFieldType.List,
                _ => (PluginConfigFieldType?)null
            };
            if (type is null)
            {
                return $"config '{key}'의 type은 string, number, select, boolean, lines{(allowList ? ", list" : "")} 중 하나여야 합니다.";
            }

            var options = new List<string>();
            if (f.TryGetProperty("options", out var optEl) && optEl.ValueKind == JsonValueKind.Array)
            {
                options.AddRange(optEl.EnumerateArray().Where(o => o.ValueKind == JsonValueKind.String).Select(o => o.GetString()!));
            }

            if (type == PluginConfigFieldType.Select && options.Count == 0)
            {
                return $"config '{key}'(select)에 options가 필요합니다.";
            }

            List<PluginConfigField>? itemFields = null;
            if (type == PluginConfigFieldType.List)
            {
                itemFields = [];
                if (!f.TryGetProperty("fields", out var fieldsEl) || fieldsEl.ValueKind != JsonValueKind.Array)
                {
                    return $"config '{key}'(list)에 fields가 필요합니다.";
                }

                var nestedError = ParseConfigFields(fieldsEl, itemFields, allowList: false);
                if (nestedError is not null)
                {
                    return nestedError;
                }

                if (itemFields.Count == 0)
                {
                    return $"config '{key}'(list)의 fields가 비어 있습니다.";
                }
            }

            string? def = null;
            if (f.TryGetProperty("default", out var defEl))
            {
                def = defEl.ValueKind switch
                {
                    JsonValueKind.String => defEl.GetString(),
                    JsonValueKind.Number => defEl.GetRawText(),
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    _ => null
                };
            }

            double? min = f.TryGetProperty("min", out var minEl) && minEl.ValueKind == JsonValueKind.Number ? minEl.GetDouble() : null;
            string? showKey = null, showValue = null;
            if (f.TryGetProperty("showWhen", out var sw) && sw.ValueKind == JsonValueKind.Object)
            {
                var first = sw.EnumerateObject().FirstOrDefault();
                if (first.Value.ValueKind == JsonValueKind.String)
                {
                    showKey = first.Name;
                    showValue = first.Value.GetString();
                }
            }

            into.Add(new PluginConfigField(
                key,
                GetString(f, "label") ?? key,
                GetString(f, "description") ?? string.Empty,
                type.Value,
                options,
                def,
                min,
                f.TryGetProperty("required", out var reqEl) && reqEl.ValueKind == JsonValueKind.True,
                showKey,
                showValue,
                type == PluginConfigFieldType.Lines && f.TryGetProperty("picker", out var pickEl) && pickEl.ValueKind == JsonValueKind.True,
                itemFields,
                GetString(f, "itemTitle"),
                GetString(f, "addLabel"),
                f.TryGetProperty("hidden", out var hidEl) && hidEl.ValueKind == JsonValueKind.True));
        }

        return null;
    }

    /// <summary>Optional catalog picture ("image" in plugin.json): a png/jpg/gif/bmp inside the plugin folder; anything else is ignored.</summary>
    private static string? ImageRelativePath(JsonElement root, string pluginDir)
    {
        var image = GetString(root, "image");
        if (string.IsNullOrWhiteSpace(image) || !IsInsideDirectory(pluginDir, image))
        {
            return null;
        }

        var ext = Path.GetExtension(image).ToLowerInvariant();
        return ext is ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" ? image : null;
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
