using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentIde.Core.Core.Domain;
using AgentIde.Core.Core.Workers;

namespace AgentIde.Core.Core.Services;

public sealed record WorktreeAgentProcessSpec(
    string WorktreeId,
    AgentType AgentType,
    string Executable,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    IReadOnlyDictionary<string, string> EnvironmentVariables);

public sealed record WorktreeAgentProcessResult(
    int ExitCode,
    string? ErrorMessage = null);

public interface IWorktreeAgentProcessFactory
{
    Task<WorktreeAgentProcessResult> RunAsync(
        WorktreeAgentProcessSpec spec,
        Action<string, bool> onOutputLine,
        CancellationToken cancellationToken);
}

public interface IWorktreeAgentRunner : IDisposable
{
    WorktreeRunStartResult StartRun(string worktreeId, WorktreeRunRequest request);
    bool CancelRun(string worktreeId);
    bool IsRunning(string worktreeId);
    Task WaitForRunAsync(string worktreeId, CancellationToken cancellationToken = default);
    void CancelAllRuns(int waitTimeoutMs = 2000);
}

public sealed class SystemWorktreeAgentProcessFactory : IWorktreeAgentProcessFactory
{
    private const int ProcessKillWaitTimeoutMs = 1500;

    public async Task<WorktreeAgentProcessResult> RunAsync(
        WorktreeAgentProcessSpec spec,
        Action<string, bool> onOutputLine,
        CancellationToken cancellationToken)
    {
        var workingDir = Directory.Exists(spec.WorkingDirectory)
            ? spec.WorkingDirectory
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var resolvedExe = ResolveExecutablePath(spec.Executable);

        Process? process = null;
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = resolvedExe,
                WorkingDirectory = workingDir,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            foreach (var arg in spec.Arguments)
            {
                startInfo.ArgumentList.Add(arg);
            }

            foreach (var kvp in spec.EnvironmentVariables)
            {
                if (!string.IsNullOrWhiteSpace(kvp.Key))
                {
                    startInfo.Environment[kvp.Key] = kvp.Value ?? string.Empty;
                }
            }

            process = Process.Start(startInfo);
            if (process is null)
            {
                return new WorktreeAgentProcessResult(-1, $"에이전트 프로세스를 시작하지 못했습니다: {spec.Executable}");
            }

            // Close stdin immediately so non-interactive (-p / exec) agents never block waiting for EOF.
            try
            {
                process.StandardInput.Close();
            }
            catch
            {
                // Ignore if stdin closed early.
            }

            using var cancelRegistration = cancellationToken.Register(() => TryKillProcess(process));

            var stdoutTask = ReadStreamLinesAsync(process.StandardOutput, isError: false, onOutputLine, cancellationToken);
            var stderrTask = ReadStreamLinesAsync(process.StandardError, isError: true, onOutputLine, cancellationToken);

            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);

            return new WorktreeAgentProcessResult(process.ExitCode);
        }
        catch (OperationCanceledException)
        {
            TryKillProcess(process);
            throw;
        }
        catch (Exception ex)
        {
            TryKillProcess(process);
            return new WorktreeAgentProcessResult(-1, ex.Message);
        }
        finally
        {
            process?.Dispose();
        }
    }

    private static async Task ReadStreamLinesAsync(
        StreamReader reader,
        bool isError,
        Action<string, bool> onOutputLine,
        CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                onOutputLine(line, isError);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on cancellation.
        }
        catch (IOException)
        {
            // Stream closed on process termination.
        }
        catch (ObjectDisposedException)
        {
            // Reader disposed on shutdown.
        }
    }

    internal static string ResolveExecutablePath(string executable)
    {
        if (string.IsNullOrWhiteSpace(executable))
        {
            return executable;
        }

        if (Path.IsPathRooted(executable) || executable.Contains(Path.DirectorySeparatorChar) || executable.Contains(Path.AltDirectorySeparatorChar))
        {
            return executable;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var hasExtension = Path.HasExtension(executable);
        string[] extensions = hasExtension ? [string.Empty] : [".exe", ".cmd", ".bat"];

        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmedDir = dir.Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(trimmedDir))
            {
                continue;
            }

            foreach (var ext in extensions)
            {
                try
                {
                    var candidate = Path.Combine(trimmedDir, executable + ext);
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
                catch
                {
                    // Skip malformed PATH entries.
                }
            }
        }

        if (string.Equals(executable, "pwsh", StringComparison.OrdinalIgnoreCase))
        {
            var defaultPwsh = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "PowerShell",
                "7",
                "pwsh.exe");
            if (File.Exists(defaultPwsh))
            {
                return defaultPwsh;
            }

            return "powershell.exe";
        }

        return executable;
    }

    private static void TryKillProcess(Process? process)
    {
        if (process is null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(ProcessKillWaitTimeoutMs);
            }
        }
        catch
        {
            // Best-effort process cleanup.
        }
    }
}

