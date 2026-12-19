using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Pylon.Core.Domain;
using Pylon.Core.Plugins;

namespace Pylon.Core.Chat;

/// <summary>
/// claude 가 아닌 에이전트 CLI(agy, grok) 대화의 공통 부분: 프로세스를 띄우고, stdout 을 줄 단위로 넘기고,
/// stderr 끝부분을 모아 두고, 끝나면 알린다. 이 CLI 들은 권한 요청을 stdio 로 묻지 않으므로
/// 권한 응답은 할 일이 없고, MCP 패널도 지원하지 않는다.
/// </summary>
public abstract class CliChatSessionBase : IAgentChatSession
{
    private const int StderrTailLines = 30;

    protected readonly object ProcessGate = new();
    private readonly object _writeGate = new();
    private readonly Queue<string> _stderrTail = new();
    private Process? _process;
    private Process? _stopping;
    private bool _disposed;

    protected CliChatSessionBase(string workingDirectory)
    {
        WorkingDirectory = workingDirectory;
    }

    public abstract AgentType Agent { get; }

    protected string Label => AgentChatAgents.Label(Agent);

    public string WorkingDirectory { get; }

    public string? SessionId { get; protected set; }

    public string? PermissionMode { get; protected set; }

    public string? Model { get; protected set; }

    public event Action<JsonObject>? UiEvent;

    protected bool IsDisposed => _disposed;

    protected bool IsRunning
    {
        get
        {
            lock (ProcessGate)
            {
                return _process is { HasExited: false };
            }
        }
    }

    public virtual void Restore(string? sessionId, string? permissionMode, string? model = null)
    {
        SessionId = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId;
        PermissionMode = ClaudeChatSession.IsValidPermissionMode(permissionMode) ? permissionMode : null;
        Model = string.IsNullOrWhiteSpace(model) ? null : model;
    }

    public abstract void SendUserMessage(string text);

    /// <summary>이 CLI 들은 stdio 로 권한을 묻지 않는다 (권한은 --mode / --permission-mode 로 정한다).</summary>
    public void RespondPermission(string requestId, bool allow, bool remember, string? denyMessage = null)
    {
    }

    public abstract void Interrupt();

    public virtual void SetPermissionMode(string? mode)
    {
        if (ClaudeChatSession.IsValidPermissionMode(mode))
        {
            PermissionMode = mode;
        }
    }

    public virtual void StartNewConversation()
    {
        StopProcess();
        SessionId = null;
    }

    public virtual void ResumeFrom(string sessionId)
    {
        StopProcess();
        SessionId = sessionId;
    }

    /// <summary>슬래시 메뉴/모델 선택 목록. 명령은 없고, 모델은 CLI 의 모델 목록 명령으로 읽는다.</summary>
    public async Task<JsonObject> LoadCatalogAsync()
    {
        var models = await LoadModelsAsync().ConfigureAwait(false);
        var array = new JsonArray();
        foreach (var (value, name) in models)
        {
            array.Add(new JsonObject { ["value"] = value, ["name"] = name, ["description"] = string.Empty });
        }

        return new JsonObject { ["type"] = "slashCatalog", ["commands"] = new JsonArray(), ["models"] = array };
    }

    protected abstract Task<IReadOnlyList<(string Value, string Name)>> LoadModelsAsync();

    public Task<JsonObject> LoadMcpStatusAsync() => throw McpUnsupported();

    public Task ReconnectMcpAsync(string serverName) => throw McpUnsupported();

    public Task SetMcpEnabledAsync(string serverName, bool enabled) => throw McpUnsupported();

    private InvalidOperationException McpUnsupported() =>
        new($"{Label} Chat 에서는 MCP 패널을 아직 지원하지 않습니다. 터미널에서 `{AgentChatAgents.Key(Agent)} mcp list` 로 확인하세요.");

    /// <summary>모델은 다음에 CLI 를 띄울 때 적용한다.</summary>
    public virtual Task<string?> SetModelAsync(string? model)
    {
        Model = string.IsNullOrWhiteSpace(model) || model == "default" ? null : model;
        return Task.FromResult(Model);
    }

    public Task<JsonObject> LoadSessionInfoAsync() =>
        Task.FromResult(new JsonObject { ["type"] = "sessionInfo", ["model"] = Model, ["effort"] = null });

