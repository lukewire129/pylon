using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Grove.Core.Core.Plugins;
using Grove.Core.Core.Services;

namespace Grove.Core.Core.Chat;

/// <summary>
/// 사용자 PC의 `claude` CLI를 stream-json 양방향 모드로 띄워 대화한다.
/// 프로세스는 첫 메시지를 보낼 때 시작하고, 끝나 있으면 세션 id로 --resume 해서 이어간다.
/// 인증 정보는 다루지 않는다 (사용자가 이미 로그인해 둔 claude를 그대로 쓴다).
/// </summary>
public sealed class ClaudeChatSession : IDisposable
{
    private const int StderrTailLines = 30;

    private readonly object _processGate = new();
    private readonly object _writeGate = new();
    private readonly Dictionary<string, PendingPermission> _pending = new();
    private readonly Queue<string> _stderrTail = new();
    private ClaudeStreamTranslator _translator = new();
    private Process? _process;
    private bool _disposed;

    public ClaudeChatSession(string workingDirectory)
    {
        WorkingDirectory = workingDirectory;
    }

    public string WorkingDirectory { get; }
    public string? SessionId { get; private set; }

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
            foreach (var arg in BuildArguments(SessionId))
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
            _ = Task.Run(() => ReadStdoutAsync(process));
            _ = Task.Run(() => ReadStderrAsync(process));
            return true;
        }
    }

    public static IReadOnlyList<string> BuildArguments(string? resumeSessionId)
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

        lock (_processGate)
        {
            if (ReferenceEquals(_process, process))
            {
                _process = null;
            }
        }

        if (_disposed)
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
