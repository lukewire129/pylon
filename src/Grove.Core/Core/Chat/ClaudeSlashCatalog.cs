using System.Text.Json.Nodes;

namespace Grove.Core.Core.Chat;

/// <summary>
/// `claude` 의 initialize / mcp_status 응답을 화면(슬래시 메뉴, 모델 선택, MCP 패널)용 이벤트로 바꾼다.
/// 응답의 모양: initialize → commands[{name,description,argumentHint,descriptionEnding}], models[{value,displayName,description,overflow?}];
/// mcp_status → mcpServers[{name,status,scope,source,tools[{name,description}]}].
/// </summary>
public static class ClaudeSlashCatalog
{
    private const int MaxDescriptionChars = 160;

    /// <summary>
    /// 화면에서 쓸 수 없는 명령. 대화 UI가 자체 기능으로 대신하거나(model, mcp, clear),
    /// 터미널 화면에서만 의미가 있거나, 내부용(__ 로 시작)이다.
    /// </summary>
    private static readonly HashSet<string> Hidden = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "mcp", "clear", "color", "focus", "heapdump", "config", "reload-plugins", "reload-skills",
        "auto-mode-setup", "autocompact", "import", "output-style", "run-skill-generator", "workflow-launch-exec"
    };

    public static JsonObject ToUiEvent(JsonNode? initializeResponse)
    {
        var commands = new JsonArray();
        if (initializeResponse?["commands"] is JsonArray list)
        {
            foreach (var node in list)
            {
                if (node is not JsonObject c || c["name"]?.GetValue<string>() is not { Length: > 0 } name ||
                    name.StartsWith("__", StringComparison.Ordinal) || Hidden.Contains(name))
                {
                    continue;
                }

                var ending = c["descriptionEnding"]?.GetValue<string>()?.Trim() ?? string.Empty;
                var description = c["description"]?.GetValue<string>() ?? string.Empty;
                if (ending.Length > 0 && description.EndsWith(ending, StringComparison.Ordinal))
                {
                    description = description[..^ending.Length];
                }

                description = description.Trim();
                if (description.Length > MaxDescriptionChars)
                {
                    description = description[..MaxDescriptionChars] + "…";
                }

                commands.Add(new JsonObject
                {
                    ["name"] = name,
                    ["description"] = description,
                    ["hint"] = c["argumentHint"]?.GetValue<string>() ?? string.Empty,
                    // 설명 끝에 "(user)" "(project)" 같은 출처가 붙은 것은 스킬/플러그인 명령, 없으면 내장 명령.
                    ["kind"] = ending.Length > 0 ? "skill" : "command",
                    ["source"] = ending.Trim('(', ')', ' ')
                });
            }
        }

        var models = new JsonArray();
        if (initializeResponse?["models"] is JsonArray modelList)
        {
            foreach (var node in modelList)
            {
                if (node is not JsonObject m || m["value"]?.GetValue<string>() is not { Length: > 0 } value ||
                    (m["overflow"] is JsonValue o && o.TryGetValue<bool>(out var overflow) && overflow))
                {
                    continue;
                }

                models.Add(new JsonObject
                {
                    ["value"] = value,
                    ["name"] = m["displayName"]?.GetValue<string>() ?? value,
                    ["description"] = m["description"]?.GetValue<string>() ?? string.Empty,
                    ["resolved"] = m["resolvedModel"]?.GetValue<string>()
                });
            }
        }

        return new JsonObject { ["type"] = "slashCatalog", ["commands"] = commands, ["models"] = models };
    }

    public static JsonObject McpToUiEvent(JsonNode? mcpStatusResponse)
    {
        var servers = new JsonArray();
        if (mcpStatusResponse?["mcpServers"] is JsonArray list)
        {
            foreach (var node in list)
            {
                if (node is not JsonObject s || s["name"]?.GetValue<string>() is not { Length: > 0 } name)
                {
                    continue;
                }

                var tools = new JsonArray();
                if (s["tools"] is JsonArray toolList)
                {
                    foreach (var t in toolList)
                    {
                        if (t is JsonObject tool && tool["name"]?.GetValue<string>() is { Length: > 0 } toolName)
                        {
                            var description = tool["description"]?.GetValue<string>() ?? string.Empty;
                            tools.Add(new JsonObject
                            {
                                ["name"] = toolName,
                                ["description"] = description.Length > MaxDescriptionChars ? description[..MaxDescriptionChars] + "…" : description
                            });
                        }
                    }
                }

                servers.Add(new JsonObject
                {
                    ["name"] = name,
                    ["status"] = s["status"]?.GetValue<string>() ?? "unknown",
                    ["scope"] = s["scope"]?.GetValue<string>(),
                    ["error"] = s["error"]?.GetValue<string>(),
                    ["tools"] = tools
                });
            }
        }

        return new JsonObject { ["type"] = "mcpStatus", ["servers"] = servers };
    }
}