    /// <summary>CLI 를 띄운다. 이미 떠 있으면 그대로 둔다. 실패하면 화면에 오류를 보내고 false.</summary>
    protected bool StartProcess(string? exe, IReadOnlyList<string> args, bool redirectInput)
    {
        lock (ProcessGate)
        {
            if (_disposed)
            {
                return false;
            }

            if (_process is { HasExited: false })
            {
                return true;
            }

            if (exe is null)
            {
                Raise(Error($"{AgentChatAgents.Key(Agent)} 실행 파일을 찾을 수 없습니다. {Label} CLI가 설치되어 있는지 확인하세요."));
                return false;
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = WorkingDirectory,
                RedirectStandardInput = redirectInput,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false)
            };
            if (redirectInput)
            {
                // agy 는 BOM 이 붙으면 첫 줄을 읽지 못한다.
                startInfo.StandardInputEncoding = new UTF8Encoding(false);
            }

            ChatRunStateTranslator.StripPylonHookEnvironment(startInfo);
            foreach (var arg in args)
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
                Raise(Error($"{Label}를 시작하지 못했습니다: {ex.Message}"));
                return false;
            }

            JobObjectPluginProcessLauncher.TryAssignToKillOnCloseJob(process);
            lock (_stderrTail)
            {
                _stderrTail.Clear();
            }

            _process = process;
            OnProcessStarted(process);
            _ = Task.Run(() => ReadStdoutAsync(process));
            _ = Task.Run(() => ReadStderrAsync(process));
            return true;
        }
    }

    /// <summary>새 프로세스가 떴다 (번역기를 새로 만드는 자리). ProcessGate 안에서 불린다.</summary>
    protected virtual void OnProcessStarted(Process process)
    {
    }

    protected abstract void HandleLine(string line);

    /// <summary>프로세스가 스스로 끝났다 (StopProcess 로 멈춘 경우는 아니다).</summary>
    protected virtual void OnProcessExited(int exitCode, string stderrTail)
    {
        Raise(new JsonObject { ["type"] = "exited", ["code"] = exitCode, ["stderr"] = stderrTail });
    }

    /// <summary>프로세스를 의도적으로 멈춘다. 종료 알림(exited)은 내지 않는다.</summary>
    protected void StopProcess()
    {
        Process? process;
        lock (ProcessGate)
        {
            process = _process;
            _process = null;
            _stopping = process;
        }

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

    protected bool WriteLine(string line)
    {
        Process? process;
        lock (ProcessGate)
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
                process.StandardInput.WriteLine(line);
                process.StandardInput.Flush();
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
            Raise(Error($"{Label}에 메시지를 보내지 못했습니다: {ex.Message}"));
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

        lock (ProcessGate)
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

        OnProcessExited(exitCode, tail);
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

    /// <summary>
    /// 짧게 끝나는 CLI 명령(모델 목록 등)을 실행해 stdout 을 돌려준다. 시간 안에 끝나지 않거나 실패하면 예외.
    /// </summary>
    protected async Task<string> RunCliAsync(string? exe, IReadOnlyList<string> args, TimeSpan timeout)
    {
        if (exe is null)
        {
            throw new InvalidOperationException($"{AgentChatAgents.Key(Agent)} 실행 파일을 찾을 수 없습니다.");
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
        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException($"{Label}를 시작하지 못했습니다.");
        JobObjectPluginProcessLauncher.TryAssignToKillOnCloseJob(process);
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* 이미 끝남 */ }
            throw new TimeoutException($"{Label}가 응답하지 않습니다 ({string.Join(' ', args)}).");
        }

        var output = await stdout.ConfigureAwait(false);
        _ = await stderr.ConfigureAwait(false);
        return output;
    }

    protected void Raise(JsonObject evt) => UiEvent?.Invoke(evt);

    protected static JsonObject Error(string message) => new() { ["type"] = "error", ["message"] = message };

    /// <summary>중지를 누른 뒤 화면의 진행 표시를 끄려고 보내는 턴 끝 (턴 수에는 세지 않는다).</summary>
    protected static JsonObject InterruptedTurnEnd() => new()
    {
        ["type"] = "turnEnd",
        ["subtype"] = "interrupted",
        ["isError"] = false,
        ["numTurns"] = 0
    };

    public virtual void Dispose()
    {
        Process? process;
        lock (ProcessGate)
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
}
