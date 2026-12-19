using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Pylon.Core.Plugins;
using Pylon.Core.Services;

namespace Pylon.Core.Chat;

/// <summary>
/// 사용자 PC의 `claude` CLI를 stream-json 양방향 모드로 띄워 대화한다.
/// 프로세스는 첫 메시지를 보낼 때 시작하고, 끝나 있으면 세션 id로 --resume 해서 이어간다.
/// 인증 정보는 다루지 않는다 (사용자가 이미 로그인해 둔 claude를 그대로 쓴다).
/// </summary>
public sealed class ClaudeChatSession : IAgentChatSession
{
    private const int StderrTailLines = 30;

    private readonly object _processGate = new();
    private readonly object _writeGate = new();
    private readonly Dictionary<string, PendingPermission> _pending = new();
    private readonly Queue<string> _stderrTail = new();
    private readonly Dictionary<string, TaskCompletionSource<JsonNode?>> _waiters = new();
    private JsonNode? _initializeResponse;
    private ClaudeStreamTranslator _translator = new();
    private Process? _process;
    private Process? _stopping;
    private bool _disposed;

    public ClaudeChatSession(string workingDirectory)
    {
        WorkingDirectory = workingDirectory;
    }

    public Pylon.Core.Domain.AgentType Agent => Pylon.Core.Domain.AgentType.Claude;

    public string WorkingDirectory { get; }
    public string? SessionId { get; private set; }

    /// <summary>null 이면 사용자의 Claude 설정을 따른다. 그 외: default | acceptEdits | auto | plan.</summary>
    public string? PermissionMode { get; private set; }

    /// <summary>auto 는 Claude 가 안전한 작업은 스스로 승인하고 위험한 것만 묻는다. 모든 확인을 건너뛰는 bypassPermissions 는 제공하지 않는다.</summary>
    public static bool IsValidPermissionMode(string? mode) =>
        mode is null or "default" or "acceptEdits" or "auto" or "plan";

    /// <summary>null 이면 Claude 기본 모델. 선택한 모델은 다음에 프로세스를 띄울 때 --model 로 넘긴다.</summary>
    public string? Model { get; private set; }

    /// <summary>앱을 다시 켠 뒤 이전 대화를 이어가려고 저장된 값을 되돌릴 때 쓴다 (프로세스는 아직 없다).</summary>
    public void Restore(string? sessionId, string? permissionMode, string? model = null)
    {
        SessionId = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId;
        PermissionMode = IsValidPermissionMode(permissionMode) ? permissionMode : null;
        Model = string.IsNullOrWhiteSpace(model) ? null : model;
    }