public sealed class AgentRunOutputParser
{
    private const int MaxSummaryChars = 4000;

    private static readonly Regex SessionIdKeyValueRegex = new(
        @"(?:session[_\s-]?id|thread[_\s-]?id|conversation[_\s-]?id)\s*[:=]\s*""?([A-Za-z0-9][A-Za-z0-9._-]{5,})""?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ResumeFlagRegex = new(
        @"(?:--resume|codex\s+resume)\s+([A-Za-z0-9][A-Za-z0-9._-]{5,})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AnsiEscapeRegex = new(
        @"\x1B(?:\[[0-9;?]*[ -/]*[@-~]|\][^\x07\x1B]*(?:\x07|\x1B\\))",
        RegexOptions.Compiled);

    private readonly object _sync = new();
    private readonly StringBuilder _streamedAssistantText = new();
    private readonly List<string> _plainStdoutLines = [];
    private readonly List<string> _stderrLines = [];
    private string? _finalResultText;

    public string? SessionId { get; private set; }

    public bool IngestLine(string? rawLine, bool isError)
    {
        if (string.IsNullOrWhiteSpace(rawLine))
        {
            return false;
        }

        var cleaned = AnsiEscapeRegex.Replace(rawLine, string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return false;
        }

        lock (_sync)
        {
            var prevSessionId = SessionId;

            if (!isError && cleaned.StartsWith('{') && cleaned.EndsWith('}') && TryParseJsonLineLocked(cleaned))
            {
                return !string.Equals(prevSessionId, SessionId, StringComparison.Ordinal);
            }

            TryExtractSessionIdFromTextLocked(cleaned);

            if (isError)
            {
                AppendBoundedLine(_stderrLines, cleaned);
            }
            else
            {
                AppendBoundedLine(_plainStdoutLines, cleaned);
            }

            return !string.Equals(prevSessionId, SessionId, StringComparison.Ordinal);
        }
    }

