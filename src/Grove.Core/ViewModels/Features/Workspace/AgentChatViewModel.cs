using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Grove.Core.Core.Domain;
using Grove.Core.Core.Services;

namespace Grove.Core.ViewModels.Features.Workspace;

/// <summary>
/// Chat view of the agent running in one terminal pane: bubbles come from the agent's transcript file,
/// and sent prompts are typed into the same terminal session, so terminal and chat stay one conversation.
/// </summary>
public sealed partial class AgentChatViewModel : ObservableObject
{
    private const int MaxEntries = 600;
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(1000);
    private static readonly TimeSpan ResolveInterval = TimeSpan.FromSeconds(4);
    // The transcript is created a moment before the terminal title reports the agent; don't miss it.
    private static readonly TimeSpan StartGrace = TimeSpan.FromSeconds(30);
    // Bracketed paste keeps multi-line prompts as one message; Enter goes separately so the TUI treats it as submit.
    private const string PasteStart = "\x1b[200~";
    private const string PasteEnd = "\x1b[201~";
    private static readonly TimeSpan SubmitDelay = TimeSpan.FromMilliseconds(80);

    private readonly TerminalTabViewModel _terminal;
    private readonly IUiDispatcher _dispatcher;
    private readonly object _pollSync = new();
    private Timer? _timer;
    private AgentTranscriptReader? _reader;
    private AgentType? _readerAgent;
    private DateTimeOffset _lastResolveAt = DateTimeOffset.MinValue;
    private int _polling;

    public ObservableCollection<AgentChatEntry> Entries { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    private string _draftInput = string.Empty;

    [ObservableProperty]
    private string _statusText = "대화 기록을 찾는 중…";

    public AgentChatViewModel(TerminalTabViewModel terminal, IUiDispatcher dispatcher)
    {
        _terminal = terminal;
        _dispatcher = dispatcher;
    }

    /// <summary>Polls the transcript; the view calls this only while it is on screen.</summary>
    public void Start()
    {
        lock (_pollSync)
        {
            _timer ??= new Timer(_ => Poll(), null, TimeSpan.Zero, PollInterval);
        }
    }

    public void Stop()
    {
        lock (_pollSync)
        {
            _timer?.Dispose();
            _timer = null;
        }
    }

    private bool CanSend() => !string.IsNullOrWhiteSpace(DraftInput);

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task SendAsync()
    {
        var text = DraftInput.Trim();
        if (text.Length == 0)
        {
            return;
        }

        DraftInput = string.Empty;
        var normalized = text.Replace("\r\n", "\n");
        await _terminal.SendRawInputAsync(normalized.Contains('\n') ? PasteStart + normalized + PasteEnd : normalized);
        await Task.Delay(SubmitDelay);
        await _terminal.SendRawInputAsync("\r");
    }

    /// <summary>Keys the agent TUI asks for outside a prompt: Esc (interrupt), Enter, and numbered permission choices.</summary>
    [RelayCommand]
    private Task SendKey(string? key) => key switch
    {
        "esc" => _terminal.SendRawInputAsync("\x1b"),
        "enter" => _terminal.SendRawInputAsync("\r"),
        { Length: 1 } digit when char.IsDigit(digit[0]) => _terminal.SendRawInputAsync(digit),
        _ => Task.CompletedTask
    };

    private void Poll()
    {
        // A slow disk scan must not stack timer callbacks.
        if (Interlocked.Exchange(ref _polling, 1) == 1)
        {
            return;
        }

        try
        {
            var agent = _terminal.ActiveAgentType;
            if (agent is not (AgentType.Claude or AgentType.Codex))
            {
                return;
            }

            if (_reader is null || _readerAgent != agent || DateTimeOffset.UtcNow - _lastResolveAt >= ResolveInterval)
            {
                ResolveTranscript(agent.Value);
            }

            if (_reader is null)
            {
                return;
            }

            var added = _reader.ReadNew();
            if (added.Count > 0)
            {
                _dispatcher.Invoke(() =>
                {
                    foreach (var entry in added)
                    {
                        Entries.Add(entry);
                    }

                    while (Entries.Count > MaxEntries)
                    {
                        Entries.RemoveAt(0);
                    }
                });
            }
        }
        catch (Exception)
        {
            // A timer-thread exception would take the app down; the next tick simply tries again.
        }
        finally
        {
            Interlocked.Exchange(ref _polling, 0);
        }
    }

    private void ResolveTranscript(AgentType agent)
    {
        _lastResolveAt = DateTimeOffset.UtcNow;
        var notBefore = _terminal.AgentStartedAt is { } started ? started - StartGrace : (DateTimeOffset?)null;
        var path = AgentTranscriptReader.FindTranscript(agent, _terminal.WorkingDirectory, _terminal.LastAgentSessionId, notBefore);

        if (path is null)
        {
            if (_reader is null)
            {
                _dispatcher.Invoke(() => StatusText = "아직 대화 기록이 없습니다. 아래에 프롬프트를 입력하면 시작됩니다.");
            }

            return;
        }

        if (_reader is not null && _readerAgent == agent &&
            string.Equals(_reader.FilePath, path, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // New conversation (agent restarted, /clear, resume): start the bubbles over.
        _reader = new AgentTranscriptReader(path, agent);
        _readerAgent = agent;
        _dispatcher.Invoke(() =>
        {
            Entries.Clear();
            StatusText = Path.GetFileName(path);
        });
    }
}
