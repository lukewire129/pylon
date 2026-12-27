using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Pylon.Core.Domain;
using Pylon.Core.Plugins;

namespace Pylon.Core.Chat;

/// <summary>
/// `agy acp --stdio` (Antigravity CLI ACP 서버) 와 JSON-RPC 로 대화한다.
/// 권한 요청(`session/request_permission`), 취소(`session/cancel`), 모드(`session/set_mode`),
/// 모델(`session/set_model`), 세션 이어하기(`session/resume`)를 프로토콜로 직접 주고받는다.
/// </summary>
public sealed class AgyChatSession : IAgentChatSession
{
    private const int StderrTailLines = 30;
    private static readonly SemaphoreSlim ModelsGate = new(1, 1);
    private static IReadOnlyList<(string Value, string Name)>? s_models;

    private readonly object _processGate = new();
    private readonly object _writeGate = new();
    private readonly SemaphoreSlim _initGate = new(1, 1);
    private readonly SemaphoreSlim _turnGate = new(1, 1);
    private readonly Dictionary<string, TaskCompletionSource<RpcOutcome>> _waiters = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingPermission> _pendingPermissions = new(StringComparer.Ordinal);
    private readonly HashSet<Process> _stoppingProcesses = new(ReferenceEqualityComparer.Instance);
    private readonly Queue<string> _stderrTail = new();

    private AgyAcpTranslator _translator = new();
    private Process? _process;
    private string? _activeSessionId;
    private string? _initialModelId;
    private string? _currentModelId;
    private IReadOnlyList<(string Value, string Name)>? _sessionModels;
    private IReadOnlyList<(string Name, string Description)> _availableCommands = [];
    private int _nextRpcId;
    private int _promptInFlight;
    private int _queuedOrActiveTurns;
    private long _cancelGeneration;
    private bool _disposed;

    public AgyChatSession(string workingDirectory)
    {
        WorkingDirectory = workingDirectory;
    }

    public AgentType Agent => AgentType.Agy;

    public string WorkingDirectory { get; }

    public string? SessionId { get; private set; }

    public string? PermissionMode { get; private set; }

    public string? Model { get; private set; }

    public event Action<JsonObject>? UiEvent;

    /// <summary>화면의 권한 모드를 agy ACP `session/set_mode` 값으로 바꾼다. null 은 agy 기본 설정을 따른다.</summary>
    public static string? ToAgyMode(string? mode) => mode switch
    {
        "default" => "default",
        "acceptEdits" => "accept-edits",
        "auto" => "auto",
        "plan" => "plan",
        _ => null
    };

    public static IReadOnlyList<string> BuildArguments() => ["acp", "--stdio"];

    public void Restore(string? sessionId, string? permissionMode, string? model = null)
    {
        SessionId = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId.Trim();
        PermissionMode = ClaudeChatSession.IsValidPermissionMode(permissionMode) ? permissionMode : null;
        Model = string.IsNullOrWhiteSpace(model) ? null : model.Trim();
    }

    public void SendUserMessage(string text)
    {
        var generation = Volatile.Read(ref _cancelGeneration);
        Interlocked.Increment(ref _queuedOrActiveTurns);
        _ = Task.Run(() => SendUserMessageAsync(text, generation));
    }