    public string BuildSummary(bool failed = false, string? fallbackError = null)
    {
        lock (_sync)
        {
            if (!string.IsNullOrWhiteSpace(_finalResultText))
            {
                return TruncateTail(_finalResultText.Trim());
            }

            if (_streamedAssistantText.Length > 0)
            {
                var text = _streamedAssistantText.ToString().Trim();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    return TruncateTail(text);
                }
            }

            if (_plainStdoutLines.Count > 0)
            {
                return TruncateTail(string.Join("\r\n", _plainStdoutLines));
            }

            if (failed && _stderrLines.Count > 0)
            {
                return TruncateTail(string.Join("\r\n", _stderrLines));
            }

            if (!string.IsNullOrWhiteSpace(fallbackError))
            {
                return TruncateTail(fallbackError.Trim());
            }

            return string.Empty;
        }
    }

    private bool TryParseJsonLineLocked(string jsonLine)
    {
        try
        {
            using var doc = JsonDocument.Parse(jsonLine);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var root = doc.RootElement;
            ExtractSessionIdFromJsonLocked(root);

            var type = TryGetString(root, "type");

            // Claude Code --output-format stream-json / json final result event
            if (string.Equals(type, "result", StringComparison.OrdinalIgnoreCase))
            {
                var resultText = TryGetString(root, "result");
                if (!string.IsNullOrWhiteSpace(resultText))
                {
                    _finalResultText = resultText;
                    return true;
                }
            }

            // Claude Code assistant message: { "type": "assistant", "message": { "content": [ { "type": "text", "text": "..." } ] } }
            if (string.Equals(type, "assistant", StringComparison.OrdinalIgnoreCase) &&
                root.TryGetProperty("message", out var msgElem) &&
                msgElem.ValueKind == JsonValueKind.Object &&
                msgElem.TryGetProperty("content", out var contentElem) &&
                contentElem.ValueKind == JsonValueKind.Array)
            {
                var chunkBuilder = new StringBuilder();
                foreach (var block in contentElem.EnumerateArray())
                {
                    if (block.ValueKind == JsonValueKind.Object &&
                        TryGetString(block, "text") is { Length: > 0 } blockText)
                    {
                        if (chunkBuilder.Length > 0)
                        {
                            chunkBuilder.AppendLine();
                        }

                        chunkBuilder.Append(blockText);
                    }
                }

                if (chunkBuilder.Length > 0)
                {
                    if (_streamedAssistantText.Length > 0)
                    {
                        _streamedAssistantText.AppendLine();
                    }

                    _streamedAssistantText.Append(chunkBuilder);
                    return true;
                }
            }

            // Claude Code streaming delta: { "type": "content_block_delta", "delta": { "type": "text_delta", "text": "..." } }
            if (string.Equals(type, "content_block_delta", StringComparison.OrdinalIgnoreCase) &&
                root.TryGetProperty("delta", out var deltaElem) &&
                deltaElem.ValueKind == JsonValueKind.Object &&
                TryGetString(deltaElem, "text") is { Length: > 0 } deltaText)
            {
                _streamedAssistantText.Append(deltaText);
                return true;
            }

            // Codex --json item.completed: { "type": "item.completed", "item": { "type": "agent_message", "text": "..." } }
            if (root.TryGetProperty("item", out var itemElem) &&
                itemElem.ValueKind == JsonValueKind.Object)
            {
                ExtractSessionIdFromJsonLocked(itemElem);
                var itemType = TryGetString(itemElem, "type");
                if (string.Equals(itemType, "agent_message", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(itemType, "message", StringComparison.OrdinalIgnoreCase))
                {
                    var itemText = TryGetString(itemElem, "text") ?? TryGetString(itemElem, "content");
                    if (!string.IsNullOrWhiteSpace(itemText))
                    {
                        if (_streamedAssistantText.Length > 0)
                        {
                            _streamedAssistantText.AppendLine();
                        }

                        _streamedAssistantText.Append(itemText);
                        return true;
                    }
                }
            }

            // Generic JSON object with summary / result / text / message string
            var genericText = TryGetString(root, "summary")
                ?? TryGetString(root, "result")
                ?? TryGetString(root, "text")
                ?? TryGetString(root, "message");
            if (!string.IsNullOrWhiteSpace(genericText))
            {
                if (_streamedAssistantText.Length > 0)
                {
                    _streamedAssistantText.AppendLine();
                }

                _streamedAssistantText.Append(genericText);
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private void ExtractSessionIdFromJsonLocked(JsonElement obj)
    {
        if (obj.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        string[] keys = ["session_id", "sessionId", "thread_id", "threadId", "conversation_id", "conversationId"];
        foreach (var key in keys)
        {
            var candidate = TryGetString(obj, key);
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                SessionId = candidate.Trim();
                return;
            }
        }
    }

    private void TryExtractSessionIdFromTextLocked(string text)
    {
        var match = SessionIdKeyValueRegex.Match(text);
        if (match.Success && match.Groups.Count > 1)
        {
            SessionId = match.Groups[1].Value.Trim();
            return;
        }

        var resumeMatch = ResumeFlagRegex.Match(text);
        if (resumeMatch.Success && resumeMatch.Groups.Count > 1)
        {
            SessionId = resumeMatch.Groups[1].Value.Trim();
        }
    }

    private static string? TryGetString(JsonElement obj, string propertyName)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase) &&
                prop.Value.ValueKind == JsonValueKind.String)
            {
                return prop.Value.GetString();
            }
        }

        return null;
    }

    private static void AppendBoundedLine(List<string> list, string line)
    {
        list.Add(line);
        if (list.Count > 120)
        {
            list.RemoveRange(0, list.Count - 120);
        }
    }

    private static string TruncateTail(string value)
    {
        if (value.Length <= MaxSummaryChars)
        {
            return value;
        }

        return "..." + value[^(MaxSummaryChars - 3)..];
    }
}

