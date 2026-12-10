using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Grove.Core.Core.Services;

public sealed record GrovePluginTargetStatus(
    string Target,
    string ConfigPath,
    bool IsInstalled,
    string Detail,
    bool IsCliInstalled = true)
{
    public bool CanInstall => !IsInstalled;
    public string InstallButtonText => IsInstalled ? "설치됨" : "설치";
    public string CliStatusText => IsCliInstalled ? "CLI 설치됨" : "CLI 미설치";
}

public sealed record GrovePluginInstallResult(
    bool Succeeded,
    string Target,
    string ConfigPath,
    string HookScriptPath,
    string Message);

public interface IGrovePluginInstallerService
{
    string HookScriptPath { get; }
    IReadOnlyList<GrovePluginInstallResult> Install(string target);
    IReadOnlyList<GrovePluginInstallResult> Uninstall(string target);
    IReadOnlyList<GrovePluginTargetStatus> GetStatus();
}

/// <summary>
/// Installs/uninstalls lightweight Grove lifecycle hooks for Claude Code, Codex CLI, and Antigravity CLI (agy).
/// Hooks send zero-token session/state telemetry to Grove's local API and optionally inject worktree handoff context on new sessions.
/// </summary>
public sealed class GrovePluginInstallerService : IGrovePluginInstallerService
{
    private const string GroveMarker = "grove-hook.ps1";
    private const string LegacyStatusLineMarker = "grove-statusline.ps1";
    private const string CodexManagedBegin = "# >>> grove-managed hook >>>";
    private const string CodexManagedEnd = "# <<< grove-managed hook <<<";

    private readonly string _userProfileDir;
    private readonly string _hooksDir;

    public string HookScriptPath => Path.Combine(_hooksDir, GroveMarker);
    public string ClaudeSettingsPath => Path.Combine(_userProfileDir, ".claude", "settings.json");
    public string CodexConfigPath => Path.Combine(_userProfileDir, ".codex", "config.toml");
    public string AgyHookConfigPath => Path.Combine(_userProfileDir, ".gemini", "config", "hooks.json");
    private string LegacyAgyHookConfigPath => Path.Combine(_userProfileDir, ".gemini", "antigravity-cli", "hooks", "grove.json");

    public GrovePluginInstallerService(string? userProfileOverride = null, string? hooksDirectoryOverride = null)
    {
        _userProfileDir = string.IsNullOrWhiteSpace(userProfileOverride)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : Path.GetFullPath(userProfileOverride.Trim());

        _hooksDir = string.IsNullOrWhiteSpace(hooksDirectoryOverride)
            ? Path.Combine(_userProfileDir, GrovePaths.RootFolderName, "hooks")
            : Path.GetFullPath(hooksDirectoryOverride.Trim());
    }

    public IReadOnlyList<GrovePluginInstallResult> Install(string target)
    {
        var normalized = NormalizeTarget(target);
        EnsureHookScript();

        if (normalized == "all")
        {
            return
            [
                InstallClaude(),
                InstallCodex(),
                InstallAgy()
            ];
        }

        return normalized switch
        {
            "claude" => [InstallClaude()],
            "codex" => [InstallCodex()],
            "agy" => [InstallAgy()],
            _ => [new GrovePluginInstallResult(
                false,
                target,
                string.Empty,
                HookScriptPath,
                $"지원하지 않는 대상입니다: '{target}'. 사용 가능: claude, codex, agy, all")]
        };
    }

    public IReadOnlyList<GrovePluginInstallResult> Uninstall(string target)
    {
        var normalized = NormalizeTarget(target);
        if (normalized == "all")
        {
            return
            [
                UninstallClaude(),
                UninstallCodex(),
                UninstallAgy()
            ];
        }

        return normalized switch
        {
            "claude" => [UninstallClaude()],
            "codex" => [UninstallCodex()],
            "agy" => [UninstallAgy()],
            _ => [new GrovePluginInstallResult(
                false,
                target,
                string.Empty,
                HookScriptPath,
                $"지원하지 않는 대상입니다: '{target}'. 사용 가능: claude, codex, agy, all")]
        };
    }

