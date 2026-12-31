using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Pylon.Core.Services;

public sealed record PylonPluginTargetStatus(
    string Target,
    string ConfigPath,
    bool IsInstalled,
    string Detail,
    bool IsCliInstalled = true,
    bool NeedsUpdate = false)
{
    public bool CanInstall => !IsInstalled || NeedsUpdate;
    public string InstallButtonText => !IsInstalled ? "설치" : (NeedsUpdate ? "업데이트" : "설치됨");
    public string CliStatusText => IsCliInstalled ? "CLI 설치됨" : "CLI 미설치";
}

public sealed record PylonPluginInstallResult(
    bool Succeeded,
    string Target,
    string ConfigPath,
    string HookScriptPath,
    string Message);

public interface IPylonPluginInstallerService
{
    string HookScriptPath { get; }
    IReadOnlyList<PylonPluginInstallResult> Install(string target);
    IReadOnlyList<PylonPluginInstallResult> Uninstall(string target);
    IReadOnlyList<PylonPluginTargetStatus> GetStatus();
}

/// <summary>
/// Installs/uninstalls lightweight Pylon lifecycle hooks for Claude Code, Codex CLI, and Antigravity CLI (agy).
/// Hooks send zero-token session/state telemetry to Pylon's local API and optionally inject worktree handoff context on new sessions.
/// </summary>
public sealed class PylonPluginInstallerService : IPylonPluginInstallerService
{
    private const string PylonMarker = "pylon-hook.ps1";
    private const string LegacyGroveMarker = "grove-hook.ps1";
    private const string CodexManagedBegin = "# >>> pylon-managed hook >>>";
    private const string CodexManagedEnd = "# <<< pylon-managed hook <<<";
    private const string LegacyCodexManagedBegin = "# >>> grove-managed hook >>>";
    private const string LegacyCodexManagedEnd = "# <<< grove-managed hook <<<";

    private readonly string _userProfileDir;
    private readonly string _hooksDir;

    public string HookScriptPath => Path.Combine(_hooksDir, PylonMarker);
    public string ClaudeSettingsPath => Path.Combine(_userProfileDir, ".claude", "settings.json");
    public string CodexConfigPath => Path.Combine(_userProfileDir, ".codex", "config.toml");
    public string AgyHookConfigPath => Path.Combine(_userProfileDir, ".gemini", "config", "hooks.json");
    public string GrokHookConfigPath => Path.Combine(_userProfileDir, ".grok", "hooks", "pylon.json");

    public PylonPluginInstallerService(string? userProfileOverride = null, string? hooksDirectoryOverride = null)
    {
        _userProfileDir = string.IsNullOrWhiteSpace(userProfileOverride)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : Path.GetFullPath(userProfileOverride.Trim());

        _hooksDir = string.IsNullOrWhiteSpace(hooksDirectoryOverride)
            ? Path.Combine(_userProfileDir, PylonPaths.RootFolderName, "hooks")
            : Path.GetFullPath(hooksDirectoryOverride.Trim());
    }

    public IReadOnlyList<PylonPluginInstallResult> Install(string target)
    {
        var normalized = NormalizeTarget(target);
        EnsureHookScript();

        if (normalized == "all")
        {
            return
            [
                InstallClaude(),
                InstallCodex(),
                InstallAgy(),
                InstallGrok()
            ];
        }

        return normalized switch
        {
            "claude" => [InstallClaude()],
            "codex" => [InstallCodex()],
            "agy" => [InstallAgy()],
            "grok" => [InstallGrok()],
            _ => [new PylonPluginInstallResult(
                false,
                target,
                string.Empty,
                HookScriptPath,
                $"지원하지 않는 대상입니다: '{target}'. 사용 가능: claude, codex, agy, grok, all")]
        };
    }

    public IReadOnlyList<PylonPluginInstallResult> Uninstall(string target)
    {
        var normalized = NormalizeTarget(target);
        if (normalized == "all")
        {
            return
            [
                UninstallClaude(),
                UninstallCodex(),
                UninstallAgy(),
                UninstallGrok()
            ];
        }

        return normalized switch
        {
            "claude" => [UninstallClaude()],
            "codex" => [UninstallCodex()],
            "agy" => [UninstallAgy()],
            "grok" => [UninstallGrok()],
            _ => [new PylonPluginInstallResult(
                false,
                target,
                string.Empty,
                HookScriptPath,
                $"지원하지 않는 대상입니다: '{target}'. 사용 가능: claude, codex, agy, grok, all")]
        };
    }

    public IReadOnlyList<PylonPluginTargetStatus> GetStatus()
    {
        var hookExists = File.Exists(HookScriptPath);
        var claudeCli = Pylon.Core.Chat.AgentCliLocator.IsInstalled("claude");
        var codexCli = Pylon.Core.Chat.AgentCliLocator.IsInstalled("codex");
        var agyCli = Pylon.Core.Chat.AgentCliLocator.IsInstalled("agy");
        var grokCli = Pylon.Core.Chat.AgentCliLocator.IsInstalled("grok");

        var claudeInstalled = hookExists && FileContainsMarker(ClaudeSettingsPath);
        var claudeNeedsUpdate = claudeInstalled && !IsClaudeHookUpToDate(ClaudeSettingsPath);
        var codexInstalled = hookExists && FileContainsMarker(CodexConfigPath);
        var codexNeedsUpdate = codexInstalled && !IsCodexHookUpToDate(CodexConfigPath);
        var agyInstalled = hookExists && FileContainsMarker(AgyHookConfigPath);
        var agyNeedsUpdate = agyInstalled && !IsAgyHookUpToDate(AgyHookConfigPath);
        var grokInstalled = hookExists && FileContainsMarker(GrokHookConfigPath);
        var grokNeedsUpdate = grokInstalled && !IsGrokHookUpToDate(GrokHookConfigPath);
        var items = new List<PylonPluginTargetStatus>
        {
            new(
                "claude",
                ClaudeSettingsPath,
                claudeInstalled,
                !claudeInstalled ? "훅 미설치" : (claudeNeedsUpdate ? "훅 업데이트 필요 (재설치)" : "훅 설치됨"),
                claudeCli,
                claudeNeedsUpdate),
            new(
                "codex",
                CodexConfigPath,
                codexInstalled,
                !codexInstalled ? "훅 미설치" : (codexNeedsUpdate ? "훅 업데이트 필요 (재설치)" : "훅 설치됨"),
                codexCli,
                codexNeedsUpdate),
            new(
                "agy",
                AgyHookConfigPath,
                agyInstalled,
                !agyInstalled ? "훅 미설치" : (agyNeedsUpdate ? "훅 업데이트 필요 (재설치)" : "훅 설치됨"),
                agyCli,
                agyNeedsUpdate),
            new(
                "grok",
                GrokHookConfigPath,
                grokInstalled,
                !grokInstalled ? "훅 미설치" : (grokNeedsUpdate ? "훅 업데이트 필요 (재설치)" : "훅 설치됨"),
                grokCli,
                grokNeedsUpdate)
        };

        return items
            .OrderByDescending(i => i.IsCliInstalled)
            .ThenByDescending(i => i.IsInstalled)
            .ToList();
    }