public sealed class WorktreeAgentRunner : IWorktreeAgentRunner
{
    private static readonly TimeSpan LiveProgressThrottle = TimeSpan.FromMilliseconds(250);

    private readonly IWorkspaceStateService _workspaceState;
    private readonly IWorktreeAgentProcessFactory _processFactory;
    private ILocalApiInfo? _localApiInfo;
    private readonly ConcurrentDictionary<string, ActiveWorktreeRun> _activeRuns = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _disposed;

    public WorktreeAgentRunner(
        IWorkspaceStateService workspaceState,
        IWorktreeAgentProcessFactory? processFactory = null,
        ILocalApiInfo? localApiInfo = null)
    {
        _workspaceState = workspaceState;
        _processFactory = processFactory ?? new SystemWorktreeAgentProcessFactory();
        _localApiInfo = localApiInfo;
    }

    public void AttachLocalApiInfo(ILocalApiInfo localApiInfo)
    {
        _localApiInfo = localApiInfo;
    }

    public WorktreeRunStartResult StartRun(string worktreeId, WorktreeRunRequest request)
    {
        if (_disposed)
        {
            return new WorktreeRunStartResult(false, "에이전트 실행기가 종료되었습니다.");
        }

        if (string.IsNullOrWhiteSpace(worktreeId))
        {
            return new WorktreeRunStartResult(false, "워크트리 ID가 필요합니다.", IsNotFound: true);
        }

        if (request is null || string.IsNullOrWhiteSpace(request.Prompt))
        {
            return new WorktreeRunStartResult(false, "실행할 프롬프트(prompt)를 입력해 주세요.");
        }

        var worktree = _workspaceState.GetWorktree(worktreeId);
        if (worktree is null)
        {
            return new WorktreeRunStartResult(false, $"워크트리를 찾을 수 없습니다: {worktreeId}", IsNotFound: true);
        }

        var resolvedBot = !string.IsNullOrWhiteSpace(request.BotId)
            ? _workspaceState.GetBot(request.BotId.Trim())
            : (!string.IsNullOrWhiteSpace(worktree.AssignedBotId) ? _workspaceState.GetBot(worktree.AssignedBotId) : null);

        AgentType agentType;
        if (!string.IsNullOrWhiteSpace(request.Agent))
        {
            if (!AgentTypeMetadata.TryParseAgentType(request.Agent, out agentType))
            {
                return new WorktreeRunStartResult(false, $"지원하지 않는 에이전트 타입입니다: {request.Agent}");
            }
        }
        else if (resolvedBot is not null)
        {
            agentType = resolvedBot.AgentType;
        }
        else if (worktree.RunAgentType.HasValue)
        {
            agentType = worktree.RunAgentType.Value;
        }
        else
        {
            agentType = AgentType.Claude;
        }

        var cts = new CancellationTokenSource();
        var completionTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var activeRun = new ActiveWorktreeRun(cts, completionTcs);

        if (!_activeRuns.TryAdd(worktree.Id, activeRun))
        {
            cts.Dispose();
            return new WorktreeRunStartResult(
                false,
                $"워크트리 '{worktree.Name}'에서 이미 에이전트가 실행 중입니다.",
                Worktree: worktree,
                IsConflict: true);
        }

        var resumeId = !string.IsNullOrWhiteSpace(request.ResumeSessionId)
            ? request.ResumeSessionId.Trim()
            : null;
        var (executable, arguments) = AgentTypeMetadata.BuildHeadlessCommand(agentType, request.Prompt, resumeId);
        var startedAt = DateTimeOffset.Now;

        var runningWorktree = _workspaceState.UpdateWorktreeRunState(
            worktree.Id,
            WorktreeRunStatus.Running,
            runAgentType: agentType,
            runSessionId: resumeId,
            runPrompt: request.Prompt.Trim(),
            runSummary: $"[{AgentTypeMetadata.ToBadgeText(agentType)}] 실행 중...",
            runStartedAt: startedAt,
            workStatus: WorkStatus.InProgress,
            assignedBotId: resolvedBot?.Id,
            clearCompletedAt: true,
            persist: true);

        var env = BuildRunEnvironment(worktree, resolvedBot, agentType);
        var spec = new WorktreeAgentProcessSpec(
            worktree.Id,
            agentType,
            executable,
            arguments,
            worktree.Path,
            env);

        _ = Task.Run(() => ExecuteRunAsync(worktree.Id, spec, activeRun));

        return new WorktreeRunStartResult(
            true,
            $"워크트리 '{worktree.Name}'에서 {AgentTypeMetadata.ToBadgeText(agentType)} 비대화형 실행을 시작했습니다.",
            Worktree: runningWorktree ?? worktree);
    }

