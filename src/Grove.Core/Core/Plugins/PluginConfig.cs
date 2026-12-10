using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Grove.Core.Core.Plugins;

/// <summary>
/// Values of a plugin's settings form, kept as plain strings in the UI (lines are joined by '\n')
/// and stored typed in &lt;data dir&gt;/config.json, which the plugin reads.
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
            values[field.Key] = field.Default ?? string.Empty;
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

                values[field.Key] = el.ValueKind switch
                {
                    JsonValueKind.String => el.GetString() ?? string.Empty,
                    JsonValueKind.Number => el.GetRawText(),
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

    /// <summary>Returns the first problem per field key (empty when everything is valid).</summary>
    public static Dictionary<string, string> Validate(PluginManifest manifest, IReadOnlyDictionary<string, string> values)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in manifest.ConfigFields)
        {
            if (!IsVisible(field, values))
            {
                continue;
            }

            var raw = (values.TryGetValue(field.Key, out var v) ? v : string.Empty).Trim();
            if (raw.Length == 0)
            {
                if (field.Required)
                {
                    errors[field.Key] = $"{field.Label}을(를) 입력해 주세요.";
                }

                continue;
            }

            switch (field.Type)
            {
                case PluginConfigFieldType.Number:
                    if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                    {
                        errors[field.Key] = $"{field.Label}은(는) 숫자여야 합니다.";
                    }
                    else if (field.Min is { } min && number < min)
                    {
                        errors[field.Key] = $"{field.Label}은(는) {min:0.##} 이상이어야 합니다.";
                    }

                    break;
                case PluginConfigFieldType.Select:
                    if (!field.Options.Contains(raw, StringComparer.Ordinal))
                    {
                        errors[field.Key] = $"{field.Label}의 값이 올바르지 않습니다.";
                    }

                    break;
            }
        }

        return errors;
    }

    /// <summary>First required, visible field that is still empty (null when the plugin is fully configured).</summary>
    public static PluginConfigField? FirstMissingRequired(PluginManifest manifest, IReadOnlyDictionary<string, string> values)
        => manifest.ConfigFields.FirstOrDefault(f =>
            f.Required && IsVisible(f, values) && string.IsNullOrWhiteSpace(values.TryGetValue(f.Key, out var v) ? v : null));

    public static bool IsVisible(PluginConfigField field, IReadOnlyDictionary<string, string> values)
        => field.ShowWhenKey is null
            || (values.TryGetValue(field.ShowWhenKey, out var current) && string.Equals(current, field.ShowWhenValue, StringComparison.Ordinal));

    /// <summary>Writes config.json atomically. Call <see cref="Validate"/> first.</summary>
    public static void Save(PluginManifest manifest, string dataDirectory, IReadOnlyDictionary<string, string> values)
    {
        var obj = new JsonObject();
        foreach (var field in manifest.ConfigFields)
        {
            var raw = (values.TryGetValue(field.Key, out var v) ? v : string.Empty).Trim();
            switch (field.Type)
            {
                case PluginConfigFieldType.Number:
                    obj[field.Key] = double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? JsonValue.Create(n) : null;
                    break;
                case PluginConfigFieldType.Lines:
                    var lines = new JsonArray();
                    foreach (var line in raw.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        lines.Add(line);
                    }

                    obj[field.Key] = lines;
                    break;
                default:
                    obj[field.Key] = raw;
                    break;
            }
        }

        var path = FilePath(dataDirectory, manifest.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, path, overwrite: true);
    }
}