    /// <summary>
    /// 슬래시 메뉴와 모델 선택에 쓸 목록(명령/스킬/모델)을 가져온다. 프로세스가 아직 없으면 띄운다.
    /// 프로세스당 한 번만 물어보고 결과를 보관한다.
    /// </summary>
    public async Task<JsonObject> LoadCatalogAsync()
    {
        var response = _initializeResponse ??= await RequestAsync("initialize", null, TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        return ClaudeSlashCatalog.ToUiEvent(response);
    }

    public async Task<JsonObject> LoadMcpStatusAsync() =>
        ClaudeSlashCatalog.McpToUiEvent(await RequestAsync("mcp_status", null, TimeSpan.FromSeconds(30)).ConfigureAwait(false));

    /// <summary>MCP 서버에 다시 연결한다. 서버를 못 찾거나 연결에 실패하면 예외로 알린다.</summary>
    public Task ReconnectMcpAsync(string serverName) =>
        RequestAsync("mcp_reconnect", new JsonObject { ["serverName"] = serverName }, TimeSpan.FromSeconds(60));

    /// <summary>MCP 서버를 켜거나 끈다 (끄면 이 대화에서 그 서버의 도구를 쓰지 않는다).</summary>
    public Task SetMcpEnabledAsync(string serverName, bool enabled) =>
        RequestAsync("mcp_toggle", new JsonObject { ["serverName"] = serverName, ["enabled"] = enabled }, TimeSpan.FromSeconds(60));

    /// <summary>모델을 바꾼다. 실행 중이면 바로 바꾸고 실제 모델 이름을 돌려주며, 아니면 다음 실행부터 적용한다.</summary>
    public async Task<string?> SetModelAsync(string? model)
    {
        var value = string.IsNullOrWhiteSpace(model) || model == "default" ? null : model;
        Model = value;
        bool running;
        lock (_processGate)
        {
            running = _process is { HasExited: false };
        }

        if (!running)
        {
            return value;
        }

        var response = await RequestAsync("set_model", new JsonObject { ["model"] = value ?? "default" }, TimeSpan.FromSeconds(20)).ConfigureAwait(false);
        return response?["model"]?.GetValue<string>() ?? value;
    }

    /// <summary>
    /// 입력창 아래에 보일 지금의 모델과 effort. 프로세스가 떠 있을 때만 claude 에 물어보고(get_settings 의 applied),
    /// 아니면 띄우지 않고 저장된 모델만 돌려준다 (effort 는 모름 = null). 실패해도 예외 없이 아는 값만 돌려준다.
    /// </summary>
    public async Task<JsonObject> LoadSessionInfoAsync()
    {
        string? model = Model, effort = null;
        bool running;
        lock (_processGate)
        {
            running = _process is { HasExited: false };
        }

        if (running)
        {
            try
            {
                var applied = (await RequestAsync("get_settings", null, TimeSpan.FromSeconds(10)).ConfigureAwait(false))?["applied"];
                model = (applied?["model"] as JsonValue)?.TryGetValue<string>(out var m) == true && m.Length > 0 ? m : model;
                effort = (applied?["effort"] as JsonValue)?.TryGetValue<string>(out var e) == true && e.Length > 0 ? e : null;
            }
            catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or IOException)
            {
                // 표시용 정보라 실패해도 조용히 아는 값만 보낸다.
            }
        }

        return new JsonObject { ["type"] = "sessionInfo", ["model"] = model, ["effort"] = effort };
    }

    /// <summary>control 요청을 보내고 같은 request_id 의 응답을 기다린다. 오류 응답·종료·시간 초과는 예외로 알린다.</summary>
    private async Task<JsonNode?> RequestAsync(string subtype, JsonObject? extra, TimeSpan timeout)
    {
        if (!EnsureStarted())
        {
            throw new InvalidOperationException("claude를 시작할 수 없습니다.");
        }

        var id = Guid.NewGuid().ToString();
        var waiter = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_waiters)
        {
            _waiters[id] = waiter;
        }

        var request = extra?.DeepClone() as JsonObject ?? new JsonObject();
        request["subtype"] = subtype;
        Write(new JsonObject { ["type"] = "control_request", ["request_id"] = id, ["request"] = request });