    public bool CancelRun(string worktreeId)
    {
        if (string.IsNullOrWhiteSpace(worktreeId))
        {
            return false;
        }

        if (_activeRuns.TryGetValue(worktreeId, out var run))
        {
            run.CancelSafely();
            return true;
        }

        return false;
    }

    public bool IsRunning(string worktreeId)
    {
        return !string.IsNullOrWhiteSpace(worktreeId) && _activeRuns.ContainsKey(worktreeId);
    }

    public Task WaitForRunAsync(string worktreeId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(worktreeId) || !_activeRuns.TryGetValue(worktreeId, out var run))
        {
            return Task.CompletedTask;
        }

        return run.CompletionTask.WaitAsync(cancellationToken);
    }

    public void CancelAllRuns(int waitTimeoutMs = 2000)
    {
        var snapshot = _activeRuns.Values.ToArray();
        if (snapshot.Length == 0)
        {
            return;
        }

        foreach (var run in snapshot)
        {
            run.CancelSafely();
        }

        if (waitTimeoutMs > 0)
        {
            try
            {
                Task.WhenAll(snapshot.Select(r => r.CompletionTask)).Wait(waitTimeoutMs);
            }
            catch
            {
                // Best-effort wait during shutdown.
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelAllRuns(waitTimeoutMs: 2000);
    }

    private async Task ExecuteRunAsync(string worktreeId, WorktreeAgentProcessSpec spec, ActiveWorktreeRun activeRun)
    {
        var parser = new AgentRunOutputParser();
        var lastPublishUtc = DateTimeOffset.MinValue;
        var publishSync = new object();

        void OnOutputLine(string line, bool isError)
        {
            var sessionCaptured = parser.IngestLine(line, isError);
            var now = DateTimeOffset.UtcNow;
            var shouldPublish = false;

            lock (publishSync)
            {
                if (sessionCaptured || (now - lastPublishUtc) >= LiveProgressThrottle)
                {
                    lastPublishUtc = now;
                    shouldPublish = true;
                }
            }

            if (shouldPublish)
            {
                var liveSummary = parser.BuildSummary(failed: false);
                _workspaceState.UpdateWorktreeRunState(
                    worktreeId,
                    WorktreeRunStatus.Running,
                    runSessionId: parser.SessionId,
                    runSummary: string.IsNullOrWhiteSpace(liveSummary) ? null : liveSummary,
                    persist: sessionCaptured);
            }
        }

        try
        {
            var result = await _processFactory.RunAsync(spec, OnOutputLine, activeRun.Token).ConfigureAwait(false);
            var completedAt = DateTimeOffset.Now;
            var succeeded = result.ExitCode == 0;
            var finalSummary = parser.BuildSummary(failed: !succeeded, fallbackError: result.ErrorMessage);
            if (string.IsNullOrWhiteSpace(finalSummary))
            {
                finalSummary = succeeded
                    ? "실행이 정상 완료되었습니다."
                    : $"실행이 오류 코드 {result.ExitCode}(으)로 종료되었습니다.";
            }

            _workspaceState.UpdateWorktreeRunState(
                worktreeId,
                succeeded ? WorktreeRunStatus.Completed : WorktreeRunStatus.Failed,
                runSessionId: parser.SessionId,
                runSummary: finalSummary,
                runCompletedAt: completedAt,
                runExitCode: result.ExitCode,
                workStatus: succeeded ? WorkStatus.Completed : WorkStatus.InProgress,
                persist: true);
        }
        catch (OperationCanceledException)
        {
            var partialSummary = parser.BuildSummary(failed: true);
            var summary = string.IsNullOrWhiteSpace(partialSummary)
                ? "사용자에 의해 실행이 중지되었습니다."
                : $"{partialSummary}\r\n(실행 중지됨)";

            _workspaceState.UpdateWorktreeRunState(
                worktreeId,
                WorktreeRunStatus.Failed,
                runSessionId: parser.SessionId,
                runSummary: summary,
                runCompletedAt: DateTimeOffset.Now,
                runExitCode: -1,
                persist: true);
        }
        catch (Exception ex)
        {
            var partialSummary = parser.BuildSummary(failed: true, fallbackError: ex.Message);
            _workspaceState.UpdateWorktreeRunState(
                worktreeId,
                WorktreeRunStatus.Failed,
                runSessionId: parser.SessionId,
                runSummary: string.IsNullOrWhiteSpace(partialSummary) ? ex.Message : partialSummary,
                runCompletedAt: DateTimeOffset.Now,
                runExitCode: -1,
                persist: true);
        }
        finally
        {
            _activeRuns.TryRemove(new KeyValuePair<string, ActiveWorktreeRun>(worktreeId, activeRun));
            activeRun.MarkCompleted();
        }
    }

    private Dictionary<string, string> BuildRunEnvironment(WorktreeModel worktree, BotModel? bot, AgentType agentType)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["AGENTIDE_WORKTREE_ID"] = worktree.Id,
            ["AGENTIDE_WORKTREE_NAME"] = worktree.Name,
            ["AGENTIDE_WORKTREE_PATH"] = worktree.Path,
            ["AGENTIDE_WORKTREE_BRANCH"] = worktree.BranchName,
            ["AGENTIDE_TICKET_ID"] = worktree.TicketId,
            ["AGENTIDE_AGENT"] = AgentTypeMetadata.ToBadgeText(agentType)
        };

        if (_localApiInfo is not null)
        {
            env["AGENTIDE_API"] = string.IsNullOrWhiteSpace(_localApiInfo.BaseUrl)
                ? "http://127.0.0.1:0"
                : _localApiInfo.BaseUrl;
            env["AGENTIDE_TOKEN"] = _localApiInfo.SessionToken;
        }

        if (bot is not null)
        {
            env["AGENTIDE_BOT"] = bot.Id;
            env["AGENTIDE_BOT_NAME"] = bot.Name;
            env["AGENTIDE_BOT_HARNESS"] = bot.HarnessPath;
        }

        return env;
    }

    private sealed class ActiveWorktreeRun
    {
        private readonly CancellationTokenSource _cts;
        private readonly TaskCompletionSource _completionTcs;
        private int _disposed;

        public CancellationToken Token => _cts.Token;
        public Task CompletionTask => _completionTcs.Task;

        public ActiveWorktreeRun(CancellationTokenSource cts, TaskCompletionSource completionTcs)
        {
            _cts = cts;
            _completionTcs = completionTcs;
        }

        public void CancelSafely()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already finished.
            }
        }

        public void MarkCompleted()
        {
            _completionTcs.TrySetResult();
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _cts.Dispose();
            }
        }
    }
}