    public IReadOnlyList<GrovePluginTargetStatus> GetStatus()
    {
        var hookExists = File.Exists(HookScriptPath);
        var claudeCli = IsExecutableOnPath("claude");
        var codexCli = IsExecutableOnPath("codex");
        var agyCli = IsExecutableOnPath("agy");

        var claudeInstalled = hookExists && FileContainsMarker(ClaudeSettingsPath);
        var items = new List<GrovePluginTargetStatus>
        {
            new(
                "claude",
                ClaudeSettingsPath,
                claudeInstalled,
                claudeInstalled ? "훅 설치됨" : "훅 미설치",
                claudeCli),
            new(
                "codex",
                CodexConfigPath,
                hookExists && FileContainsMarker(CodexConfigPath),
                hookExists && FileContainsMarker(CodexConfigPath) ? "훅 설치됨" : "훅 미설치",
                codexCli),
            new(
                "agy",
                AgyHookConfigPath,
                hookExists && FileContainsMarker(AgyHookConfigPath),
                hookExists && FileContainsMarker(AgyHookConfigPath) ? "훅 설치됨" : "훅 미설치",
                agyCli)
        };

        return items
            .OrderByDescending(i => i.IsCliInstalled)
            .ThenByDescending(i => i.IsInstalled)
            .ToList();
    }

    public static bool IsExecutableOnPath(string commandName)
    {
        try
        {
            var pathEnv = EnvironmentPath.Refresh();
            if (string.IsNullOrWhiteSpace(pathEnv))
            {
                return false;
            }

            string[] exts = OperatingSystem.IsWindows()
                ? [".exe", ".cmd", ".bat", ".ps1", ""]
                : [""];

            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = dir.Trim().Trim('"');
                if (string.IsNullOrWhiteSpace(trimmed) || !Directory.Exists(trimmed))
                {
                    continue;
                }

                foreach (var ext in exts)
                {
                    if (File.Exists(Path.Combine(trimmed, commandName + ext)))
                    {
                        return true;
                    }
                }
            }
        }
        catch
        {
            // Best-effort PATH lookup
        }