    public static bool IsExecutableOnPath(string commandName) =>
        Pylon.Core.Chat.AgentCliLocator.IsOnPath(commandName);

    /// <summary>True when the hook script on disk is exactly the one this build writes.</summary>
    public bool IsHookScriptCurrent() =>
        File.Exists(HookScriptPath) &&
        string.Equals(File.ReadAllText(HookScriptPath, Encoding.UTF8), BuildHookPowerShellScript(), StringComparison.Ordinal);

    public void EnsureHookScript()
    {
        Directory.CreateDirectory(_hooksDir);
        File.WriteAllText(HookScriptPath, BuildHookPowerShellScript(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    /// <summary>
    /// Refreshes the shared hook script and automatically upgrades hook config entries
    /// for agents that already have Pylon hooks installed but are missing newer events/format.
    /// Agents without Pylon hooks installed are never touched.
    /// </summary>
    public IReadOnlyList<PylonPluginInstallResult> EnsureInstalledHooksUpToDate()
    {
        EnsureHookScript();

        var upgraded = new List<PylonPluginInstallResult>();
        if (FileContainsMarker(ClaudeSettingsPath) && !IsClaudeHookUpToDate(ClaudeSettingsPath))
        {
            upgraded.Add(InstallClaude());
        }

        if (FileContainsMarker(CodexConfigPath) && !IsCodexHookUpToDate(CodexConfigPath))
        {
            upgraded.Add(InstallCodex());
        }

        if (FileContainsMarker(AgyHookConfigPath) && !IsAgyHookUpToDate(AgyHookConfigPath))
        {
            upgraded.Add(InstallAgy());
        }

        if (FileContainsMarker(GrokHookConfigPath) && !IsGrokHookUpToDate(GrokHookConfigPath))
        {
            upgraded.Add(InstallGrok());
        }

        return upgraded;
    }

    private PylonPluginInstallResult InstallClaude()
    {
        try
        {
            var dir = Path.GetDirectoryName(ClaudeSettingsPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var root = LoadJsonObjectOrEmpty(ClaudeSettingsPath);
            var hooks = root["hooks"] as JsonObject ?? new JsonObject();
            root["hooks"] = hooks;

            UpsertClaudeHook(hooks, "SessionStart", BuildHookCommand("claude", "session_start"));
            UpsertClaudeHook(hooks, "UserPromptSubmit", BuildHookCommand("claude", "prompt_submit"));
            UpsertClaudeHook(hooks, "Notification", BuildHookCommand("claude", "notification"));
            UpsertClaudeHook(hooks, "PostToolUse", BuildHookCommand("claude", Domain.AgentRunRules.ToolResumeEvent), isAsync: true);
            UpsertClaudeHook(hooks, "PostToolUseFailure", BuildHookCommand("claude", Domain.AgentRunRules.ToolResumeEvent), isAsync: true);
            UpsertClaudeHook(hooks, "Stop", BuildHookCommand("claude", "stop"));

            SaveJsonObject(ClaudeSettingsPath, root);
            return new PylonPluginInstallResult(true, "claude", ClaudeSettingsPath, HookScriptPath, "Claude Code Pylon 훅 설치 완료");
        }
        catch (Exception ex)
        {
            return new PylonPluginInstallResult(false, "claude", ClaudeSettingsPath, HookScriptPath, $"Claude Code 훅 설치 실패: {ex.Message}");
        }
    }

    private PylonPluginInstallResult UninstallClaude()
    {
        try
        {
            if (!File.Exists(ClaudeSettingsPath))
            {
                return new PylonPluginInstallResult(true, "claude", ClaudeSettingsPath, HookScriptPath, "Claude Code 설정 파일이 없어 제거할 항목이 없습니다.");
            }

            var root = LoadJsonObjectOrEmpty(ClaudeSettingsPath);
            if (root["hooks"] is JsonObject hooks)
            {
                foreach (var eventName in new[] { "SessionStart", "UserPromptSubmit", "Notification", "PostToolUse", "PostToolUseFailure", "Stop" })
                {
                    RemovePylonHookEntries(hooks, eventName);
                }
            }

            SaveJsonObject(ClaudeSettingsPath, root);
            return new PylonPluginInstallResult(true, "claude", ClaudeSettingsPath, HookScriptPath, "Claude Code Pylon 훅 제거 완료");
        }
        catch (Exception ex)
        {
            return new PylonPluginInstallResult(false, "claude", ClaudeSettingsPath, HookScriptPath, $"Claude Code 훅 제거 실패: {ex.Message}");
        }
    }

    private PylonPluginInstallResult InstallCodex()
    {
        try
        {
            var dir = Path.GetDirectoryName(CodexConfigPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var existing = File.Exists(CodexConfigPath)
                ? File.ReadAllText(CodexConfigPath, Encoding.UTF8)
                : string.Empty;
            var cleaned = StripAllManagedBlocks(existing);

            if (HasRootNotifyKey(cleaned))
            {
                return new PylonPluginInstallResult(
                    false,
                    "codex",
                    CodexConfigPath,
                    HookScriptPath,
                    "Codex config.toml에 이미 다른 notify 설정이 있어 Pylon 훅을 자동 추가하지 않았습니다. 기존 notify 설정을 정리한 뒤 다시 시도하세요.");
            }

            var block = BuildCodexManagedBlock();

            var next = InsertCodexManagedBlockAtRoot(cleaned, block);

            File.WriteAllText(CodexConfigPath, next, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return new PylonPluginInstallResult(true, "codex", CodexConfigPath, HookScriptPath, "Codex CLI Pylon 훅 설치 완료");
        }
        catch (Exception ex)
        {
            return new PylonPluginInstallResult(false, "codex", CodexConfigPath, HookScriptPath, $"Codex CLI 훅 설치 실패: {ex.Message}");
        }
    }

    private PylonPluginInstallResult UninstallCodex()
    {
        try
        {
            if (!File.Exists(CodexConfigPath))
            {
                return new PylonPluginInstallResult(true, "codex", CodexConfigPath, HookScriptPath, "Codex 설정 파일이 없어 제거할 항목이 없습니다.");
            }

            var existing = File.ReadAllText(CodexConfigPath, Encoding.UTF8);
            var cleaned = StripAllManagedBlocks(existing).TrimEnd();
            File.WriteAllText(
                CodexConfigPath,
                string.IsNullOrWhiteSpace(cleaned) ? string.Empty : cleaned + Environment.NewLine,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            return new PylonPluginInstallResult(true, "codex", CodexConfigPath, HookScriptPath, "Codex CLI Pylon 훅 제거 완료");
        }
        catch (Exception ex)
        {
            return new PylonPluginInstallResult(false, "codex", CodexConfigPath, HookScriptPath, $"Codex CLI 훅 제거 실패: {ex.Message}");
        }
    }

    private PylonPluginInstallResult InstallAgy()
    {
        try
        {
            var dir = Path.GetDirectoryName(AgyHookConfigPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            // Antigravity global hooks live at ~/.gemini/config/hooks.json with top-level hook name keys.
            var root = LoadJsonObjectOrEmpty(AgyHookConfigPath);
            RemoveLegacyGroveAgyEntry(root);
            root["pylon"] = new JsonObject
            {
                ["SessionStart"] = BuildAgyHookArray("session_start"),
                ["PreInvocation"] = BuildAgyHookArray("prompt_submit"),
                ["Stop"] = BuildAgyHookArray("stop")
            };

            SaveJsonObject(AgyHookConfigPath, root);
            return new PylonPluginInstallResult(true, "agy", AgyHookConfigPath, HookScriptPath, "Antigravity CLI(agy) Pylon 훅 설치 완료");
        }
        catch (Exception ex)
        {
            return new PylonPluginInstallResult(false, "agy", AgyHookConfigPath, HookScriptPath, $"Antigravity CLI 훅 설치 실패: {ex.Message}");
        }
    }

    private PylonPluginInstallResult UninstallAgy()
    {
        try
        {
            if (File.Exists(AgyHookConfigPath))
            {
                var root = LoadJsonObjectOrEmpty(AgyHookConfigPath);
                root.Remove("pylon");
                RemoveLegacyGroveAgyEntry(root);
                SaveJsonObject(AgyHookConfigPath, root);
            }

            return new PylonPluginInstallResult(true, "agy", AgyHookConfigPath, HookScriptPath, "Antigravity CLI(agy) Pylon 훅 제거 완료");
        }
        catch (Exception ex)
        {
            return new PylonPluginInstallResult(false, "agy", AgyHookConfigPath, HookScriptPath, $"Antigravity CLI 훅 제거 실패: {ex.Message}");
        }
    }

    private PylonPluginInstallResult InstallGrok()
    {
        try
        {
            var dir = Path.GetDirectoryName(GrokHookConfigPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            // Grok Build merges all ~/.grok/hooks/*.json files; keeping a dedicated pylon.json avoids touching
            // other user hooks and uninstalls cleanly. Grok does not support the Claude-specific "async" field,
            // so each handler uses a short timeout instead.
            var hooks = new JsonObject();
            UpsertGrokHook(hooks, "SessionStart", BuildHookCommand("grok", "session_start"));
            UpsertGrokHook(hooks, "UserPromptSubmit", BuildHookCommand("grok", "prompt_submit"));
            UpsertGrokHook(hooks, "Notification", BuildHookCommand("grok", "notification"));
            UpsertGrokHook(hooks, "PostToolUse", BuildHookCommand("grok", Domain.AgentRunRules.ToolResumeEvent));
            UpsertGrokHook(hooks, "PostToolUseFailure", BuildHookCommand("grok", Domain.AgentRunRules.ToolResumeEvent));
            UpsertGrokHook(hooks, "Stop", BuildHookCommand("grok", "stop"));
            UpsertGrokHook(hooks, "StopFailure", BuildHookCommand("grok", "failed"));
            UpsertGrokHook(hooks, "StopCancelled", BuildHookCommand("grok", Domain.AgentRunRules.CancelledEvent));
            UpsertGrokHook(hooks, "SessionEnd", BuildHookCommand("grok", Domain.AgentRunRules.SessionEndEvent));

            var root = new JsonObject
            {
                ["hooks"] = hooks
            };

            SaveJsonObject(GrokHookConfigPath, root);
            return new PylonPluginInstallResult(true, "grok", GrokHookConfigPath, HookScriptPath, "Grok Build CLI(grok) Pylon 훅 설치 완료");
        }
        catch (Exception ex)
        {
            return new PylonPluginInstallResult(false, "grok", GrokHookConfigPath, HookScriptPath, $"Grok Build CLI 훅 설치 실패: {ex.Message}");
        }
    }

    private PylonPluginInstallResult UninstallGrok()
    {
        try
        {
            if (File.Exists(GrokHookConfigPath))
            {
                File.Delete(GrokHookConfigPath);
            }

            return new PylonPluginInstallResult(true, "grok", GrokHookConfigPath, HookScriptPath, "Grok Build CLI(grok) Pylon 훅 제거 완료");
        }
        catch (Exception ex)
        {
            return new PylonPluginInstallResult(false, "grok", GrokHookConfigPath, HookScriptPath, $"Grok Build CLI 훅 제거 실패: {ex.Message}");
        }
    }

    private static void UpsertGrokHook(JsonObject hooksObj, string eventName, string command)
    {
        hooksObj[eventName] = new JsonArray
        {
            new JsonObject
            {
                ["hooks"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "command",
                        ["command"] = command,
                        ["timeout"] = 5
                    }
                }
            }
        };
    }

    private JsonArray BuildAgyHookArray(string eventName) =>
        new(
            new JsonObject
            {
                ["type"] = "command",
                ["command"] = BuildHookCommand("agy", eventName)
            });

    private string BuildHookCommand(string agent, string eventName)
        => $"powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"{HookScriptPath}\" -Agent {agent} -Event {eventName}";

    private static void UpsertClaudeHook(JsonObject hooksObj, string eventName, string command, bool isAsync = false)
    {
        var arr = hooksObj[eventName] as JsonArray ?? new JsonArray();
        hooksObj[eventName] = arr;

        // Remove any previous Pylon or legacy Grove entry so reinstall/upgrade is idempotent
        for (var i = arr.Count - 1; i >= 0; i--)
        {
            if (ContainsManagedHookMarker(arr[i]?.ToJsonString()))
            {
                arr.RemoveAt(i);
            }
        }

        var hookEntry = new JsonObject
        {
            ["type"] = "command",
            ["command"] = command
        };
        if (isAsync)
        {
            hookEntry["async"] = true;
        }

        arr.Add(new JsonObject
        {
            ["hooks"] = new JsonArray { hookEntry }
        });
    }

    private static void RemovePylonHookEntries(JsonObject hooksObj, string eventName)
    {
        if (hooksObj[eventName] is not JsonArray arr)
        {
            return;
        }

        for (var i = arr.Count - 1; i >= 0; i--)
        {
            if (ContainsManagedHookMarker(arr[i]?.ToJsonString()))
            {
                arr.RemoveAt(i);
            }
        }
    }

    private static bool ContainsManagedHookMarker(string? text) =>
        !string.IsNullOrEmpty(text)
        && (text.Contains(PylonMarker, StringComparison.OrdinalIgnoreCase)
            || text.Contains(LegacyGroveMarker, StringComparison.OrdinalIgnoreCase));

    private static void RemoveLegacyGroveAgyEntry(JsonObject root)
    {
        if (root["grove"]?.ToJsonString().Contains(LegacyGroveMarker, StringComparison.OrdinalIgnoreCase) == true)
        {
            root.Remove("grove");
        }
    }

    private static string StripAllManagedBlocks(string text)
    {
        var cleaned = StripManagedBlock(text, CodexManagedBegin, CodexManagedEnd);
        return StripManagedBlock(cleaned, LegacyCodexManagedBegin, LegacyCodexManagedEnd);
    }

    private static JsonObject LoadJsonObjectOrEmpty(string path)
    {
        if (!File.Exists(path))
        {
            return new JsonObject();
        }

        var raw = File.ReadAllText(path, Encoding.UTF8);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new JsonObject();
        }

        return JsonNode.Parse(raw) as JsonObject ?? new JsonObject();
    }

    private static void SaveJsonObject(string path, JsonObject obj)
    {
        var json = obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(path, json + Environment.NewLine, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    /// <summary>
    /// Best-effort hook cleanup invoked during Velopack app/CLI uninstallation.
    /// Removes hooks from Claude/Codex/agy configs and deletes the managed hook script
    /// only when the sibling Pylon package (App vs CLI) is not installed.
    /// </summary>
    public static bool UninstallHooksIfNoSiblingInstalled(
        string uninstallingPackId,
        string? localAppDataOverride = null,
        string? userProfileOverride = null,
        string? hooksDirectoryOverride = null)
    {
        try
        {
            var localAppData = string.IsNullOrWhiteSpace(localAppDataOverride)
                ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
                : localAppDataOverride;

            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                var siblingExe = string.Equals(uninstallingPackId, PylonUpdateChannels.AppPackId, StringComparison.OrdinalIgnoreCase)
                    ? Path.Combine(localAppData, PylonUpdateChannels.CliPackId, "current", "pylon.exe")
                    : string.Equals(uninstallingPackId, PylonUpdateChannels.CliPackId, StringComparison.OrdinalIgnoreCase)
                        ? Path.Combine(localAppData, PylonUpdateChannels.AppPackId, "current", "Pylon.exe")
                        : null;

                if (!string.IsNullOrWhiteSpace(siblingExe) && File.Exists(siblingExe))
                {
                    return false;
                }
            }

            var installer = new PylonPluginInstallerService(userProfileOverride, hooksDirectoryOverride);
            installer.Uninstall("all");

            if (File.Exists(installer.HookScriptPath))
            {
                try
                {
                    File.Delete(installer.HookScriptPath);
                }
                catch
                {
                    // Best-effort script cleanup
                }
            }

            return true;
        }
        catch
        {
            // Never fail Velopack uninstallation due to hook cleanup
            return false;
        }
    }

    private static bool HasRootNotifyKey(string toml)
    {
        if (string.IsNullOrWhiteSpace(toml))
        {
            return false;
        }

        foreach (var rawLine in toml.Replace("\r\n", "\n").Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            // Reached the first TOML [table] or [[array_table]] header; root section ends here.
            if (line.StartsWith('['))
            {
                return false;
            }

            var eqIndex = line.IndexOf('=');
            if (eqIndex <= 0)
            {
                continue;
            }

            var key = line[..eqIndex].Trim().Trim('"', '\'');
            if (string.Equals(key, "notify", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string InsertCodexManagedBlockAtRoot(string toml, string block)
    {
        if (string.IsNullOrWhiteSpace(toml))
        {
            return block + Environment.NewLine;
        }

        var lines = toml.Replace("\r\n", "\n").Split('\n');
        var firstTableIndex = -1;
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].TrimStart().StartsWith('['))
            {
                firstTableIndex = i;
                break;
            }
        }

        if (firstTableIndex < 0)
        {
            var rootOnly = string.Join(Environment.NewLine, lines).TrimEnd();
            return rootOnly + Environment.NewLine + Environment.NewLine + block + Environment.NewLine;
        }

        var tablePart = string.Join(Environment.NewLine, lines[firstTableIndex..]).TrimEnd();
        if (firstTableIndex == 0)
        {
            return block + Environment.NewLine + Environment.NewLine + tablePart + Environment.NewLine;
        }

        var rootPart = string.Join(Environment.NewLine, lines[..firstTableIndex]).TrimEnd();
        if (string.IsNullOrWhiteSpace(rootPart))
        {
            return block + Environment.NewLine + Environment.NewLine + tablePart + Environment.NewLine;
        }

        return rootPart + Environment.NewLine + Environment.NewLine + block + Environment.NewLine + Environment.NewLine + tablePart + Environment.NewLine;
    }

    private static string StripManagedBlock(string text, string beginMarker, string endMarker)
    {
        var startIdx = text.IndexOf(beginMarker, StringComparison.Ordinal);
        if (startIdx < 0)
        {
            return text;
        }

        var endIdx = text.IndexOf(endMarker, startIdx, StringComparison.Ordinal);
        if (endIdx < 0)
        {
            return text[..startIdx].TrimEnd();
        }

        var afterEnd = endIdx + endMarker.Length;
        var before = text[..startIdx].TrimEnd('\r', '\n');
        var after = text[afterEnd..].TrimStart('\r', '\n');

        if (string.IsNullOrEmpty(before))
        {
            return after.TrimEnd();
        }

        if (string.IsNullOrEmpty(after))
        {
            return before.TrimEnd();
        }

        return before + Environment.NewLine + Environment.NewLine + after.TrimEnd();
    }

    private static bool FileContainsMarker(string path) => FileContainsText(path, PylonMarker);

    private static bool IsClaudeHookUpToDate(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            var root = LoadJsonObjectOrEmpty(path);
            if (root["hooks"] is not JsonObject hooks)
            {
                return false;
            }

            foreach (var eventName in new[] { "SessionStart", "UserPromptSubmit", "Notification", "PostToolUse", "PostToolUseFailure", "Stop" })
            {
                if (hooks[eventName] is not JsonArray arr ||
                    !arr.Any(item => item?.ToJsonString().Contains(PylonMarker, StringComparison.OrdinalIgnoreCase) == true))
                {
                    return false;
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private string BuildCodexManagedBlock()
    {
        var escapedScript = HookScriptPath.Replace("\\", "\\\\");
        return string.Join(Environment.NewLine,
            CodexManagedBegin,
            $"notify = [\"powershell.exe\", \"-NoProfile\", \"-ExecutionPolicy\", \"Bypass\", \"-File\", \"{escapedScript}\", \"-Agent\", \"codex\", \"-Event\", \"turn_complete\"]",
            CodexManagedEnd);
    }

    private bool IsCodexHookUpToDate(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            var content = File.ReadAllText(path, Encoding.UTF8).Replace("\r\n", "\n");
            var expected = BuildCodexManagedBlock().Replace("\r\n", "\n");
            return content.Contains(expected, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsAgyHookUpToDate(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            var root = LoadJsonObjectOrEmpty(path);
            if (root["pylon"] is not JsonObject pylon)
            {
                return false;
            }

            foreach (var eventName in new[] { "SessionStart", "PreInvocation", "Stop" })
            {
                if (pylon[eventName] is not JsonArray arr ||
                    !arr.Any(item => item?.ToJsonString().Contains(PylonMarker, StringComparison.OrdinalIgnoreCase) == true))
                {
                    return false;
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static readonly string[] GrokRequiredEvents =
    [
        "SessionStart",
        "UserPromptSubmit",
        "Notification",
        "PostToolUse",
        "PostToolUseFailure",
        "Stop",
        "StopFailure",
        "StopCancelled",
        "SessionEnd"
    ];

    private static bool IsGrokHookUpToDate(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            var root = LoadJsonObjectOrEmpty(path);
            if (root["hooks"] is not JsonObject hooks)
            {
                return false;
            }

            foreach (var eventName in GrokRequiredEvents)
            {
                if (hooks[eventName] is not JsonArray arr ||
                    !arr.Any(item => item?.ToJsonString().Contains(PylonMarker, StringComparison.OrdinalIgnoreCase) == true))
                {
                    return false;
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool FileContainsText(string path, string needle)
    {
        try
        {
            return File.Exists(path) && File.ReadAllText(path, Encoding.UTF8).Contains(needle, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string NormalizeTarget(string? raw)
    {
        var t = (raw ?? string.Empty).Trim().ToLowerInvariant();
        return t switch
        {
            "claude" or "claude-code" => "claude",
            "codex" or "openai-codex" => "codex",
            "agy" or "antigravity" or "antigravity-cli" => "agy",
            "grok" or "grok-build" or "grokbuild" => "grok",
            "all" or "" => "all",
            _ => t
        };
    }

    private static string BuildHookPowerShellScript() => """
param(
    [string]$Agent = "claude",
    [string]$Event = "session_start",
    [string]$PayloadArg = ""
)

$ErrorActionPreference = "SilentlyContinue"

$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
try {
    [Console]::InputEncoding = $utf8NoBom
    [Console]::OutputEncoding = $utf8NoBom
} catch { }

# Only sessions launched from a Pylon terminal are tracked (resume target, run status, context handoff).
# Agents started elsewhere (VS Code, Orca, a plain terminal) in a registered folder are left alone.
$launchedByPylon = $false
foreach ($name in @("PYLON_SESSION", "PYLON_WORKTREE_ID", "PYLON_PIPE_NAME", "PYLON_API_TOKEN")) {
    if (-not [string]::IsNullOrWhiteSpace([Environment]::GetEnvironmentVariable($name))) { $launchedByPylon = $true; break }
}
if (-not $launchedByPylon) {
    if ($Agent -eq "agy") { Write-Output "{}" }
    exit 0
}

# Grok Build imports ~/.claude/settings.json hooks by default (harness compatibility) and always injects
# GROK_HOOK_EVENT / GROK_SESSION_ID. Ignore our Claude hook entry when invoked by Grok so a Grok session
# is never misreported as Claude or double-reported alongside ~/.grok/hooks/pylon.json.
if ($Agent -eq "claude" -and (-not [string]::IsNullOrWhiteSpace($env:GROK_HOOK_EVENT) -or -not [string]::IsNullOrWhiteSpace($env:GROK_SESSION_ID))) {
    exit 0
}

function Get-PylonProfileDir {
    $dir = $env:USERPROFILE
    if ([string]::IsNullOrWhiteSpace($dir)) { $dir = [Environment]::GetFolderPath("UserProfile") }
    if ([string]::IsNullOrWhiteSpace($dir)) { $dir = $HOME }
    return $dir
}

function Read-PylonRuntimeInfo {
    $profileDir = Get-PylonProfileDir
    if ([string]::IsNullOrWhiteSpace($profileDir)) { return $null }
    $rtPath = Join-Path $profileDir ".pylon\runtime.json"
    if (-not (Test-Path $rtPath)) { return $null }
    try {
        $rt = Get-Content -Raw -Path $rtPath -Encoding UTF8 | ConvertFrom-Json
        if ($null -ne $rt -and -not [string]::IsNullOrWhiteSpace([string]$rt.pipeName) -and -not [string]::IsNullOrWhiteSpace([string]$rt.token)) {
            return @{ pipeName = [string]$rt.pipeName; token = [string]$rt.token }
        }
    } catch { }
    return $null
}

$envPipeName = $env:PYLON_PIPE_NAME
$envToken = $env:PYLON_API_TOKEN
$pipeName = $envPipeName
$token = $envToken

# For the default app pipe (or when no pipe/token env vars are set), prefer ~/.pylon/runtime.json
# so terminals that survived a Pylon GUI restart always pick up the live GUI's fresh session token.
# Isolated instances and tests that pass a custom PYLON_PIPE_NAME keep their explicit pipe/token.
$useRuntimeFirst = [string]::IsNullOrWhiteSpace($envPipeName) -or
    [string]::IsNullOrWhiteSpace($envToken) -or
    ($envPipeName -eq "pylon-hooks")
if ($useRuntimeFirst) {
    $rtInfo = Read-PylonRuntimeInfo
    if ($null -ne $rtInfo) {
        $pipeName = $rtInfo.pipeName
        $token = $rtInfo.token
    } elseif ($envPipeName -eq "pylon-hooks") {
        # No runtime.json means the default GUI app is not running; skip waiting 1.5s on a dead pipe.
        $pipeName = $null
        $token = $null
    }
}

$hasUiPipe = -not [string]::IsNullOrWhiteSpace($pipeName) -and -not [string]::IsNullOrWhiteSpace($token)

$rawInput = $PayloadArg
if ([string]::IsNullOrWhiteSpace($rawInput) -and [Console]::IsInputRedirected) {
    # Read redirected stdin as raw UTF-8 bytes so payloads with non-ASCII paths (e.g. Korean
    # on CP949 Windows) decode cleanly even when there is no console handle for SetConsoleCP.
    $stdinReader = $null
    try {
        $stdinReader = New-Object System.IO.StreamReader([Console]::OpenStandardInput(), $utf8NoBom, $true)
        $rawInput = $stdinReader.ReadToEnd()
    } catch {
        $rawInput = $null
    } finally {
        if ($null -ne $stdinReader) { $stdinReader.Dispose() }
    }
}

$parsed = $null
if (-not [string]::IsNullOrWhiteSpace($rawInput)) {
    try { $parsed = $rawInput | ConvertFrom-Json } catch { $parsed = $null }
}

# For Antigravity PreInvocation, only fire once per user turn (invocationNum == 0) to stay fast.
if ($Agent -eq "agy" -and $Event -eq "prompt_submit" -and $null -ne $parsed -and $null -ne $parsed.invocationNum -and [int]$parsed.invocationNum -gt 0) {
    Write-Output "{}"
    exit 0
}

# Antigravity Stop hook carries terminationReason ("NO_TOOL_CALL", "ERROR", "USER_CANCELED", ...) and error.
if ($Agent -eq "agy" -and $Event -eq "stop" -and $null -ne $parsed) {
    $termReason = [string]$parsed.terminationReason
    $termError = [string]$parsed.error
    if ($termReason -eq "ERROR" -or -not [string]::IsNullOrWhiteSpace($termError)) {
        $Event = "failed"
    } elseif ($termReason -eq "USER_CANCELED") {
        $Event = "cancelled"
    }
}

# Grok subagent sessions carry subagentType on hook payloads; ignore child subagents so they do not
# overwrite the parent session's live status.
if ($Agent -eq "grok" -and $null -ne $parsed -and -not [string]::IsNullOrWhiteSpace([string]$parsed.subagentType)) {
    exit 0
}

# Grok fires an observe-only Stop with reason "channel_closed"/"shutdown" during teardown alongside SessionEnd.
if ($Agent -eq "grok" -and $Event -eq "stop" -and $null -ne $parsed) {
    $stopReason = [string]$parsed.reason
    if ($stopReason -eq "channel_closed" -or $stopReason -eq "shutdown") {
        exit 0
    }
}

# Claude Code and Grok Build Notification hooks say which notice fired in notification_type / notificationType.
# Only blocking waits (permission_prompt, elicitation_dialog, or older Claude builds without the field)
# and idle_prompt (which only clears a stuck Running) are forwarded; informational notices such as
# auth_success or task_complete are ignored so they never show up as "waiting for input".
if (($Agent -eq "claude" -or $Agent -eq "grok") -and $Event -eq "notification") {
    if ($null -eq $parsed) {
        # Empty or unparseable stdin: never fall through to Waiting, or a broken idle_prompt
        # would falsely trap a finished turn in "waiting for user".
        exit 0
    }
    $notice = [string]$parsed.notification_type
    if ([string]::IsNullOrWhiteSpace($notice)) { $notice = [string]$parsed.notificationType }
    if ($notice -eq "permission_prompt") { $Event = "blocked" }
    elseif ($notice -eq "idle_prompt") { $Event = "idle_prompt" }
    elseif ($notice -eq "elicitation_dialog" -or ($Agent -eq "claude" -and [string]::IsNullOrWhiteSpace($notice))) { $Event = "notification" }
    else { exit 0 }
}

$sessionId = $null
$transcriptPath = $null
$cwd = (Get-Location).Path
$isResume = $false
$summary = $null
$permissionMode = $null
$model = $null
$effort = $null

if ($null -ne $parsed) {
    if ($parsed.session_id) { $sessionId = [string]$parsed.session_id }
    elseif ($parsed.sessionId) { $sessionId = [string]$parsed.sessionId }
    elseif ($parsed.thread_id) { $sessionId = [string]$parsed.thread_id }
    elseif ($parsed.'thread-id') { $sessionId = [string]$parsed.'thread-id' }
    elseif ($parsed.conversation_id) { $sessionId = [string]$parsed.conversation_id }
    elseif ($parsed.conversationId) { $sessionId = [string]$parsed.conversationId }

    if ($parsed.transcript_path) { $transcriptPath = [string]$parsed.transcript_path }
    elseif ($parsed.transcriptPath) { $transcriptPath = [string]$parsed.transcriptPath }

    if ($parsed.cwd) { $cwd = [string]$parsed.cwd }
    elseif ($parsed.workspaceRoot) { $cwd = [string]$parsed.workspaceRoot }
    elseif ($parsed.workspacePaths -and $parsed.workspacePaths.Count -gt 0) { $cwd = [string]$parsed.workspacePaths[0] }

    if ($parsed.source -and ([string]$parsed.source -match 'resume|compact|load')) { $isResume = $true }
    if ($parsed.'last-assistant-message') { $summary = [string]$parsed.'last-assistant-message' }
    elseif ($parsed.last_assistant_message) { $summary = [string]$parsed.last_assistant_message }
    elseif ($parsed.lastAssistantMessage) { $summary = [string]$parsed.lastAssistantMessage }
    elseif ($parsed.summary) { $summary = [string]$parsed.summary }
    elseif ($parsed.errorDetails) { $summary = [string]$parsed.errorDetails }
    elseif ($parsed.error_details) { $summary = [string]$parsed.error_details }
    elseif ($parsed.error) { $summary = [string]$parsed.error }

    if ($parsed.permission_mode) { $permissionMode = [string]$parsed.permission_mode }
    elseif ($parsed.permissionMode) { $permissionMode = [string]$parsed.permissionMode }

    if ($parsed.model) { $model = [string]$parsed.model }
    elseif ($parsed.modelName -and -not ([string]$parsed.modelName -ieq "auto")) { $model = [string]$parsed.modelName }
    if ($parsed.effort) { $effort = [string]$parsed.effort }
    elseif ($parsed.reasoning_effort) { $effort = [string]$parsed.reasoning_effort }
}

if ([string]::IsNullOrWhiteSpace($sessionId) -and -not [string]::IsNullOrWhiteSpace($env:GROK_SESSION_ID)) {
    $sessionId = $env:GROK_SESSION_ID
}

function Build-HookPayload([string]$tok) {
    return (@{
        token = $tok
        event = $Event
        agentType = $Agent
        worktreeId = $env:PYLON_WORKTREE_ID
        terminalKey = $env:PYLON_TERMINAL_KEY
        cwd = $cwd
        sessionId = $sessionId
        transcriptPath = $transcriptPath
        summary = $summary
        isResume = $isResume
        permissionMode = $permissionMode
        model = $model
        effort = $effort
    } | ConvertTo-Json -Compress)
}

function Invoke-PylonUiPipe([string]$targetPipe, [string]$payloadJson) {
    $pipe = $null
    try {
        $pipe = New-Object System.IO.Pipes.NamedPipeClientStream(".", $targetPipe, [System.IO.Pipes.PipeDirection]::InOut)
        $pipe.Connect(1500)
        $writer = New-Object System.IO.StreamWriter($pipe, $utf8NoBom, 4096, $true)
        $writer.AutoFlush = $true
        $reader = New-Object System.IO.StreamReader($pipe, $utf8NoBom, $false, 4096, $true)

        $writer.WriteLine($payloadJson)
        $respLine = $reader.ReadLine()
        $writer.Dispose()
        $reader.Dispose()

        if ([string]::IsNullOrWhiteSpace($respLine)) {
            return @{ status = "failed"; resp = $null }
        }

        $resp = $null
        try { $resp = $respLine | ConvertFrom-Json } catch { $resp = $null }
        if ($null -ne $resp -and $resp.matched -eq $false -and [string]$resp.message -eq "Invalid session token.") {
            return @{ status = "invalid_token"; resp = $resp }
        }

        return @{ status = "ok"; resp = $resp }
    } catch {
        return @{ status = "failed"; resp = $null }
    } finally {
        if ($null -ne $pipe) { $pipe.Dispose() }
    }
}

$body = Build-HookPayload $token

$wroteOutput = $false
$deliveredToUi = $false
if ($hasUiPipe) {
    $attempt = Invoke-PylonUiPipe $pipeName $body
    if ($attempt.status -eq "invalid_token") {
        # The GUI may have restarted between reading runtime.json and connecting (or env held a stale token).
        # Re-read runtime.json and retry once when it targets the same pipe (or default pipe).
        $fresh = Read-PylonRuntimeInfo
        if ($null -ne $fresh -and ($useRuntimeFirst -or $fresh.pipeName -eq $pipeName) -and ($fresh.token -ne $token -or $fresh.pipeName -ne $pipeName)) {
            $pipeName = $fresh.pipeName
            $token = $fresh.token
            $body = Build-HookPayload $token
            $attempt = Invoke-PylonUiPipe $pipeName $body
        }
    }

    if ($attempt.status -eq "ok") {
        $deliveredToUi = $true
        $resp = $attempt.resp
        if ($Event -eq "session_start" -and $null -ne $resp -and -not [string]::IsNullOrWhiteSpace($resp.additionalContext)) {
            if ($Agent -eq "claude") {
                $out = @{
                    hookSpecificOutput = @{
                        hookEventName = "SessionStart"
                        additionalContext = [string]$resp.additionalContext
                    }
                } | ConvertTo-Json -Depth 4 -Compress
                Write-Output $out
                $wroteOutput = $true
            } elseif ($Agent -eq "agy") {
                $out = @{
                    injectSteps = @(
                        @{
                            systemMessage = @{
                                systemMessage = [string]$resp.additionalContext
                            }
                        }
                    )
                } | ConvertTo-Json -Depth 5 -Compress
                Write-Output $out
                $wroteOutput = $true
            } elseif ($Agent -eq "grok") {
                # Grok SessionStart is observe-only; emit nothing so stdout stays clean.
            } else {
                Write-Output ([string]$resp.additionalContext)
                $wroteOutput = $true
            }
        }
    }
}

if (-not $deliveredToUi) {
    # UI pipe unavailable (e.g. TUI-only mode or Pylon UI closed while terminal daemon is running):
    # send hook event to pylon-pty-daemon with its daemon-runtime.json token so it updates shared state.json
    # immediately and buffers for UI.
    $daemonPipe = $null
    try {
        $daemonToken = ""
        $daemonPipeName = "pylon-pty-daemon"
        $daemonProfileDir = Get-PylonProfileDir
        if (-not [string]::IsNullOrWhiteSpace($daemonProfileDir)) {
            $daemonRtPath = Join-Path $daemonProfileDir ".pylon\daemon-runtime.json"
            if (Test-Path -LiteralPath $daemonRtPath) {
                try {
                    $daemonRt = Get-Content -LiteralPath $daemonRtPath -Raw -Encoding UTF8 | ConvertFrom-Json
                    if ($null -ne $daemonRt -and -not [string]::IsNullOrWhiteSpace([string]$daemonRt.token)) {
                        $daemonToken = ([string]$daemonRt.token).Trim()
                        if (-not [string]::IsNullOrWhiteSpace([string]$daemonRt.pipeName)) {
                            $daemonPipeName = ([string]$daemonRt.pipeName).Trim()
                        }
                    }
                } catch {
                    $daemonToken = ""
                }
            }
        }

        if (-not [string]::IsNullOrWhiteSpace($daemonToken)) {
            $daemonPipe = New-Object System.IO.Pipes.NamedPipeClientStream(".", $daemonPipeName, [System.IO.Pipes.PipeDirection]::InOut)
            $daemonPipe.Connect(400)
            $dWriter = New-Object System.IO.StreamWriter($daemonPipe, $utf8NoBom, 4096, $true)
            $dWriter.AutoFlush = $true
            $dWriter.NewLine = "`n"
            $dReader = New-Object System.IO.StreamReader($daemonPipe, $utf8NoBom, $false, 4096, $true)
            try {
                # Mutual auth: prove peer holds daemon token via HMAC-SHA256 challenge before sending token.
                $nonceBytes = New-Object byte[] 16
                $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
                try { $rng.GetBytes($nonceBytes) } finally { $rng.Dispose() }
                $nonce = ([System.BitConverter]::ToString($nonceBytes) -replace '-', '').ToLowerInvariant()
                $challengeEnv = @{ type = "auth_challenge"; data = $nonce } | ConvertTo-Json -Compress
                $dWriter.WriteLine($challengeEnv)
                $proofLine = $dReader.ReadLine()
                $proofObj = $null
                if (-not [string]::IsNullOrWhiteSpace($proofLine)) {
                    $proofObj = $proofLine | ConvertFrom-Json
                }
                $hmac = New-Object System.Security.Cryptography.HMACSHA256 (,$utf8NoBom.GetBytes($daemonToken))
                try {
                    $expectedBytes = $hmac.ComputeHash($utf8NoBom.GetBytes("pylon-daemon-auth:$nonce"))
                    $expectedProof = ([System.BitConverter]::ToString($expectedBytes) -replace '-', '').ToLowerInvariant()
                } finally {
                    $hmac.Dispose()
                }
                if ($null -ne $proofObj -and ([string]$proofObj.type -eq "auth_proof") -and ([string]$proofObj.data -ceq $expectedProof)) {
                    $daemonHookBody = Build-HookPayload $daemonToken
                    $envelope = @{ type = "hook_enqueue"; token = $daemonToken; data = $daemonHookBody } | ConvertTo-Json -Compress
                    $dWriter.WriteLine($envelope)
                    $null = $dReader.ReadLine()
                }
            } finally {
                $dWriter.Dispose()
                $dReader.Dispose()
            }
        }
    } catch {
        # Outside Pylon (neither UI nor daemon running): exit silently with zero side effects.
    } finally {
        if ($null -ne $daemonPipe) { $daemonPipe.Dispose() }
    }
}

if ($Agent -eq "agy" -and -not $wroteOutput) {
    Write-Output "{}"
}

exit 0
""";
}
