using System.Diagnostics;
using System.Text.Json.Nodes;
using Pylon.Core.Domain;

namespace Pylon.Core.Chat;

/// <summary>
/// `agy` (Antigravity CLI) 를 stream-json 양방향 모드로 띄워 대화한다.
/// stdin 에 한 줄씩 `{"event":"user","message":{"content":"…"}}` 를 쓰면 한 줄마다 한 턴을 돈다 (차례로 처리).
/// 프로세스는 첫 메시지 때 띄우고, 끝나 있으면 --resume 대화 id 로 이어간다.
/// 권한 모드와 모델은 시작 인자라서, 바꾸면 다음 메시지 때 프로세스를 다시 띄운다.
/// </summary>
public sealed class AgyChatSession : CliChatSessionBase
{
    private static readonly SemaphoreSlim ModelsGate = new(1, 1);
    private static IReadOnlyList<(string Value, string Name)>? s_models;

    private AgyStreamTranslator _translator = new();
    private bool _restartPending;
    private int _activeTurns;

    public AgyChatSession(string workingDirectory)
        : base(workingDirectory)
    {
    }

    public override AgentType Agent => AgentType.Agy;

    /// <summary>화면의 권한 모드를 agy 의 --mode 값으로 바꾼다. default/null 은 사용자의 agy 설정을 따른다.</summary>
    public static string? ToAgyMode(string? mode) => mode switch
    {
        "acceptEdits" => "accept-edits",
        "auto" => "auto",
        "plan" => "plan",
        _ => null
    };

    public static IReadOnlyList<string> BuildArguments(string? resumeId, string? permissionMode = null, string? model = null)
    {
        // -p 를 붙이면 그 뒤 인자를 프롬프트로 먹으므로 붙이지 않는다. stdin 의 한 줄이 한 턴이다.
        var args = new List<string> { "--input-format", "stream-json", "--output-format", "stream-json" };
        if (ToAgyMode(permissionMode) is { } mode)
        {
            args.Add("--mode");
            args.Add(mode);
        }

        if (!string.IsNullOrWhiteSpace(model))
        {
            args.Add("--model");
            args.Add(model);
        }

        if (!string.IsNullOrWhiteSpace(resumeId))
        {
            args.Add("--resume");
            args.Add(resumeId);
        }

        return args;
    }

    public static string BuildUserLine(string text) =>
        new JsonObject
        {
            ["event"] = "user",
            ["message"] = new JsonObject { ["content"] = text }
        }.ToJsonString();

    public override void SendUserMessage(string text)
    {
        lock (ProcessGate)
        {
            if (_restartPending && Volatile.Read(ref _activeTurns) == 0)
            {
                StopProcess();   // 바뀐 모드/모델로 다시 띄운다. 대화는 --resume 으로 이어간다.
                _restartPending = false;
            }
            else if (!IsRunning)
            {
                _restartPending = false;   // 어차피 새로 띄우므로 지금 값이 들어간다
            }

            if (!StartProcess(AgentCliLocator.FindAgy(), BuildArguments(SessionId, PermissionMode, Model), redirectInput: true))
            {
                return;
            }

            Interlocked.Increment(ref _activeTurns);
        }

        WriteLine(BuildUserLine(text));
    }

    public override void Interrupt()
    {
        // agy 의 stream 입력에는 중단 메시지가 없다: 프로세스를 멈추고 다음 메시지에서 이어간다.
        if (!IsRunning)
        {
            return;
        }

        StopProcess();
        Volatile.Write(ref _activeTurns, 0);
        Raise(InterruptedTurnEnd());
    }

    public override void SetPermissionMode(string? mode)
    {
        var before = PermissionMode;
        base.SetPermissionMode(mode);
        _restartPending |= before != PermissionMode && IsRunning;
    }

    public override Task<string?> SetModelAsync(string? model)
    {
        var before = Model;
        var result = base.SetModelAsync(model);
        _restartPending |= before != Model && IsRunning;
        if (before != Model)
        {
            _translator.Model = Model;
        }

        return result;
    }

    public override void StartNewConversation()
    {
        base.StartNewConversation();
        Volatile.Write(ref _activeTurns, 0);
    }

    public override void ResumeFrom(string sessionId)
    {
        base.ResumeFrom(sessionId);
        Volatile.Write(ref _activeTurns, 0);
    }

    protected override void OnProcessStarted(Process process)
    {
        _translator = new AgyStreamTranslator { Model = Model };
        Volatile.Write(ref _activeTurns, 0);
    }

    protected override void HandleLine(string line)
    {
        foreach (var evt in _translator.Translate(line))
        {
            var type = evt["type"]?.GetValue<string>();
            if (type == "session" && evt["sessionId"]?.GetValue<string>() is { Length: > 0 } sid)
            {
                SessionId = sid;
            }
            else if (type == "turnEnd" && Interlocked.Decrement(ref _activeTurns) < 0)
            {
                Volatile.Write(ref _activeTurns, 0);
            }

            Raise(evt);
        }
    }

    protected override void OnProcessExited(int exitCode, string stderrTail)
    {
        Volatile.Write(ref _activeTurns, 0);
        base.OnProcessExited(exitCode, stderrTail);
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

            var output = await RunCliAsync(AgentCliLocator.FindAgy(), ["models"], TimeSpan.FromSeconds(30)).ConfigureAwait(false);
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
}