        return false;
    }

    /// <summary>True when the hook script on disk is exactly the one this build writes.</summary>
    public bool IsHookScriptCurrent() =>
        File.Exists(HookScriptPath) &&
        string.Equals(File.ReadAllText(HookScriptPath, Encoding.UTF8), BuildHookPowerShellScript(), StringComparison.Ordinal);

    public void EnsureHookScript()
    {
        Directory.CreateDirectory(_hooksDir);
        File.WriteAllText(HookScriptPath, BuildHookPowerShellScript(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private GrovePluginInstallResult InstallClaude()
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
            UpsertClaudeHook(hooks, "Stop", BuildHookCommand("claude", "stop"));

            // Clean up any previously installed grove-statusline.ps1 entry
            if (root["statusLine"]?.ToJsonString().Contains(LegacyStatusLineMarker, StringComparison.OrdinalIgnoreCase) == true)
            {
                root.Remove("statusLine");
            }

            SaveJsonObject(ClaudeSettingsPath, root);
            return new GrovePluginInstallResult(true, "claude", ClaudeSettingsPath, HookScriptPath, "Claude Code Grove 훅 설치 완료");
        }
        catch (Exception ex)
        {
            return new GrovePluginInstallResult(false, "claude", ClaudeSettingsPath, HookScriptPath, $"Claude Code 훅 설치 실패: {ex.Message}");
        }
    }

    private GrovePluginInstallResult UninstallClaude()
    {
        try
        {
            if (!File.Exists(ClaudeSettingsPath))
            {
                return new GrovePluginInstallResult(true, "claude", ClaudeSettingsPath, HookScriptPath, "Claude Code 설정 파일이 없어 제거할 항목이 없습니다.");
            }

            var root = LoadJsonObjectOrEmpty(ClaudeSettingsPath);
            if (root["hooks"] is JsonObject hooks)
            {
                foreach (var eventName in new[] { "SessionStart", "UserPromptSubmit", "Notification", "Stop" })
                {
                    RemoveGroveHookEntries(hooks, eventName);
                }
            }

            if (root["statusLine"]?.ToJsonString().Contains(LegacyStatusLineMarker, StringComparison.OrdinalIgnoreCase) == true)
            {
                root.Remove("statusLine");
            }

            SaveJsonObject(ClaudeSettingsPath, root);
            return new GrovePluginInstallResult(true, "claude", ClaudeSettingsPath, HookScriptPath, "Claude Code Grove 훅 제거 완료");
        }
        catch (Exception ex)
        {
            return new GrovePluginInstallResult(false, "claude", ClaudeSettingsPath, HookScriptPath, $"Claude Code 훅 제거 실패: {ex.Message}");
        }
    }

    private GrovePluginInstallResult InstallCodex()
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
            var cleaned = StripManagedBlock(existing, CodexManagedBegin, CodexManagedEnd).TrimEnd();

            var escapedScript = HookScriptPath.Replace("\\", "\\\\");
            var block = string.Join(Environment.NewLine,
                CodexManagedBegin,
                $"notify = [\"powershell.exe\", \"-NoProfile\", \"-ExecutionPolicy\", \"Bypass\", \"-File\", \"{escapedScript}\", \"-Agent\", \"codex\", \"-Event\", \"turn_complete\"]",
                CodexManagedEnd);

            var next = string.IsNullOrWhiteSpace(cleaned)
                ? block + Environment.NewLine
                : cleaned + Environment.NewLine + Environment.NewLine + block + Environment.NewLine;

            File.WriteAllText(CodexConfigPath, next, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return new GrovePluginInstallResult(true, "codex", CodexConfigPath, HookScriptPath, "Codex CLI Grove 훅 설치 완료");
        }
        catch (Exception ex)
        {
            return new GrovePluginInstallResult(false, "codex", CodexConfigPath, HookScriptPath, $"Codex CLI 훅 설치 실패: {ex.Message}");
        }
    }

    private GrovePluginInstallResult UninstallCodex()
    {
        try
        {
            if (!File.Exists(CodexConfigPath))
            {
                return new GrovePluginInstallResult(true, "codex", CodexConfigPath, HookScriptPath, "Codex 설정 파일이 없어 제거할 항목이 없습니다.");
            }

            var existing = File.ReadAllText(CodexConfigPath, Encoding.UTF8);
            var cleaned = StripManagedBlock(existing, CodexManagedBegin, CodexManagedEnd).TrimEnd();
            File.WriteAllText(
                CodexConfigPath,
                string.IsNullOrWhiteSpace(cleaned) ? string.Empty : cleaned + Environment.NewLine,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            return new GrovePluginInstallResult(true, "codex", CodexConfigPath, HookScriptPath, "Codex CLI Grove 훅 제거 완료");
        }
        catch (Exception ex)
        {
            return new GrovePluginInstallResult(false, "codex", CodexConfigPath, HookScriptPath, $"Codex CLI 훅 제거 실패: {ex.Message}");
        }
    }

    private GrovePluginInstallResult InstallAgy()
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
            root["grove"] = new JsonObject
            {
                ["SessionStart"] = BuildAgyHookArray("session_start"),
                ["PreInvocation"] = BuildAgyHookArray("prompt_submit"),
                ["Stop"] = BuildAgyHookArray("stop")
            };

            SaveJsonObject(AgyHookConfigPath, root);
            TryDeleteFile(LegacyAgyHookConfigPath);
            return new GrovePluginInstallResult(true, "agy", AgyHookConfigPath, HookScriptPath, "Antigravity CLI(agy) Grove 훅 설치 완료");
        }
        catch (Exception ex)
        {
            return new GrovePluginInstallResult(false, "agy", AgyHookConfigPath, HookScriptPath, $"Antigravity CLI 훅 설치 실패: {ex.Message}");
        }
    }

    private GrovePluginInstallResult UninstallAgy()
    {
        try
        {
            if (File.Exists(AgyHookConfigPath))
            {
                var root = LoadJsonObjectOrEmpty(AgyHookConfigPath);
                root.Remove("grove");
                SaveJsonObject(AgyHookConfigPath, root);
            }

            TryDeleteFile(LegacyAgyHookConfigPath);
            return new GrovePluginInstallResult(true, "agy", AgyHookConfigPath, HookScriptPath, "Antigravity CLI(agy) Grove 훅 제거 완료");
        }
        catch (Exception ex)
        {
            return new GrovePluginInstallResult(false, "agy", AgyHookConfigPath, HookScriptPath, $"Antigravity CLI 훅 제거 실패: {ex.Message}");
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort legacy cleanup
        }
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

    private static void UpsertClaudeHook(JsonObject hooksObj, string eventName, string command)
    {
        var arr = hooksObj[eventName] as JsonArray ?? new JsonArray();
        hooksObj[eventName] = arr;

        // Remove any previous Grove entry so reinstall is idempotent
        for (var i = arr.Count - 1; i >= 0; i--)
        {
            if (arr[i]?.ToJsonString().Contains(GroveMarker, StringComparison.OrdinalIgnoreCase) == true)
            {
                arr.RemoveAt(i);
            }
        }

        arr.Add(new JsonObject
        {
            ["hooks"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "command",
                    ["command"] = command
                }
            }
        });
    }

    private static void RemoveGroveHookEntries(JsonObject hooksObj, string eventName)
    {
        if (hooksObj[eventName] is not JsonArray arr)
        {
            return;
        }

        for (var i = arr.Count - 1; i >= 0; i--)
        {
            if (arr[i]?.ToJsonString().Contains(GroveMarker, StringComparison.OrdinalIgnoreCase) == true)
            {
                arr.RemoveAt(i);
            }
        }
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
            return text[..startIdx];
        }

        var afterEnd = endIdx + endMarker.Length;
        return (text[..startIdx] + text[afterEnd..]).Trim();
    }

    private static bool FileContainsMarker(string path) => FileContainsText(path, GroveMarker);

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