    public void RespondPermission(string requestId, bool allow, bool remember, string? denyMessage = null)
    {
        PendingPermission? pending;
        lock (_pendingPermissions)
        {
            if (!_pendingPermissions.Remove(requestId, out pending))
            {
                return;
            }
        }

        var optionId = AgyAcpTranslator.SelectPermissionOption(pending.Options, allow, remember);
        var outcome = optionId is not null
            ? new JsonObject { ["outcome"] = "selected", ["optionId"] = optionId }
            : new JsonObject { ["outcome"] = "cancelled" };

        WriteMessage(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = pending.RpcId.DeepClone(),
            ["result"] = new JsonObject { ["outcome"] = outcome }
        });
    }

    public void Interrupt()
    {
        Interlocked.Increment(ref _cancelGeneration);
        CancelAllPendingPermissions(emitCancelEvents: true, sendRpcCancel: true);

        string? sid;
        bool running;
        lock (_processGate)
        {
            sid = _activeSessionId;
            running = _process is { HasExited: false };
        }

        if (!running)
        {
            // 아직 프로세스 기동 전(Task.Run 진입 전) 취소됐다면 진행 표시와 실행 상태를 정리한다.
            if (Volatile.Read(ref _queuedOrActiveTurns) > 0)
            {
                Raise(InterruptedTurnEnd());
            }

            return;
        }

        if (sid is not null && Volatile.Read(ref _promptInFlight) != 0)
        {
            WriteMessage(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = "session/cancel",
                ["params"] = new JsonObject { ["sessionId"] = sid }
            });
            return;
        }

        // 아직 session/new·resume 초기화 도중이거나 prompt 응답을 받을 수 없는 상태면 프로세스를 멈춘다.
        // StopProcess() 가 processEnd 를 보내 화면의 진행 표시와 실행 상태를 정리한다.
        StopProcess();
    }

    public void SetPermissionMode(string? mode)
    {
        if (!ClaudeChatSession.IsValidPermissionMode(mode) || mode == PermissionMode)
        {
            return;
        }

        PermissionMode = mode;

        string? sid;
        bool running;
        lock (_processGate)
        {
            sid = _activeSessionId;
            running = _process is { HasExited: false };
        }

        if (!running || sid is null)
        {
            return;
        }

        if (mode is null)
        {
            // "설정 따름"으로 돌아가면 다음 메시지에서 agy 기본 설정으로 다시 띄운다.
            StopProcess();
            return;
        }

        if (ToAgyMode(mode) is { } modeId)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await RequestAsync("session/set_mode", new JsonObject
                    {
                        ["sessionId"] = sid,
                        ["modeId"] = modeId
                    }, TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                }
                catch
                {
                    // 프로세스가 이미 종료됐거나 모드 변경이 취소된 경우.
                }
            });
        }
    }

    public async Task<string?> SetModelAsync(string? model)
    {
        var value = string.IsNullOrWhiteSpace(model) || model == "default" ? null : model.Trim();
        Model = value;

        string? sid;
        string? initialModel;
        bool running;
        lock (_processGate)
        {
            sid = _activeSessionId;
            initialModel = _initialModelId;
            running = _process is { HasExited: false };
        }

        if (running && sid is not null)
        {
            var target = value ?? initialModel;
            if (!string.IsNullOrWhiteSpace(target))
            {
                await RequestAsync("session/set_model", new JsonObject
                {
                    ["sessionId"] = sid,
                    ["modelId"] = target
                }, TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                lock (_processGate)
                {
                    _currentModelId = target;
                    _translator.Model = target;
                }

                return target;
            }
        }

        lock (_processGate)
        {
            _translator.Model = value ?? _currentModelId;
        }

        return value;
    }

    public void StartNewConversation()
    {
        Interlocked.Increment(ref _cancelGeneration);
        StopProcess();
        SessionId = null;
    }

    public void ResumeFrom(string sessionId)
    {
        Interlocked.Increment(ref _cancelGeneration);
        StopProcess();
        SessionId = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId.Trim();
    }

    public async Task<JsonObject> LoadCatalogAsync()
    {
        IReadOnlyList<(string Value, string Name)>? models;
        IReadOnlyList<(string Name, string Description)> commands;
        lock (_processGate)
        {
            models = _sessionModels;
            commands = _availableCommands;
        }

        models ??= await LoadModelsFromCliAsync().ConfigureAwait(false);

        var commandArray = new JsonArray();
        foreach (var (name, description) in commands)
        {
            commandArray.Add(new JsonObject
            {
                ["name"] = name,
                ["description"] = description,
                ["hint"] = string.Empty,
                ["kind"] = "command"
            });
        }

        var modelArray = new JsonArray();
        foreach (var (value, name) in models)
        {
            modelArray.Add(new JsonObject
            {
                ["value"] = value,
                ["name"] = name,
                ["description"] = string.Empty
            });
        }

        return new JsonObject
        {
            ["type"] = "slashCatalog",
            ["commands"] = commandArray,
            ["models"] = modelArray
        };
    }

    public Task<JsonObject> LoadSessionInfoAsync()
    {
        string? model;
        lock (_processGate)
        {
            model = Model ?? _currentModelId;
        }

        return Task.FromResult(new JsonObject
        {
            ["type"] = "sessionInfo",
            ["model"] = model,
            ["effort"] = null
        });
    }

    public Task<JsonObject> LoadMcpStatusAsync() => throw McpUnsupported();

    public Task ReconnectMcpAsync(string serverName) => throw McpUnsupported();

    public Task SetMcpEnabledAsync(string serverName, bool enabled) => throw McpUnsupported();

    private static InvalidOperationException McpUnsupported() =>
        new("Antigravity Chat 에서는 MCP 패널을 아직 지원하지 않습니다. 터미널에서 `agy mcp list` 로 확인하세요.");

    /// <summary>`agy models` 출력: "Fetching available models..." 다음에 한 줄씩 "모델id\t표시 이름".</summary>
    public static IReadOnlyList<(string Value, string Name)> ParseModels(string output)
    {
        var models = new List<(string, string)>();
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var tab = line.IndexOf('\t');
            if (tab <= 0)
            {
                continue;
            }

            var value = line[..tab].Trim();
            var name = line[(tab + 1)..].Trim();
            if (value.Length > 0 && !value.Contains(' '))
            {
                models.Add((value, name.Length > 0 ? name : value));
            }
        }

        return models;
    }

    private async Task SendUserMessageAsync(string text, long generation)
    {
        await _turnGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed || Volatile.Read(ref _cancelGeneration) != generation)
            {
                return;
            }

            var sid = await EnsureSessionAsync(generation).ConfigureAwait(false);
            if (sid is null || Volatile.Read(ref _cancelGeneration) != generation)
            {
                return;
            }

            var sw = Stopwatch.StartNew();
            Interlocked.Exchange(ref _promptInFlight, 1);
            try
            {
                var outcome = await SendRequestCoreAsync(
                    "session/prompt",
                    new JsonObject
                    {
                        ["sessionId"] = sid,
                        ["prompt"] = new JsonArray
                        {
                            new JsonObject { ["type"] = "text", ["text"] = text }
                        }
                    },
                    timeout: null).ConfigureAwait(false);

                CancelAllPendingPermissions(emitCancelEvents: true, sendRpcCancel: true);

                IReadOnlyList<JsonObject> events;
                lock (_processGate)
                {
                    if (outcome.ErrorMessage is not null)
                    {
                        events = _translator.TranslatePromptError(outcome.ErrorMessage, sw.ElapsedMilliseconds);
                    }
                    else
                    {
                        using var doc = JsonDocument.Parse(outcome.ResultJson ?? "{}");
                        events = _translator.TranslatePromptResult(doc.RootElement, sw.ElapsedMilliseconds);
                    }
                }

                foreach (var evt in events)
                {
                    Raise(evt);
                }
            }
            finally
            {
                Interlocked.Exchange(ref _promptInFlight, 0);
            }
        }
        catch (ProcessStoppedException)
        {
            // 프로세스 종료·중단 알림(exited / processEnd)이 이미 화면 상태를 정리했다.
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or IOException)
        {
            Raise(Error($"Antigravity 요청에 실패했습니다: {ex.Message}"));
        }
        finally
        {
            Interlocked.Decrement(ref _queuedOrActiveTurns);
            _turnGate.Release();
        }
    }

    private async Task<string?> EnsureSessionAsync(long generation)
    {
        await _initGate.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_processGate)
            {
                if (_disposed || Volatile.Read(ref _cancelGeneration) != generation)
                {
                    return null;
                }

                if (_process is { HasExited: false } && _activeSessionId is not null)
                {
                    return _activeSessionId;
                }
            }

            var process = StartProcess(generation);
            if (process is null)
            {
                return null;
            }

            try
            {
                await RequestAsync(
                    "initialize",
                    new JsonObject
                    {
                        ["protocolVersion"] = 1,
                        ["clientCapabilities"] = new JsonObject
                        {
                            ["fs"] = new JsonObject
                            {
                                ["readTextFile"] = false,
                                ["writeTextFile"] = false
                            },
                            ["terminal"] = false
                        },
                        ["clientInfo"] = new JsonObject
                        {
                            ["name"] = "pylon",
                            ["version"] = "1.0"
                        }
                    },
                    TimeSpan.FromSeconds(30)).ConfigureAwait(false);

                string? resumeId;
                lock (_processGate)
                {
                    if (_disposed || !ReferenceEquals(_process, process) || Volatile.Read(ref _cancelGeneration) != generation)
                    {
                        throw new ProcessStoppedException();
                    }

                    resumeId = SessionId;
                }

                var isResume = !string.IsNullOrWhiteSpace(resumeId);
                var sessionParams = new JsonObject
                {
                    ["cwd"] = WorkingDirectory,
                    ["mcpServers"] = new JsonArray()
                };
                if (isResume)
                {
                    sessionParams["sessionId"] = resumeId;
                }

                var sessionResultJson = await RequestAsync(
                    isResume ? "session/resume" : "session/new",
                    sessionParams,
                    TimeSpan.FromSeconds(45)).ConfigureAwait(false);

                string? sid;
                IReadOnlyList<(string Value, string Name)> parsedModels;
                string? currentModelId;
                using (var doc = JsonDocument.Parse(sessionResultJson ?? "{}"))
                {
                    var root = doc.RootElement;
                    sid = root.TryGetProperty("sessionId", out var sidEl) && sidEl.ValueKind == JsonValueKind.String
                        ? sidEl.GetString()
                        : resumeId;
                    (parsedModels, currentModelId) = AgyAcpTranslator.ParseSessionModels(root);
                }

                if (string.IsNullOrWhiteSpace(sid))
                {
                    throw new InvalidOperationException("Antigravity ACP 가 세션 id 를 돌려주지 않았습니다.");
                }

                if (parsedModels.Count > 0)
                {
                    s_models = parsedModels;
                }

                string? requestedMode;
                string? requestedModel;
                lock (_processGate)
                {
                    if (_disposed || !ReferenceEquals(_process, process) || Volatile.Read(ref _cancelGeneration) != generation)
                    {
                        throw new ProcessStoppedException();
                    }

                    SessionId = sid;
                    _activeSessionId = sid;
                    _sessionModels = parsedModels.Count > 0 ? parsedModels : _sessionModels;
                    _initialModelId = currentModelId;
                    _currentModelId = currentModelId;
                    requestedMode = PermissionMode;
                    requestedModel = Model;
                    _translator.Model = requestedModel ?? currentModelId;
                }

                Raise(new JsonObject
                {
                    ["type"] = "session",
                    ["sessionId"] = sid,
                    ["model"] = requestedModel ?? currentModelId,
                    ["cwd"] = WorkingDirectory
                });

                if (ToAgyMode(requestedMode) is { } modeId)
                {
                    await RequestAsync("session/set_mode", new JsonObject
                    {
                        ["sessionId"] = sid,
                        ["modeId"] = modeId
                    }, TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                }

                if (!string.IsNullOrWhiteSpace(requestedModel) &&
                    !string.Equals(requestedModel, currentModelId, StringComparison.Ordinal))
                {
                    await RequestAsync("session/set_model", new JsonObject
                    {
                        ["sessionId"] = sid,
                        ["modelId"] = requestedModel
                    }, TimeSpan.FromSeconds(15)).ConfigureAwait(false);

                    lock (_processGate)
                    {
                        if (!ReferenceEquals(_process, process) || Volatile.Read(ref _cancelGeneration) != generation)
                        {
                            throw new ProcessStoppedException();
                        }

                        _currentModelId = requestedModel;
                        _translator.Model = requestedModel;
                    }
                }

                return sid;
            }
            catch
            {
                // 반쯤 초기화된 본인 프로세스만 정리한다 (이미 새 프로세스로 교체된 경우 건드리지 않음).
                bool stillCurrent;
                lock (_processGate)
                {
                    stillCurrent = ReferenceEquals(_process, process);
                }

                if (stillCurrent)
                {
                    StopProcess();
                }

                throw;
            }
        }
        finally
        {
            _initGate.Release();
        }
    }

    private Process? StartProcess(long generation)
    {
        lock (_processGate)
        {
            if (_disposed || Volatile.Read(ref _cancelGeneration) != generation)
            {
                return null;
            }

            if (_process is { HasExited: false } existing)
            {
                return existing;
            }

            var exe = AgentCliLocator.FindAgy();
            if (exe is null)
            {
                Raise(Error("agy 실행 파일을 찾을 수 없습니다. Antigravity CLI가 설치되어 있는지 확인하세요."));
                return null;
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
            foreach (var arg in BuildArguments())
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
                Raise(Error($"Antigravity를 시작하지 못했습니다: {ex.Message}"));
                return null;
            }

            JobObjectPluginProcessLauncher.TryAssignToKillOnCloseJob(process);
            lock (_stderrTail)
            {
                _stderrTail.Clear();
            }

            _translator = new AgyAcpTranslator { Model = Model };
            _activeSessionId = null;
            _initialModelId = null;
            _currentModelId = null;
            _availableCommands = [];
            _process = process;
            _ = Task.Run(() => ReadStdoutAsync(process));
            _ = Task.Run(() => ReadStderrAsync(process));
            return process;
        }
    }

    private void StopProcess()
    {
        Process? process;
        lock (_processGate)
        {
            process = _process;
            _process = null;
            if (process is not null)
            {
                _stoppingProcesses.Add(process);
            }

            _activeSessionId = null;
            _initialModelId = null;
            _currentModelId = null;
            _availableCommands = [];
        }

        CancelAllPendingPermissions(emitCancelEvents: true, sendRpcCancel: false);
        FailWaiters();

        if (process is null)
        {
            return;
        }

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

    private async Task<string?> RequestAsync(string method, JsonObject? @params, TimeSpan timeout)
    {
        var outcome = await SendRequestCoreAsync(method, @params, timeout).ConfigureAwait(false);
        if (outcome.ErrorMessage is not null)
        {
            throw new InvalidOperationException(outcome.ErrorMessage);
        }

        return outcome.ResultJson;
    }

    private async Task<RpcOutcome> SendRequestCoreAsync(string method, JsonObject? @params, TimeSpan? timeout)
    {
        var id = Interlocked.Increment(ref _nextRpcId);
        var key = id.ToString();
        var waiter = new TaskCompletionSource<RpcOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_waiters)
        {
            _waiters[key] = waiter;
        }

        var message = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method
        };
        if (@params is not null)
        {
            message["params"] = @params;
        }

        if (!WriteMessage(message))
        {
            lock (_waiters)
            {
                _waiters.Remove(key);
            }

            throw new ProcessStoppedException();
        }

        try
        {
            if (timeout is { } limit)
            {
                if (await Task.WhenAny(waiter.Task, Task.Delay(limit)).ConfigureAwait(false) != waiter.Task)
                {
                    throw new TimeoutException($"Antigravity 가 '{method}' 요청에 응답하지 않습니다.");
                }
            }

            return await waiter.Task.ConfigureAwait(false);
        }
        finally
        {
            lock (_waiters)
            {
                _waiters.Remove(key);
            }
        }
    }

    private bool WriteMessage(JsonObject message)
    {
        Process? process;
        lock (_processGate)
        {
            process = _process;
        }

        if (process is null)
        {
            return false;
        }

        try
        {
            lock (_writeGate)
            {
                process.StandardInput.WriteLine(message.ToJsonString());
                process.StandardInput.Flush();
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
            return false;
        }
    }

    private async Task ReadStdoutAsync(Process process)
    {
        try
        {
            string? line;
            while ((line = await process.StandardOutput.ReadLineAsync().ConfigureAwait(false)) is not null)
            {
                HandleLine(process, line);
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

        bool wasCurrent;
        bool wasIntentional;
        lock (_processGate)
        {
            wasCurrent = ReferenceEquals(_process, process);
            if (wasCurrent)
            {
                _process = null;
                _activeSessionId = null;
            }

            wasIntentional = _disposed || _stoppingProcesses.Remove(process);
        }

        // 이미 다른 프로세스로 교체된 예전 프로세스의 지연 종료라면 새 프로세스의 요청·권한을 건드리지 않는다.
        if (!wasCurrent)
        {
            return;
        }

        CancelAllPendingPermissions(emitCancelEvents: !wasIntentional, sendRpcCancel: false);
        FailWaiters();

        if (wasIntentional)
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
                lock (_processGate)
                {
                    if (!ReferenceEquals(_process, process))
                    {
                        continue;
                    }
                }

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

    private void HandleLine(Process process, string line)
    {
        lock (_processGate)
        {
            if (!ReferenceEquals(_process, process))
            {
                return;
            }
        }

        if (string.IsNullOrWhiteSpace(line) || line.TrimStart()[0] != '{')
        {
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            var hasMethod = root.TryGetProperty("method", out var methodEl) && methodEl.ValueKind == JsonValueKind.String;
            var hasId = root.TryGetProperty("id", out var idEl) && idEl.ValueKind is JsonValueKind.String or JsonValueKind.Number;

            if (hasMethod && hasId)
            {
                HandleServerRequest(process, methodEl.GetString()!, idEl, root);
                return;
            }

            if (hasMethod)
            {
                HandleNotification(process, methodEl.GetString()!, root);
                return;
            }

            if (hasId)
            {
                CompleteWaiter(process, idEl, root);
            }
        }
        catch (JsonException)
        {
            // 깨진 줄은 무시한다.
        }
    }

    private void HandleServerRequest(Process process, string method, JsonElement idEl, JsonElement root)
    {
        var rpcId = JsonNode.Parse(idEl.GetRawText())!;
        if (string.Equals(method, "session/request_permission", StringComparison.Ordinal) &&
            root.TryGetProperty("params", out var requestParams) &&
            requestParams.ValueKind == JsonValueKind.Object)
        {
            var requestId = Guid.NewGuid().ToString("N");
            JsonObject uiEvt;
            IReadOnlyList<AcpPermissionOption> options;
            lock (_processGate)
            {
                if (!ReferenceEquals(_process, process))
                {
                    return;
                }

                uiEvt = _translator.TranslatePermissionRequest(requestId, requestParams, out options);
                lock (_pendingPermissions)
                {
                    _pendingPermissions[requestId] = new PendingPermission(rpcId, options);
                }
            }

            Raise(uiEvt);
            return;
        }

        lock (_processGate)
        {
            if (!ReferenceEquals(_process, process))
            {
                return;
            }
        }

        WriteMessage(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = rpcId,
            ["error"] = new JsonObject
            {
                ["code"] = -32601,
                ["message"] = $"Unsupported client method: {method}"
            }
        });
    }

    private void HandleNotification(Process process, string method, JsonElement root)
    {
        if (!string.Equals(method, "session/update", StringComparison.Ordinal) ||
            !root.TryGetProperty("params", out var @params) ||
            @params.ValueKind != JsonValueKind.Object ||
            !@params.TryGetProperty("update", out var update) ||
            update.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var kind = update.TryGetProperty("sessionUpdate", out var kindEl) && kindEl.ValueKind == JsonValueKind.String
            ? kindEl.GetString()
            : null;

        if (string.Equals(kind, "available_commands_update", StringComparison.Ordinal))
        {
            var parsed = AgyAcpTranslator.ParseAvailableCommands(update);
            lock (_processGate)
            {
                if (!ReferenceEquals(_process, process))
                {
                    return;
                }

                _availableCommands = parsed;
            }

            return;
        }

        IReadOnlyList<JsonObject> events;
        lock (_processGate)
        {
            if (!ReferenceEquals(_process, process))
            {
                return;
            }

            events = _translator.TranslateSessionUpdate(update);
        }

        foreach (var evt in events)
        {
            Raise(evt);
        }
    }

    private void CompleteWaiter(Process process, JsonElement idEl, JsonElement root)
    {
        lock (_processGate)
        {
            if (!ReferenceEquals(_process, process))
            {
                return;
            }
        }

        var key = idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : idEl.GetRawText();
        if (string.IsNullOrEmpty(key))
        {
            return;
        }

        TaskCompletionSource<RpcOutcome>? waiter;
        lock (_waiters)
        {
            _waiters.TryGetValue(key, out waiter);
        }

        if (waiter is null)
        {
            return;
        }

        if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object)
        {
            var msg = err.TryGetProperty("message", out var msgEl) && msgEl.ValueKind == JsonValueKind.String
                ? msgEl.GetString()
                : err.GetRawText();
            waiter.TrySetResult(new RpcOutcome(null, msg ?? "Antigravity ACP 오류"));
            return;
        }

        var resultJson = root.TryGetProperty("result", out var res) ? res.GetRawText() : "{}";
        waiter.TrySetResult(new RpcOutcome(resultJson, null));
    }

    private void CancelAllPendingPermissions(bool emitCancelEvents, bool sendRpcCancel)
    {
        KeyValuePair<string, PendingPermission>[] orphaned;
        lock (_pendingPermissions)
        {
            orphaned = _pendingPermissions.ToArray();
            _pendingPermissions.Clear();
        }

        foreach (var (requestId, pending) in orphaned)
        {
            if (sendRpcCancel)
            {
                WriteMessage(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = pending.RpcId.DeepClone(),
                    ["result"] = new JsonObject
                    {
                        ["outcome"] = new JsonObject { ["outcome"] = "cancelled" }
                    }
                });
            }

            if (emitCancelEvents)
            {
                Raise(new JsonObject { ["type"] = "permissionCancel", ["requestId"] = requestId });
            }
        }
    }

    private void FailWaiters()
    {
        TaskCompletionSource<RpcOutcome>[] pending;
        lock (_waiters)
        {
            pending = _waiters.Values.ToArray();
            _waiters.Clear();
        }

        foreach (var waiter in pending)
        {
            waiter.TrySetException(new ProcessStoppedException());
        }
    }

    private async Task<IReadOnlyList<(string Value, string Name)>> LoadModelsFromCliAsync()
    {
        if (s_models is { } cached)
        {
            return cached;
        }

        await ModelsGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (s_models is { } again)
            {
                return again;
            }

            var exe = AgentCliLocator.FindAgy();
            if (exe is null)
            {
                throw new InvalidOperationException("agy 실행 파일을 찾을 수 없습니다.");
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = WorkingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false)
            };
            ChatRunStateTranslator.StripPylonHookEnvironment(startInfo);
            startInfo.ArgumentList.Add("models");

            using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Antigravity를 시작하지 못했습니다.");
            JobObjectPluginProcessLauncher.TryAssignToKillOnCloseJob(process);
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { /* 이미 끝남 */ }
                throw new TimeoutException("Antigravity가 응답하지 않습니다 (models).");
            }

            var output = await stdout.ConfigureAwait(false);
            _ = await stderr.ConfigureAwait(false);
            var models = ParseModels(output);
            if (models.Count > 0)
            {
                s_models = models;
            }

            return models;
        }
        finally
        {
            ModelsGate.Release();
        }
    }

    private void Raise(JsonObject evt) => UiEvent?.Invoke(evt);

    private static JsonObject Error(string message) => new() { ["type"] = "error", ["message"] = message };

    private static JsonObject InterruptedTurnEnd() => new()
    {
        ["type"] = "turnEnd",
        ["subtype"] = "interrupted",
        ["isError"] = false,
        ["numTurns"] = 0
    };

    public void Dispose()
    {
        Interlocked.Increment(ref _cancelGeneration);
        Process? process;
        lock (_processGate)
        {
            _disposed = true;
            process = _process;
            _process = null;
            if (process is not null)
            {
                _stoppingProcesses.Add(process);
            }

            _activeSessionId = null;
        }

        CancelAllPendingPermissions(emitCancelEvents: false, sendRpcCancel: false);
        FailWaiters();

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

    private sealed record PendingPermission(JsonNode RpcId, IReadOnlyList<AcpPermissionOption> Options);

    private sealed record RpcOutcome(string? ResultJson, string? ErrorMessage);

    private sealed class ProcessStoppedException() : InvalidOperationException("Antigravity 프로세스가 종료되었습니다.");
}