        try
        {
            if (await Task.WhenAny(waiter.Task, Task.Delay(timeout)).ConfigureAwait(false) != waiter.Task)
            {
                throw new TimeoutException($"claude가 '{subtype}' 요청에 응답하지 않습니다.");
            }

            return await waiter.Task.ConfigureAwait(false);
        }
        finally
        {
            lock (_waiters)
            {
                _waiters.Remove(id);
            }
        }
    }

    private void CompleteWaiter(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!root.TryGetProperty("response", out var response) ||
                !response.TryGetProperty("request_id", out var idEl) || idEl.GetString() is not { } id)
            {
                return;
            }

            TaskCompletionSource<JsonNode?>? waiter;
            lock (_waiters)
            {
                _waiters.TryGetValue(id, out waiter);
            }

            if (waiter is null)
            {
                return;   // 우리가 응답을 기다리지 않는 요청(interrupt 등)의 응답
            }

            if (response.TryGetProperty("subtype", out var st) && st.GetString() == "error")
            {
                var error = response.TryGetProperty("error", out var er) ? er.GetString() : null;
                waiter.TrySetException(new InvalidOperationException(error ?? "claude가 요청을 거부했습니다."));
                return;
            }

            waiter.TrySetResult(response.TryGetProperty("response", out var body) ? JsonNode.Parse(body.GetRawText()) : null);
        }
        catch (JsonException)
        {
            // ignore
        }
    }

    private void FailWaiters()
    {
        TaskCompletionSource<JsonNode?>[] pending;
        lock (_waiters)
        {
            pending = _waiters.Values.ToArray();
            _waiters.Clear();
        }

        foreach (var waiter in pending)
        {
            waiter.TrySetException(new InvalidOperationException("claude 프로세스가 종료되었습니다."));
        }
    }

    /// <summary>실행 중이면 control 요청으로 바로 바꾸고, "설정 따름"으로 돌아갈 때는 프로세스를 다시 띄워야 하므로 멈춘다.</summary>
    public void SetPermissionMode(string? mode)
    {
        if (!IsValidPermissionMode(mode) || mode == PermissionMode)
        {
            return;
        }

        PermissionMode = mode;
        bool running;
        lock (_processGate)
        {
            running = _process is { HasExited: false };
        }

        if (!running)
        {
            return;
        }

        if (mode is null)
        {
            StopProcess(); // 다음 메시지에서 --resume 으로 다시 뜨며 사용자 설정을 따른다.
            return;
        }

        Write(new JsonObject
        {
            ["type"] = "control_request",
            ["request_id"] = Guid.NewGuid().ToString(),
            ["request"] = new JsonObject { ["subtype"] = "set_permission_mode", ["mode"] = mode }
        });
    }

    /// <summary>지금 대화를 끝내고 빈 대화로 시작한다.</summary>
    public void StartNewConversation()
    {
        StopProcess();
        SessionId = null;
    }

    /// <summary>이전 세션으로 갈아탄다. 다음 메시지에서 그 세션을 --resume 한다.</summary>
    public void ResumeFrom(string sessionId)
    {
        StopProcess();
        SessionId = sessionId;
    }

    /// <summary>프로세스를 의도적으로 멈춘다. 종료 알림(exited)은 내지 않고, 대기 중이던 권한 요청은 취소로 알린다.</summary>
    public void StopProcess()
    {
        Process? process;
        lock (_processGate)
        {
            process = _process;
            _process = null;
            _stopping = process;
        }

        string[] orphaned;
        lock (_pending)
        {
            orphaned = _pending.Keys.ToArray();
            _pending.Clear();
        }

        foreach (var requestId in orphaned)
        {
            Raise(new JsonObject { ["type"] = "permissionCancel", ["requestId"] = requestId });
        }

        if (process is null)
        {
            return;
        }

        // 화면에는 보이지 않는다. 다음 프로세스의 사용량 누적값은 0부터 다시 시작하므로 집계가 기준을 초기화한다.
        Raise(new JsonObject { ["type"] = "processEnd" });

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // 이미 끝남.
        }
    }

    /// <summary>화면에 보낼 이벤트. 백그라운드 스레드에서 호출된다.</summary>
    public event Action<JsonObject>? UiEvent;

    public void SendUserMessage(string text)
    {
        if (!EnsureStarted())
        {
            return;
        }

        var message = new JsonObject
        {
            ["type"] = "user",
            ["message"] = new JsonObject { ["role"] = "user", ["content"] = text }
        };
        Write(message);
    }

    public void RespondPermission(string requestId, bool allow, bool remember, string? denyMessage = null)
    {
        PendingPermission? pending;
        lock (_pending)
        {
            if (!_pending.Remove(requestId, out pending))
            {
                return;
            }
        }

        var decision = new JsonObject();
        if (allow)
        {
            decision["behavior"] = "allow";
            decision["updatedInput"] = pending.Input?.DeepClone() ?? new JsonObject();
            if (remember && pending.Suggestions is not null)
            {
                decision["updatedPermissions"] = pending.Suggestions.DeepClone();
            }
        }
        else
        {
            decision["behavior"] = "deny";
            decision["message"] = string.IsNullOrWhiteSpace(denyMessage) ? "사용자가 거부했습니다." : denyMessage;
        }

        WriteControlResponse(requestId, decision);
    }

    public void Interrupt()
    {
        Write(new JsonObject
        {
            ["type"] = "control_request",
            ["request_id"] = Guid.NewGuid().ToString(),
            ["request"] = new JsonObject { ["subtype"] = "interrupt" }
        });
    }

    private bool EnsureStarted()
    {
        lock (_processGate)
        {
            if (_disposed)
            {
                return false;
            }

            if (_process is { HasExited: false })
            {
                return true;
            }

            var exe = ClaudeLocator.Find();
            if (exe is null)
            {
                Raise(Error("claude 실행 파일을 찾을 수 없습니다. Claude Code가 설치되어 있고 PATH에 있는지 확인하세요."));
                return false;
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = WorkingDirectory,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false)
            };
            ChatRunStateTranslator.StripPylonHookEnvironment(startInfo);
            foreach (var arg in BuildArguments(SessionId, PermissionMode, Model))
            {
                startInfo.ArgumentList.Add(arg);
            }

            Process process;
            try
            {
                process = Process.Start(startInfo) ?? throw new InvalidOperationException("프로세스를 시작하지 못했습니다.");
            }
            catch (Exception ex)
            {
                Raise(Error($"claude를 시작하지 못했습니다: {ex.Message}"));
                return false;
            }

            JobObjectPluginProcessLauncher.TryAssignToKillOnCloseJob(process);
            _translator = new ClaudeStreamTranslator();
            lock (_pending)
            {
                _pending.Clear();
            }

            lock (_stderrTail)
            {
                _stderrTail.Clear();
            }

            _process = process;
            _initializeResponse = null;
            _ = Task.Run(() => ReadStdoutAsync(process));
            _ = Task.Run(() => ReadStderrAsync(process));
            return true;
        }
    }

    public static IReadOnlyList<string> BuildArguments(string? resumeSessionId, string? permissionMode = null, string? model = null)
    {
        var args = new List<string>
        {
            "-p",
            "--output-format", "stream-json",
            "--input-format", "stream-json",
            "--verbose",
            "--include-partial-messages",
            "--permission-prompt-tool", "stdio",
            // 질문 도구는 아직 화면이 없으므로 막아 둔다.
            "--disallowedTools", "AskUserQuestion"
        };
        if (IsValidPermissionMode(permissionMode) && permissionMode is not null)
        {
            args.Add("--permission-mode");
            args.Add(permissionMode);
        }

        if (!string.IsNullOrWhiteSpace(model))
        {
            args.Add("--model");
            args.Add(model);
        }

        if (!string.IsNullOrWhiteSpace(resumeSessionId))
        {
            args.Add("--resume");
            args.Add(resumeSessionId);
        }

        return args;
    }

    private async Task ReadStdoutAsync(Process process)
    {
        try
        {
            string? line;
            while ((line = await process.StandardOutput.ReadLineAsync().ConfigureAwait(false)) is not null)
            {
                HandleLine(line);
            }
        }
        catch (Exception)
        {
            // 프로세스가 끝나며 스트림이 닫힌 경우.
        }

        try
        {
            await process.WaitForExitAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // ignore
        }

        var exitCode = -1;
        try { exitCode = process.ExitCode; } catch { /* disposed */ }
        FailWaiters();

        lock (_processGate)
        {
            if (ReferenceEquals(_process, process))
            {
                _process = null;
            }
        }

        if (_disposed || ReferenceEquals(_stopping, process))
        {
            return;
        }

        string tail;
        lock (_stderrTail)
        {
            tail = string.Join("\n", _stderrTail);
        }

        Raise(new JsonObject
        {
            ["type"] = "exited",
            ["code"] = exitCode,
            ["stderr"] = tail
        });
    }

    private async Task ReadStderrAsync(Process process)
    {
        try
        {
            string? line;
            while ((line = await process.StandardError.ReadLineAsync().ConfigureAwait(false)) is not null)
            {
                lock (_stderrTail)
                {
                    _stderrTail.Enqueue(line);
                    while (_stderrTail.Count > StderrTailLines)
                    {
                        _stderrTail.Dequeue();
                    }
                }
            }
        }
        catch (Exception)
        {
            // ignore
        }
    }

    private void HandleLine(string line)
    {
        if (line.Contains("\"control_request\"", StringComparison.Ordinal))
        {
            RememberOrRejectControlRequest(line);
        }
        else if (line.Contains("\"control_response\"", StringComparison.Ordinal))
        {
            CompleteWaiter(line);
        }

        foreach (var evt in _translator.Translate(line))
        {
            if (evt["type"]?.GetValue<string>() == "session" && evt["sessionId"]?.GetValue<string>() is { Length: > 0 } sid)
            {
                SessionId = sid;
            }

            Raise(evt);
        }
    }

    /// <summary>권한 요청은 응답할 때 원래 입력과 제안이 필요하므로 보관한다. 모르는 요청은 에러로 답해 CLI가 멈추지 않게 한다.</summary>
    private void RememberOrRejectControlRequest(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var type) || type.GetString() != "control_request" ||
                !root.TryGetProperty("request_id", out var idEl) || idEl.GetString() is not { } requestId ||
                !root.TryGetProperty("request", out var request))
            {
                return;
            }

            var subtype = request.TryGetProperty("subtype", out var st) ? st.GetString() : null;
            if (subtype == "can_use_tool")
            {
                JsonNode? input = request.TryGetProperty("input", out var inputEl) ? JsonNode.Parse(inputEl.GetRawText()) : null;
                JsonNode? suggestions = request.TryGetProperty("permission_suggestions", out var s) && s.ValueKind == JsonValueKind.Array
                    ? JsonNode.Parse(s.GetRawText())
                    : null;
                lock (_pending)
                {
                    _pending[requestId] = new PendingPermission(input, suggestions);
                }

                return;
            }

            Write(new JsonObject
            {
                ["type"] = "control_response",
                ["response"] = new JsonObject
                {
                    ["subtype"] = "error",
                    ["request_id"] = requestId,
                    ["error"] = $"지원하지 않는 요청입니다: {subtype}"
                }
            });
        }
        catch (JsonException)
        {
            // ignore
        }
    }

    private void WriteControlResponse(string requestId, JsonObject decision)
    {
        Write(new JsonObject
        {
            ["type"] = "control_response",
            ["response"] = new JsonObject
            {
                ["subtype"] = "success",
                ["request_id"] = requestId,
                ["response"] = decision
            }
        });
    }

    private void Write(JsonObject message)
    {
        Process? process;
        lock (_processGate)
        {
            process = _process;
        }

        if (process is null)
        {
            return;
        }

        try
        {
            lock (_writeGate)
            {
                process.StandardInput.WriteLine(message.ToJsonString());
                process.StandardInput.Flush();
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
            Raise(Error($"claude에 메시지를 보내지 못했습니다: {ex.Message}"));
        }
    }

    private void Raise(JsonObject evt) => UiEvent?.Invoke(evt);

    private static JsonObject Error(string message) => new() { ["type"] = "error", ["message"] = message };

    public void Dispose()
    {
        Process? process;
        lock (_processGate)
        {
            _disposed = true;
            process = _process;
            _process = null;
        }

        if (process is null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // 이미 끝남.
        }

        process.Dispose();
    }

    private sealed record PendingPermission(JsonNode? Input, JsonNode? Suggestions);
}

/// <summary>PATH에서 claude 실행 파일을 찾는다. GUI 앱의 오래된 PATH를 피하려고 레지스트리 PATH를 먼저 합친다.</summary>
internal static class ClaudeLocator
{
    public static string? Find()
    {
        var pathVar = EnvironmentPath.Refresh();
        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var name in new[] { "claude.exe", "claude.cmd" })
            {
                try
                {
                    var candidate = Path.Combine(dir.Trim().Trim('"'), name);
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
                catch (ArgumentException)
                {
                    // 잘못된 PATH 항목.
                }
            }
        }

        var fallback = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "claude.exe");
        return File.Exists(fallback) ? fallback : null;
    }
}