# Only sessions launched from a Grove terminal are tracked (resume target, run status, context handoff).
# Agents started elsewhere (VS Code, Orca, a plain terminal) in a registered folder are left alone.
$launchedByGrove = $false
foreach ($name in @("GROVE_SESSION", "GROVE_WORKTREE_ID", "GROVE_PIPE_NAME", "GROVE_API_TOKEN", "AGENTIDE_TOKEN")) {
    if (-not [string]::IsNullOrWhiteSpace([Environment]::GetEnvironmentVariable($name))) { $launchedByGrove = $true; break }
}
if (-not $launchedByGrove) {
    if ($Agent -eq "agy") { Write-Output "{}" }
    exit 0
}

$pipeName = $env:GROVE_PIPE_NAME
$token = $env:GROVE_API_TOKEN
if ([string]::IsNullOrWhiteSpace($token)) {
    $token = $env:AGENTIDE_TOKEN
}
if ([string]::IsNullOrWhiteSpace($pipeName) -or [string]::IsNullOrWhiteSpace($token)) {
    $rtPath = Join-Path $HOME ".grove\runtime.json"
    if (Test-Path $rtPath) {
        try {
            $rt = Get-Content -Raw -Path $rtPath | ConvertFrom-Json
            if ($rt.pipeName) { $pipeName = [string]$rt.pipeName }
            if ($rt.token) { $token = [string]$rt.token }
        } catch { }
    }
}

$hasUiPipe = -not [string]::IsNullOrWhiteSpace($pipeName) -and -not [string]::IsNullOrWhiteSpace($token)

