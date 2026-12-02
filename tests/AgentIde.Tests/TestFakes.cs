using AgentIde.Core.Core.Services;
using AgentIde.Core.Core.Workers;

namespace AgentIde.Tests;

internal sealed class FakePowerShellSession : IPowerShellSession
{
    public PowerShellSessionOptions Options { get; }
    public List<string> SentCommands { get; } = [];
    public List<string> SentInputs { get; } = [];
    public List<(int Cols, int Rows)> ResizeCalls { get; } = [];
    public bool IsDisposed { get; private set; }
    public bool IsRunning { get; private set; }
    public string ShellDisplayName => "pwsh-fake";

    public event EventHandler<string>? OutputReceived;
    public event EventHandler<int>? Exited;

    public FakePowerShellSession(PowerShellSessionOptions options)
    {
        Options = options;
    }

    public void Start()
    {
        IsRunning = true;
        OutputReceived?.Invoke(this, "fake-started\r\n");
    }

    public Task SendInputAsync(string data)
    {
        SentInputs.Add(data);
        OutputReceived?.Invoke(this, data);
        return Task.CompletedTask;
    }

    public Task SendCommandAsync(string command)
    {
        SentCommands.Add(command);
        OutputReceived?.Invoke(this, $"echo:{command}\r\n");
        return Task.CompletedTask;
    }

    public void Resize(int cols, int rows)
    {
        ResizeCalls.Add((cols, rows));
    }

    public void Restart()
    {
        IsRunning = true;
    }

    public void Dispose()
    {
        IsRunning = false;
        IsDisposed = true;
        Exited?.Invoke(this, 0);
    }

    public void EmitOutput(string chunk)
    {
        OutputReceived?.Invoke(this, chunk);
    }
}

internal sealed class FakePowerShellSessionFactory : IPowerShellSessionFactory
{
    public List<FakePowerShellSession> CreatedSessions { get; } = [];

    public IPowerShellSession Create(PowerShellSessionOptions options)
    {
        var session = new FakePowerShellSession(options);
        CreatedSessions.Add(session);
        return session;
    }
}

internal sealed class FakeFolderPickerService : IFolderPickerService
{
    public string? NextResult { get; set; }

    public string? PickFolder(string title)
    {
        return NextResult;
    }
}

internal sealed class FakeLocalApiInfo : ILocalApiInfo
{
    public string BaseUrl { get; set; } = "http://127.0.0.1:54321";
    public string SessionToken { get; set; } = "test-session-token";
    public bool IsRunning { get; set; } = true;
    public event EventHandler? Ready;

    public void RaiseReady()
    {
        Ready?.Invoke(this, EventArgs.Empty);
    }
}
