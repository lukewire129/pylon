using System.Diagnostics;
using System.Text;
using Pylon.Core.Domain;

namespace Pylon.Core.Chat;

/// <summary>
/// `grok` (Grok Build CLI) 로 대화한다. grok 은 stdin 으로 이어 받는 모드가 없어서 한 턴마다
/// `grok --prompt-file … --output-format stream-json` 을 한 번 실행한다. 첫 턴은 -s 로 세션 id 를 정해 주고,
/// 다음 턴부터는 --resume 으로 같은 세션을 잇는다. 답하는 중에 보낸 메시지는 줄을 세워 두었다가 차례로 보낸다.
/// 프롬프트는 파일로 넘긴다 (명령줄 길이 제한, '-' 로 시작하는 글).
/// </summary>
public sealed class GrokChatSession : CliChatSessionBase
{
    private static readonly SemaphoreSlim ModelsGate = new(1, 1);
    private static IReadOnlyList<(string Value, string Name)>? s_models;

    private readonly Queue<string> _queue = new();
    private GrokStreamTranslator _translator = new();
    private bool _sessionConfirmed;
    private bool _turnEnded;
    private string? _promptFile;

    public GrokChatSession(string workingDirectory)
        : base(workingDirectory)
    {
    }

    public override AgentType Agent => AgentType.Grok;

    public override void Restore(string? sessionId, string? permissionMode, string? model = null)
    {
        base.Restore(sessionId, permissionMode, model);
        _sessionConfirmed = SessionId is not null;
    }

    /// <param name="sessionId">이 대화의 grok 세션 id.</param>
    /// <param name="resume">true 면 이미 있는 세션을 잇고(--resume), false 면 그 id 로 새 세션을 만든다(-s).</param>
    public static IReadOnlyList<string> BuildArguments(
        string promptFile,
        string sessionId,
        bool resume,
        string? permissionMode = null,
        string? model = null)
    {
        var args = new List<string>
        {
            "--prompt-file", promptFile,
            "--output-format", "stream-json",
            "--include-partial-messages",
            resume ? "--resume" : "--session-id", sessionId
        };
        if (ClaudeChatSession.IsValidPermissionMode(permissionMode) && permissionMode is not null)
        {
            args.Add("--permission-mode");
            args.Add(permissionMode);
        }

        if (!string.IsNullOrWhiteSpace(model))
        {
            args.Add("--model");
            args.Add(model);
        }

        return args;
    }

    public override void SendUserMessage(string text)
    {
        lock (ProcessGate)
        {
            _queue.Enqueue(text);
            if (!IsRunning)
            {
                StartNextTurn();
            }
        }
    }

    /// <summary>줄의 맨 앞 메시지로 grok 을 한 번 실행한다. ProcessGate 안에서 부른다.</summary>
    private void StartNextTurn()
    {
        while (_queue.Count > 0 && !IsDisposed)
        {
            var text = _queue.Dequeue();
            var resume = _sessionConfirmed && SessionId is not null;
            SessionId ??= Guid.NewGuid().ToString();
            string file;
            try
            {
                file = Path.Combine(Path.GetTempPath(), $"pylon-grok-{Guid.NewGuid():N}.txt");
                File.WriteAllText(file, text, new UTF8Encoding(false));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Raise(Error($"Grok 에 보낼 메시지를 준비하지 못했습니다: {ex.Message}"));
                continue;
            }

            _turnEnded = false;
            _promptFile = file;
            if (StartProcess(AgentCliLocator.FindGrok(), BuildArguments(file, SessionId, resume, PermissionMode, Model), redirectInput: false))
            {
                return;
            }

            DeletePromptFile();
            _queue.Clear();   // 실행 파일이 없으면 뒤의 메시지도 보낼 수 없다
        }
    }

    public override void Interrupt()
    {
        lock (ProcessGate)
        {
            _queue.Clear();
            if (!IsRunning)
            {
                return;
            }

            StopProcess();
            DeletePromptFile();
        }

        Raise(InterruptedTurnEnd());
    }

    public override void StartNewConversation()
    {
        lock (ProcessGate)
        {
            _queue.Clear();
            base.StartNewConversation();
            DeletePromptFile();
            _sessionConfirmed = false;
        }
    }

    public override void ResumeFrom(string sessionId)
    {
        lock (ProcessGate)
        {
            _queue.Clear();
            base.ResumeFrom(sessionId);
            DeletePromptFile();
            _sessionConfirmed = true;
        }
    }

    protected override void OnProcessStarted(Process process)
    {
        _translator = new GrokStreamTranslator();
    }

    protected override void HandleLine(string line)
    {
        foreach (var evt in _translator.Translate(line))
        {
            var type = evt["type"]?.GetValue<string>();
            if (type == "session" && evt["sessionId"]?.GetValue<string>() is { Length: > 0 } sid)
            {
                SessionId = sid;
                _sessionConfirmed = true;
            }
            else if (type == "turnEnd")
            {
                _turnEnded = true;
            }

            Raise(evt);
        }
    }

    protected override void OnProcessExited(int exitCode, string stderrTail)
    {
        lock (ProcessGate)
        {
            DeletePromptFile();

            // 한 턴이 끝나 grok 이 정상 종료한 것: 사용량 기준을 비우고(턴마다 새 프로세스) 다음 메시지로 넘어간다.
            var processEnd = new System.Text.Json.Nodes.JsonObject { ["type"] = "processEnd" };
            if (_turnEnded)
            {
                processEnd["reason"] = "turnExit";
            }

            Raise(processEnd);
            if (!_turnEnded)
            {
                base.OnProcessExited(exitCode, stderrTail);
            }

            StartNextTurn();
        }
    }

    private void DeletePromptFile()
    {
        if (_promptFile is null)
        {
            return;
        }

        try
        {
            File.Delete(_promptFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 임시 파일이라 남아도 괜찮다.
        }

        _promptFile = null;
    }

    public override void Dispose()
    {
        lock (ProcessGate)
        {
            _queue.Clear();
        }

        base.Dispose();
        DeletePromptFile();
    }

    protected override async Task<IReadOnlyList<(string Value, string Name)>> LoadModelsAsync()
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

            var output = await RunCliAsync(AgentCliLocator.FindGrok(), ["models"], TimeSpan.FromSeconds(30)).ConfigureAwait(false);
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

    /// <summary>`grok models` 출력: "Available models:" 아래 "  - 모델" / "  * 모델 (default)" 줄. "default" 는 기본값이라 뺀다.</summary>
    public static IReadOnlyList<(string Value, string Name)> ParseModels(string output)
    {
        var models = new List<(string, string)>();
        var inList = false;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("Available models", StringComparison.OrdinalIgnoreCase))
            {
                inList = true;
                continue;
            }

            if (!inList || line.Length < 3 || (line[0] != '-' && line[0] != '*') || line[1] != ' ')
            {
                continue;
            }

            var body = line[2..].Trim();
            var isDefault = body.EndsWith("(default)", StringComparison.OrdinalIgnoreCase);
            var value = isDefault ? body[..^"(default)".Length].Trim() : body;
            if (value.Length == 0 || value.Equals("default", StringComparison.OrdinalIgnoreCase) || value.Contains(' '))
            {
                continue;
            }

            models.Add((value, isDefault ? value + " (기본)" : value));
        }

        return models;
    }
}
