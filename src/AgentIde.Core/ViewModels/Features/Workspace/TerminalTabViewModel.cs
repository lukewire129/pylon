using System.Collections.ObjectModel;
using AgentIde.Core.Core.Domain;
using AgentIde.Core.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AgentIde.Core.ViewModels.Features.Workspace;

public sealed record TerminalLineItem(string Text, bool IsError, bool IsCommand);

public sealed partial class TerminalTabViewModel : WorkspaceTabViewModel
{
    private const int MaxLines = 800;

    private readonly IPowerShellSession _session;
    private readonly IUiDispatcher _dispatcher;
    private readonly List<string> _commandHistory = [];
    private int _historyIndex = -1;

    public bool IsAgentTerminal { get; }
    public string WorkingDirectory { get; }
    public string? BotName { get; }
    public string? BotRole { get; }
    public string? AgentBadge { get; }
    public string? AgentLaunchCommand { get; }
    public string ContextSummary { get; }

    public ObservableCollection<TerminalLineItem> OutputLines { get; } = [];

    [ObservableProperty]
    private string _commandInput = string.Empty;

    [ObservableProperty]
    private bool _isSessionRunning;

    [ObservableProperty]
    private string _shellName = "PowerShell";

    public TerminalTabViewModel(
        string tabKey,
        string title,
        string workingDirectory,
        IPowerShellSessionFactory sessionFactory,
        IUiDispatcher dispatcher,
        IReadOnlyDictionary<string, string> environmentVariables,
        BotModel? bot = null,
        string? contextSummary = null)
        : base(
            tabKey,
            bot is not null ? WorkspaceTabKind.AgentTerminal : WorkspaceTabKind.PowerShellTerminal,
            title,
            bot is not null ? $"{bot.Role} · {bot.AgentBadge}" : workingDirectory)
    {
        _dispatcher = dispatcher;
        IsAgentTerminal = bot is not null;
        WorkingDirectory = workingDirectory;
        BotName = bot?.Name;
        BotRole = bot?.Role;
        AgentBadge = bot?.AgentBadge;
        AgentLaunchCommand = bot is not null
            ? AgentTypeMetadata.GetDefaultLaunchCommand(bot.AgentType, bot.Name)
            : null;
        ContextSummary = contextSummary ?? $"작업 경로: {workingDirectory}";

        var startupBanner = bot is not null
            ? $"Write-Host '[AgentIde] 봇 세션 준비 완료: {bot.Name} ({bot.AgentBadge}) | API=' $env:AGENTIDE_API"
            : $"Write-Host '[AgentIde] PowerShell 세션 준비 완료: ' (Get-Location).Path";

        _session = sessionFactory.Create(new PowerShellSessionOptions(
            workingDirectory,
            environmentVariables,
            startupBanner));

        _session.OutputReceived += OnSessionOutput;
        _session.ErrorReceived += OnSessionError;
        _session.Exited += OnSessionExited;

        StartSession();
    }

    [RelayCommand]
    private async Task ExecuteCommandAsync()
    {
        var command = CommandInput.Trim();
        if (string.IsNullOrWhiteSpace(command))
        {
            return;
        }

        CommandInput = string.Empty;
        _commandHistory.Add(command);
        _historyIndex = _commandHistory.Count;

        AppendLine($"PS> {command}", isError: false, isCommand: true);
        await _session.SendCommandAsync(command);
    }

    [RelayCommand]
    private async Task LaunchConnectedAgentAsync()
    {
        if (string.IsNullOrWhiteSpace(AgentLaunchCommand))
        {
            return;
        }

        AppendLine($"PS> {AgentLaunchCommand}", isError: false, isCommand: true);
        await _session.SendCommandAsync(AgentLaunchCommand);
    }

    [RelayCommand]
    private void ClearOutput()
    {
        OutputLines.Clear();
    }

    [RelayCommand]
    private void RestartSession()
    {
        AppendLine("[세션을 재시작합니다...]", isError: false, isCommand: false);
        _session.Restart();
        IsSessionRunning = _session.IsRunning;
        ShellName = _session.ShellDisplayName;
    }

    public void NavigateHistory(int direction)
    {
        if (_commandHistory.Count == 0)
        {
            return;
        }

        _historyIndex = Math.Clamp(_historyIndex + direction, 0, _commandHistory.Count);
        CommandInput = _historyIndex < _commandHistory.Count
            ? _commandHistory[_historyIndex]
            : string.Empty;
    }

    public override void OnClosed()
    {
        _session.OutputReceived -= OnSessionOutput;
        _session.ErrorReceived -= OnSessionError;
        _session.Exited -= OnSessionExited;
        _session.Dispose();
    }

    private void StartSession()
    {
        try
        {
            _session.Start();
            IsSessionRunning = _session.IsRunning;
            ShellName = _session.ShellDisplayName;
        }
        catch (Exception ex)
        {
            IsSessionRunning = false;
            AppendLine($"PowerShell 시작 실패: {ex.Message}", isError: true, isCommand: false);
        }
    }

    private void OnSessionOutput(object? sender, string line)
    {
        _dispatcher.Invoke(() => AppendLine(line, isError: false, isCommand: false));
    }

    private void OnSessionError(object? sender, string line)
    {
        _dispatcher.Invoke(() => AppendLine(line, isError: true, isCommand: false));
    }

    private void OnSessionExited(object? sender, int exitCode)
    {
        _dispatcher.Invoke(() =>
        {
            IsSessionRunning = false;
            AppendLine($"[프로세스 종료: 코드 {exitCode}]", isError: exitCode != 0, isCommand: false);
        });
    }

    private void AppendLine(string text, bool isError, bool isCommand)
    {
        OutputLines.Add(new TerminalLineItem(text, isError, isCommand));
        while (OutputLines.Count > MaxLines)
        {
            OutputLines.RemoveAt(0);
        }
    }
}
