using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Pylon.Core.Plugins;

/// <summary>
/// Values of a plugin's settings form, kept as plain strings in the UI (lines are joined by '\n'; a list field is
/// a JSON array of objects as text) and stored typed in &lt;data dir&gt;/config.json, which the plugin reads.
/// </summary>
public static class PluginConfig
{
    public const string FileName = "config.json";

    public static string FilePath(string dataDirectory, string pluginId) => Path.Combine(dataDirectory, pluginId, FileName);

    /// <summary>Stored values merged over the manifest defaults. Missing or unreadable files yield the defaults.</summary>
    public static Dictionary<string, string> Load(PluginManifest manifest, string dataDirectory)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in manifest.ConfigFields)
        {
            values[field.Key] = field.Type switch
            {
                PluginConfigFieldType.List => "[]",
                PluginConfigFieldType.Boolean => string.Equals(field.Default, "true", StringComparison.OrdinalIgnoreCase) ? "true" : "false",
                _ => field.Default ?? string.Empty
            };
        }

        var path = FilePath(dataDirectory, manifest.Id);
        try
        {
            if (!File.Exists(path))
            {
                return values;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return values;
            }

            foreach (var field in manifest.ConfigFields)
            {
                if (!doc.RootElement.TryGetProperty(field.Key, out var el))
                {
                    continue;
                }

                if (field.Type == PluginConfigFieldType.List)
                {
                    if (el.ValueKind == JsonValueKind.Array)
                    {
                        values[field.Key] = FormatItems(field, ReadItems(el));
                    }

                    continue;
                }

                values[field.Key] = el.ValueKind switch
                {
                    JsonValueKind.String => el.GetString() ?? string.Empty,
                    JsonValueKind.Number => el.GetRawText(),
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    JsonValueKind.Array => string.Join('\n', el.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString())),
                    _ => values[field.Key]
                };
            }
        }
        catch
        {
            // Corrupt config: fall back to defaults rather than blocking the plugin list.
        }

        return values;
    }

    // ---- list fields ----

    /// <summary>The items of a list value (JSON text) as plain string maps; anything unreadable yields no items.</summary>
    public static List<Dictionary<string, string>> ParseItems(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            return ReadItems(doc.RootElement);
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static List<Dictionary<string, string>> ReadItems(JsonElement array)
    {
        var items = new List<Dictionary<string, string>>();
        if (array.ValueKind != JsonValueKind.Array)
        {
            return items;
        }

        foreach (var obj in array.EnumerateArray().Where(o => o.ValueKind == JsonValueKind.Object))
        {
            var item = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var prop in obj.EnumerateObject())
            {
                item[prop.Name] = prop.Value.ValueKind switch
                {
                    JsonValueKind.String => prop.Value.GetString() ?? string.Empty,
                    JsonValueKind.Number => prop.Value.GetRawText(),
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    JsonValueKind.Array => string.Join('\n', prop.Value.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString())),
                    _ => string.Empty
                };
            }

            items.Add(item);
        }

        return items;
    }

    /// <summary>Items -> the JSON text a list field holds (typed like config.json: numbers, line arrays).</summary>
    public static string FormatItems(PluginConfigField field, IEnumerable<IReadOnlyDictionary<string, string>> items)
        => ItemsToJson(field, items).ToJsonString();

    private static JsonArray ItemsToJson(PluginConfigField field, IEnumerable<IReadOnlyDictionary<string, string>> items)
    {
        var array = new JsonArray();
        foreach (var item in items)
        {
            var obj = new JsonObject();
            foreach (var sub in field.ItemFields ?? [])
            {
                obj[sub.Key] = ToJson(sub, item.TryGetValue(sub.Key, out var v) ? v : string.Empty);
            }

            array.Add(obj);
        }

        return array;
    }

    private static JsonNode? ToJson(PluginConfigField field, string value)
    {
        var raw = value.Trim();
        switch (field.Type)
        {
            case PluginConfigFieldType.Number:
                return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? JsonValue.Create(n) : null;
            case PluginConfigFieldType.Boolean:
                return JsonValue.Create(string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase));
            case PluginConfigFieldType.Lines:
                var lines = new JsonArray();
                foreach (var line in raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    lines.Add(line);
                }

                return lines;
            case PluginConfigFieldType.List:
                return JsonNode.Parse(string.IsNullOrWhiteSpace(raw) ? "[]" : raw) ?? new JsonArray();
            default:
                return raw;
        }
    }

    // ---- validation ----

    /// <summary>
    /// Returns the first problem per field key (empty when everything is valid). A problem inside a list item is keyed
    /// "listKey.index.fieldKey".
    /// </summary>
    public static Dictionary<string, string> Validate(PluginManifest manifest, IReadOnlyDictionary<string, string> values)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        ValidateFields(manifest.ConfigFields, values, string.Empty, errors);
        return errors;
    }

    private static void ValidateFields(
        IReadOnlyList<PluginConfigField> fields,
        IReadOnlyDictionary<string, string> values,
        string keyPrefix,
        Dictionary<string, string> errors)
    {
        foreach (var field in fields)
        {
            if (!IsVisible(field, values))
            {
                continue;
            }

            var errorKey = keyPrefix + field.Key;
            var raw = (values.TryGetValue(field.Key, out var v) ? v : string.Empty).Trim();

            if (field.Type == PluginConfigFieldType.List)
            {
                var items = ParseItems(raw);
                if (items.Count == 0)
                {
                    if (field.Required)
                    {
                        errors[errorKey] = $"{field.Label}을(를) 하나 이상 추가해 주세요.";
                    }

                    continue;
                }

                for (var i = 0; i < items.Count; i++)
                {
                    ValidateFields(field.ItemFields ?? [], items[i], $"{errorKey}.{i}.", errors);
                }

                continue;
            }

            if (raw.Length == 0)
            {
                if (field.Required)
                {
                    errors[errorKey] = $"{field.Label}을(를) 입력해 주세요.";
                }

                continue;
            }

            switch (field.Type)
            {
                case PluginConfigFieldType.Number:
                    if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                    {
                        errors[errorKey] = $"{field.Label}은(는) 숫자여야 합니다.";
                    }
                    else if (field.Min is { } min && number < min)
                    {
                        errors[errorKey] = $"{field.Label}은(는) {min:0.##} 이상이어야 합니다.";
                    }

                    break;
                case PluginConfigFieldType.Select:
                    if (!field.Options.Contains(raw, StringComparer.Ordinal))
                    {
                        errors[errorKey] = $"{field.Label}의 값이 올바르지 않습니다.";
                    }

                    break;
                case PluginConfigFieldType.Boolean:
                    if (!string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase))
                    {
                        errors[errorKey] = $"{field.Label}의 값이 올바르지 않습니다.";
                    }

                    break;
            }
        }
    }

    /// <summary>First required, visible field that is still empty (null when the plugin is fully configured). A list counts as empty without items or while an item misses a required field.</summary>
    public static PluginConfigField? FirstMissingRequired(PluginManifest manifest, IReadOnlyDictionary<string, string> values)
        => manifest.ConfigFields.FirstOrDefault(f => IsMissing(f, values));

    private static bool IsMissing(PluginConfigField field, IReadOnlyDictionary<string, string> values)
    {
        if (!IsVisible(field, values))
        {
            return false;
        }

        var raw = values.TryGetValue(field.Key, out var v) ? v : null;
        if (field.Type == PluginConfigFieldType.List)
        {
            var items = ParseItems(raw);
            return (field.Required && items.Count == 0)
                || items.Any(item => (field.ItemFields ?? []).Any(sub => IsMissing(sub, item)));
        }

        return field.Required && string.IsNullOrWhiteSpace(raw);
    }

    public static bool IsVisible(PluginConfigField field, IReadOnlyDictionary<string, string> values)
        => field.ShowWhenKey is null
            || (values.TryGetValue(field.ShowWhenKey, out var current) && string.Equals(current, field.ShowWhenValue, StringComparison.Ordinal));

    /// <summary>Writes config.json atomically. Call <see cref="Validate"/> first.</summary>
    public static void Save(PluginManifest manifest, string dataDirectory, IReadOnlyDictionary<string, string> values)
    {
        var obj = new JsonObject();
        foreach (var field in manifest.ConfigFields)
        {
            var raw = values.TryGetValue(field.Key, out var v) ? v : string.Empty;
            obj[field.Key] = field.Type == PluginConfigFieldType.List
                ? ItemsToJson(field, ParseItems(raw))
                : ToJson(field, raw);
        }

        var path = FilePath(dataDirectory, manifest.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, path, overwrite: true);
    }
}