$rawInput = $PayloadArg
if ([string]::IsNullOrWhiteSpace($rawInput) -and [Console]::IsInputRedirected) {
    $rawInput = [Console]::In.ReadToEnd()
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

$sessionId = $null
$transcriptPath = $null
$cwd = (Get-Location).Path
$isResume = $false
$summary = $null

if ($null -ne $parsed) {
    if ($parsed.session_id) { $sessionId = [string]$parsed.session_id }
    elseif ($parsed.thread_id) { $sessionId = [string]$parsed.thread_id }
    elseif ($parsed.'thread-id') { $sessionId = [string]$parsed.'thread-id' }
    elseif ($parsed.conversation_id) { $sessionId = [string]$parsed.conversation_id }
    elseif ($parsed.conversationId) { $sessionId = [string]$parsed.conversationId }

    if ($parsed.transcript_path) { $transcriptPath = [string]$parsed.transcript_path }
    elseif ($parsed.transcriptPath) { $transcriptPath = [string]$parsed.transcriptPath }

    if ($parsed.cwd) { $cwd = [string]$parsed.cwd }
    elseif ($parsed.workspacePaths -and $parsed.workspacePaths.Count -gt 0) { $cwd = [string]$parsed.workspacePaths[0] }

    if ($parsed.source -and ([string]$parsed.source -match 'resume|compact')) { $isResume = $true }
    if ($parsed.'last-assistant-message') { $summary = [string]$parsed.'last-assistant-message' }
    elseif ($parsed.summary) { $summary = [string]$parsed.summary }
}

$body = @{
    token = $token
    event = $Event
    agentType = $Agent
    worktreeId = $env:GROVE_WORKTREE_ID
    cwd = $cwd
    sessionId = $sessionId
    transcriptPath = $transcriptPath
    summary = $summary
    isResume = $isResume
} | ConvertTo-Json -Compress

$pipe = $null
$wroteOutput = $false
$deliveredToUi = $false
if ($hasUiPipe) {
    try {
        $pipe = New-Object System.IO.Pipes.NamedPipeClientStream(".", $pipeName, [System.IO.Pipes.PipeDirection]::InOut)
        $pipe.Connect(1500)
        $utf8 = New-Object System.Text.UTF8Encoding($false)
        $writer = New-Object System.IO.StreamWriter($pipe, $utf8, 4096, $true)
        $writer.AutoFlush = $true
        $reader = New-Object System.IO.StreamReader($pipe, $utf8, $false, 4096, $true)

        $writer.WriteLine($body)
        $respLine = $reader.ReadLine()
        $writer.Dispose()
        $reader.Dispose()
        $deliveredToUi = $true

        if ($Event -eq "session_start" -and -not [string]::IsNullOrWhiteSpace($respLine)) {
            $resp = $respLine | ConvertFrom-Json
            if ($null -ne $resp -and -not [string]::IsNullOrWhiteSpace($resp.additionalContext)) {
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
                } else {
                    Write-Output ([string]$resp.additionalContext)
                    $wroteOutput = $true
                }
            }
        }
    } catch {
        $deliveredToUi = $false
    } finally {
        if ($null -ne $pipe) { $pipe.Dispose() }
    }
}

if (-not $deliveredToUi) {
    # UI pipe unavailable (e.g. TUI-only mode or Grove UI closed while terminal daemon is running):
    # send hook event to grove-pty-daemon so it updates shared state.json immediately and buffers for UI.
    $daemonPipe = $null
    try {
        $daemonPipe = New-Object System.IO.Pipes.NamedPipeClientStream(".", "grove-pty-daemon", [System.IO.Pipes.PipeDirection]::InOut)
        $daemonPipe.Connect(400)
        $utf8 = New-Object System.Text.UTF8Encoding($false)
        $dWriter = New-Object System.IO.StreamWriter($daemonPipe, $utf8, 4096, $true)
        $dWriter.AutoFlush = $true
        $dReader = New-Object System.IO.StreamReader($daemonPipe, $utf8, $false, 4096, $true)
        $envelope = @{ type = "hook_enqueue"; data = $body } | ConvertTo-Json -Compress
        $dWriter.WriteLine($envelope)
        $null = $dReader.ReadLine()
        $dWriter.Dispose()
        $dReader.Dispose()
    } catch {
        # Outside Grove (neither UI nor daemon running): exit silently with zero side effects.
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
