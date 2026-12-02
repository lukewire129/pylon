using System.Diagnostics;
using System.Text;

namespace AgentIde.Core.Core.Services;

public sealed record PowerShellSessionOptions(
    string WorkingDirectory,
    IReadOnlyDictionary<string, string> EnvironmentVariables,
    string? StartupBannerCommand = null);

public interface IPowerShellSession : IDisposable
{
    event EventHandler<string>? OutputReceived;
    event EventHandler<string>? ErrorReceived;
    event EventHandler<int>? Exited;

    bool IsRunning { get; }
    string ShellDisplayName { get; }

    void Start();
    Task SendCommandAsync(string command);
    void Restart();
}

public interface IPowerShellSessionFactory
{
    IPowerShellSession Create(PowerShellSessionOptions options);
}

public sealed class PowerShellSessionFactory : IPowerShellSessionFactory
{
    public IPowerShellSession Create(PowerShellSessionOptions options)
    {
        return new PowerShellSession(options);
    }
}

public sealed class PowerShellSession : IPowerShellSession
{
    private readonly PowerShellSessionOptions _options;
    private readonly object _sync = new();
    private Process? _process;
    private bool _disposed;

    public event EventHandler<string>? OutputReceived;
    public event EventHandler<string>? ErrorReceived;
    public event EventHandler<int>? Exited;

    public bool IsRunning
    {
        get
        {
            lock (_sync)
            {
                return _process is { HasExited: false };
            }
        }
    }

    public string ShellDisplayName { get; private set; } = "PowerShell";

    public PowerShellSession(PowerShellSessionOptions options)
    {
        _options = options;
    }

    public void Start()
    {
        lock (_sync)
        {
            if (_disposed || _process is { HasExited: false })
            {
                return;
            }

            var shellExe = ResolveShellExecutable();
            ShellDisplayName = Path.GetFileNameWithoutExtension(shellExe);

            var workingDir = Directory.Exists(_options.WorkingDirectory)
                ? _options.WorkingDirectory
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            var startInfo = new ProcessStartInfo
            {
                FileName = shellExe,
                Arguments = "-NoLogo -NoProfile -NoExit -Command -",
                WorkingDirectory = workingDir,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            foreach (var kv in _options.EnvironmentVariables)
            {
                startInfo.Environment[kv.Key] = kv.Value;
            }

            var process = new Process
            {
                StartInfo = startInfo,
                EnableRaisingEvents = true
            };

            process.OutputDataReceived += (_, args) =>
            {
                if (args.Data is not null)
                {
                    OutputReceived?.Invoke(this, args.Data);
                }
            };

            process.ErrorDataReceived += (_, args) =>
            {
                if (args.Data is not null)
                {
                    ErrorReceived?.Invoke(this, args.Data);
                }
            };

            process.Exited += (_, _) =>
            {
                var exitCode = 0;
                try
                {
                    exitCode = process.ExitCode;
                }
                catch
                {
                    // Process already disposed.
                }

                Exited?.Invoke(this, exitCode);
            };

            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            // Enforce UTF-8 output so Korean characters render accurately.
            process.StandardInput.WriteLine("[Console]::OutputEncoding = [System.Text.Encoding]::UTF8");
            if (!string.IsNullOrWhiteSpace(_options.StartupBannerCommand))
            {
                process.StandardInput.WriteLine(_options.StartupBannerCommand);
            }

            process.StandardInput.Flush();
            _process = process;
        }
    }

    public async Task SendCommandAsync(string command)
    {
        Process? current;
        lock (_sync)
        {
            current = _process;
        }

        if (current is null || current.HasExited)
        {
            Start();
            lock (_sync)
            {
                current = _process;
            }
        }

        if (current is null || current.HasExited)
        {
            ErrorReceived?.Invoke(this, "PowerShell 세션을 시작할 수 없습니다.");
            return;
        }

        await current.StandardInput.WriteLineAsync(command);
        await current.StandardInput.FlushAsync();
    }

    public void Restart()
    {
        StopInternal();
        Start();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        StopInternal();
    }

    private void StopInternal()
    {
        Process? processToStop;
        lock (_sync)
        {
            processToStop = _process;
            _process = null;
        }

        if (processToStop is null)
        {
            return;
        }

        try
        {
            if (!processToStop.HasExited)
            {
                processToStop.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Ignore shutdown races.
        }
        finally
        {
            processToStop.Dispose();
        }
    }

    private static string ResolveShellExecutable()
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var pwshCandidate = Path.Combine(dir.Trim(), "pwsh.exe");
            if (File.Exists(pwshCandidate))
            {
                return pwshCandidate;
            }
        }

        return "powershell.exe";
    }
}
