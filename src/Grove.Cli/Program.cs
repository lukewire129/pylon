using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Grove.Cli;
using Grove.Core.Core.Services;

var installer = new GrovePluginInstallerService();

if (args.Length == 0)
{
    return await GroveTuiApp.RunAsync();
}

var command = args[0].Trim().ToLowerInvariant().TrimStart('-');
switch (command)
{
    case "h":
    case "help":
        PrintUsage();
        return 0;

    case "tui":
        return await GroveTuiApp.RunAsync();

    case "ui":
    case "app":
        return LaunchDetachedDesktopUi(args.Skip(1).ToArray());

    case "install":
    {
        var target = args.Length > 1 ? args[1] : "all";
        var results = installer.Install(target);
        var exitCode = 0;
        foreach (var r in results)
        {
            var mark = r.Succeeded ? "[OK]" : "[ERR]";
            Console.WriteLine($"{mark} {r.Target,-8} {r.Message}");
            if (!string.IsNullOrWhiteSpace(r.ConfigPath))
            {
                Console.WriteLine($"             config: {r.ConfigPath}");
            }

            if (!r.Succeeded)
            {
                exitCode = 1;
            }
        }

        Console.WriteLine($"Hook script: {installer.HookScriptPath}");
        return exitCode;
    }

    case "uninstall":
    {
        var target = args.Length > 1 ? args[1] : "all";
        var results = installer.Uninstall(target);
        var exitCode = 0;
        foreach (var r in results)
        {
            var mark = r.Succeeded ? "[OK]" : "[ERR]";
            Console.WriteLine($"{mark} {r.Target,-8} {r.Message}");
            if (!r.Succeeded)
            {
                exitCode = 1;
            }
        }

        return exitCode;
    }

    case "status":
    {
        Console.WriteLine($"Grove home : {GrovePaths.UserRootDirectory}");
        Console.WriteLine($"Works root : {GrovePaths.DefaultWorksDirectory}");
        Console.WriteLine($"Hook script: {installer.HookScriptPath} ({(File.Exists(installer.HookScriptPath) ? "present" : "missing")})");
        var ping = await GroveTerminalDaemonClient.PingAsync();
        Console.WriteLine(ping is not null
            ? $"PTY daemon : RUNNING (pid {ping.Pid}, sessions {ping.SessionCount}, v{ping.Version})"
            : "PTY daemon : STOPPED");
        Console.WriteLine();
        foreach (var item in installer.GetStatus())
        {
            var state = item.IsInstalled ? "INSTALLED" : "NOT INSTALLED";
            Console.WriteLine($"  {item.Target,-8} [{state,-13}] {item.Detail}");
            Console.WriteLine($"           {item.ConfigPath}");
        }

        return 0;
    }

    case "daemon":
        return await HandleDaemonCommandAsync(args.Skip(1).ToArray());

    case "doctor":
        return await RunDoctorAsync(args.Skip(1).ToArray());

    default:
        Console.Error.WriteLine($"Unknown command: '{args[0]}'");
        PrintUsage();
        return 1;
}

static async Task<int> HandleDaemonCommandAsync(string[] subArgs)
{
    var sub = subArgs.Length == 0 ? "start" : subArgs[0].Trim().ToLowerInvariant();
    switch (sub)
    {
        case "start":
        {
            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                cts.Cancel();
            };

            using var server = new GroveTerminalDaemonServer();
            var started = await server.RunAsync(cts.Token);
            if (!started)
            {
                Console.WriteLine("Grove PTY daemon is already running.");
            }

            return 0;
        }

        case "status":
        {
            var ping = await GroveTerminalDaemonClient.PingAsync();
            if (ping is null)
            {
                Console.WriteLine("Grove PTY daemon is not running.");
                return 1;
            }

            Console.WriteLine($"Grove PTY daemon is running (pid {ping.Pid}, sessions {ping.SessionCount}, v{ping.Version}).");
            return 0;
        }

        case "list":
        {
            var sessions = await GroveTerminalDaemonClient.ListSessionsAsync();
            if (sessions.Count == 0)
            {
                Console.WriteLine("No active daemon terminal sessions.");
                return 0;
            }

            for (var i = 0; i < sessions.Count; i++)
            {
                var s = sessions[i];
                Console.WriteLine($"[{i + 1}] {s.SessionKey}\tclients={s.ClientCount}\trunning={s.IsRunning}\t{s.WorkingDirectory}");
            }

            return 0;
        }

        case "stop":
        {
            var stopped = await GroveTerminalDaemonClient.StopDaemonAsync();
            Console.WriteLine(stopped ? "Grove PTY daemon stopped." : "Grove PTY daemon is not running.");
            return stopped ? 0 : 1;
        }

        case "attach":
        {
            var ping = await GroveTerminalDaemonClient.PingAsync();
            if (ping is null)
            {
                Console.Error.WriteLine("Grove PTY daemon is not running.");
                return 1;
            }

            var sessions = await GroveTerminalDaemonClient.ListSessionsAsync();
            if (sessions.Count == 0)
            {
                Console.Error.WriteLine("No active daemon terminal sessions to attach.");
                return 1;
            }

            DaemonSessionInfo? targetSession;
            if (subArgs.Length < 2 || string.IsNullOrWhiteSpace(subArgs[1]))
            {
                targetSession = sessions.Count == 1
                    ? sessions[0]
                    : PromptSelectSession(sessions, "Multiple active sessions found:");
                if (targetSession is null)
                {
                    return 0;
                }
            }
            else
            {
                var query = subArgs[1].Trim();
                if (int.TryParse(query, out var index) && index >= 1 && index <= sessions.Count)
                {
                    targetSession = sessions[index - 1];
                }
                else
                {
                    var exact = sessions.FirstOrDefault(s => string.Equals(s.SessionKey, query, StringComparison.OrdinalIgnoreCase));
                    if (exact is not null)
                    {
                        targetSession = exact;
                    }
                    else
                    {
                        var matches = sessions
                            .Where(s => s.SessionKey.Contains(query, StringComparison.OrdinalIgnoreCase)
                                     || s.WorkingDirectory.Contains(query, StringComparison.OrdinalIgnoreCase))
                            .ToList();

                        if (matches.Count == 0)
                        {
                            Console.Error.WriteLine($"Session not found: '{query}'");
                            PrintIndexedSessions(sessions);
                            return 1;
                        }

                        targetSession = matches.Count == 1
                            ? matches[0]
                            : PromptSelectSession(matches, $"Multiple sessions match '{query}':");
                        if (targetSession is null)
                        {
                            return 0;
                        }
                    }
                }
            }

            var sessionKey = targetSession.SessionKey;
            EnableVirtualTerminalOutput();
            var prevOutEnc = Console.OutputEncoding;
            var prevInEnc = Console.InputEncoding;
            var prevTreatCtrlC = Console.TreatControlCAsInput;
            Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            Console.InputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            Console.TreatControlCAsInput = true;

            var exitedTcs = new TaskCompletionSource<int>();
            var cols = Math.Max(40, Console.WindowWidth);
            var rows = Math.Max(12, Console.WindowHeight);
            var session = new DaemonPowerShellSession(
                new PowerShellSessionOptions(
                    targetSession.WorkingDirectory,
                    new Dictionary<string, string>(),
                    InitialCols: cols,
                    InitialRows: rows,
                    SessionKey: sessionKey),
                GroveTerminalDaemonProtocol.DefaultPipeName,
                _ => Task.FromResult(true),
                fallbackFactory: null);

            session.OutputReceived += (_, chunk) => Console.Write(chunk);
            session.Exited += (_, code) => exitedTcs.TrySetResult(code);

            try
            {
                Console.WriteLine($"[Attached to '{sessionKey}' ({targetSession.WorkingDirectory}). Detach: Alt+D or Ctrl+B then D]");
                session.Start();

                // Nudge ConPTY resize so full-screen TUI apps (Claude/Codex/Antigravity) redraw immediately.
                if (cols > 41)
                {
                    session.Resize(cols - 1, rows);
                    await Task.Delay(30);
                }
                session.Resize(cols, rows);

                using var readCts = new CancellationTokenSource();
                var inputTask = Task.Run(async () =>
                {
                    var lastCols = cols;
                    var lastRows = rows;
                    var pendingCtrlB = false;
                    var ctrlBTick = 0L;

                    while (!readCts.Token.IsCancellationRequested && !exitedTcs.Task.IsCompleted)
                    {
                        var curCols = Math.Max(40, Console.WindowWidth);
                        var curRows = Math.Max(12, Console.WindowHeight);
                        if (curCols != lastCols || curRows != lastRows)
                        {
                            lastCols = curCols;
                            lastRows = curRows;
                            session.Resize(curCols, curRows);
                        }

                        if (pendingCtrlB && Environment.TickCount64 - ctrlBTick > 1000)
                        {
                            pendingCtrlB = false;
                            await session.SendInputAsync("\x02");
                        }

                        if (!Console.KeyAvailable)
                        {
                            await Task.Delay(15, readCts.Token);
                            continue;
                        }

                        var key = Console.ReadKey(intercept: true);

                        // Easy detach shortcuts: Alt+D, Ctrl+], or tmux-style Ctrl+B then D.
                        if ((key.Modifiers.HasFlag(ConsoleModifiers.Alt) && key.Key == ConsoleKey.D) ||
                            key.KeyChar == '\x1d')
                        {
                            break;
                        }

                        if (pendingCtrlB)
                        {
                            pendingCtrlB = false;
                            if (key.Key == ConsoleKey.D)
                            {
                                break;
                            }

                            await session.SendInputAsync("\x02");
                        }
                        else if (key.Modifiers.HasFlag(ConsoleModifiers.Control) && key.Key == ConsoleKey.B)
                        {
                            pendingCtrlB = true;
                            ctrlBTick = Environment.TickCount64;
                            continue;
                        }

                        var seq = MapConsoleKeyToVt(key);
                        if (!string.IsNullOrEmpty(seq))
                        {
                            await session.SendInputAsync(seq);
                        }
                    }
                }, CancellationToken.None);

                await Task.WhenAny(inputTask, exitedTcs.Task);
                readCts.Cancel();
                session.Detach();
                Console.WriteLine();
                Console.WriteLine($"[Detached from '{sessionKey}'.]");
            }
            finally
            {
                Console.TreatControlCAsInput = prevTreatCtrlC;
                Console.OutputEncoding = prevOutEnc;
                Console.InputEncoding = prevInEnc;
            }

            return 0;
        }

        default:
            Console.Error.WriteLine($"Unknown daemon subcommand: '{subArgs[0]}'");
            PrintUsage();
            return 1;
    }
}

static int LaunchDetachedDesktopUi(string[] forwardArgs)
{
    var uiExe = ResolveDesktopUiExecutable();
    if (string.IsNullOrWhiteSpace(uiExe) || !File.Exists(uiExe))
    {
        Console.Error.WriteLine("Grove desktop UI executable (Grove.exe) not found.");
        return 1;
    }

    try
    {
        var psi = new ProcessStartInfo
        {
            FileName = uiExe,
            UseShellExecute = true,
            WorkingDirectory = Environment.CurrentDirectory
        };
        if (forwardArgs.Length > 0)
        {
            psi.Arguments = string.Join(" ", forwardArgs.Select(a => a.Contains(' ') ? $"\"{a}\"" : a));
        }

        Process.Start(psi);
        return 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Failed to launch Grove UI: {ex.Message}");
        return 1;
    }
}

static string? ResolveDesktopUiExecutable()
{
    var currentExe = Environment.ProcessPath;
    var dir = !string.IsNullOrWhiteSpace(currentExe) ? Path.GetDirectoryName(currentExe) : null;
    var candidates = new List<string>();

    if (!string.IsNullOrWhiteSpace(dir))
    {
        // Installed layout: {app}\cli\grove.exe -> {app}\app\Grove.exe
        candidates.Add(Path.GetFullPath(Path.Combine(dir, "..", "app", "Grove.exe")));

        // Published alongside grove.exe (different file name check on case-insensitive Windows)
        var sameDir = Path.Combine(dir, "Grove.Desktop.exe");
        candidates.Add(sameDir);

        // Dev repo layout: src/Grove.Cli/bin/{Debug|Release}/net9.0/grove.exe -> src/Grove/bin/{Debug|Release}/net9.0-windows/Grove.exe
        foreach (var cfg in new[] { "Debug", "Release" })
        {
            candidates.Add(Path.GetFullPath(Path.Combine(dir, "..", "..", "..", "..", "Grove", "bin", cfg, "net9.0-windows", "Grove.exe")));
        }
    }

    foreach (var cfg in new[] { "Debug", "Release" })
    {
        candidates.Add(Path.GetFullPath(Path.Combine(Environment.CurrentDirectory, "src", "Grove", "bin", cfg, "net9.0-windows", "Grove.exe")));
    }

    foreach (var candidate in candidates)
    {
        if (File.Exists(candidate) &&
            !string.Equals(Path.GetFullPath(candidate), Path.GetFullPath(currentExe ?? string.Empty), StringComparison.OrdinalIgnoreCase))
        {
            return candidate;
        }
    }

    return null;
}

// grove doctor [--report <file>]: exit code 0 = fine, 1 = warnings, 2 = problems.
// The installer runs it after setup and opens the report when the code is not 0.
static async Task<int> RunDoctorAsync(string[] subArgs)
{
    var findings = GroveDoctor.Check(await GroveDoctor.GatherAsync());
    var marks = new Dictionary<DoctorLevel, string>
    {
        [DoctorLevel.Ok] = "[정상]",
        [DoctorLevel.Warn] = "[주의]",
        [DoctorLevel.Error] = "[문제]"
    };

    var text = new StringBuilder();
    text.AppendLine($"Grove 점검 · {Environment.ProcessPath}");
    foreach (var f in findings)
    {
        text.AppendLine($"{marks[f.Level]} {f.Title}: {f.Detail}");
        if (!string.IsNullOrWhiteSpace(f.Fix))
        {
            text.AppendLine($"       → {f.Fix}");
        }
    }

    text.AppendLine($"결과: 문제 {findings.Count(f => f.Level == DoctorLevel.Error)} · 주의 {findings.Count(f => f.Level == DoctorLevel.Warn)}");

    Console.OutputEncoding = Encoding.UTF8;
    Console.Write(text);

    var reportIndex = Array.FindIndex(subArgs, a => string.Equals(a, "--report", StringComparison.OrdinalIgnoreCase));
    if (reportIndex >= 0 && reportIndex + 1 < subArgs.Length)
    {
        File.WriteAllText(subArgs[reportIndex + 1], text.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
    }

    return GroveDoctor.ExitCode(findings);
}

static void PrintUsage()
{
    Console.WriteLine("Grove CLI — Terminal Workspace, Agent Hook & PTY Daemon Manager");
    Console.WriteLine();
    Console.WriteLine("Usage:");
    Console.WriteLine("  grove                                      Launch terminal workspace TUI (left sidebar + live terminal)");
    Console.WriteLine("  grove --ui | --app                         Launch Grove desktop UI (detached, returns prompt immediately)");
    Console.WriteLine("  grove --install <claude|codex|agy|all>     Install Grove lifecycle hooks");
    Console.WriteLine("  grove --uninstall <claude|codex|agy|all>   Remove Grove lifecycle hooks");
    Console.WriteLine("  grove --status                             Show Grove paths, daemon, and hook status");
    Console.WriteLine("  grove doctor [--report <file>]             Check state file, running Grove builds, hooks, PATH");
    Console.WriteLine("  grove --daemon [start|status|list|stop]    Manage persistent ConPTY terminal daemon");
    Console.WriteLine("  grove --daemon attach [index|query]        Mirror a running Grove terminal session");
    Console.WriteLine("  grove --help                               Show this help message");
}

static void PrintIndexedSessions(IReadOnlyList<DaemonSessionInfo> sessions)
{
    for (var i = 0; i < sessions.Count; i++)
    {
        var s = sessions[i];
        Console.WriteLine($"  [{i + 1}] {s.SessionKey}  (clients={s.ClientCount})  {s.WorkingDirectory}");
    }
}

static DaemonSessionInfo? PromptSelectSession(IReadOnlyList<DaemonSessionInfo> candidates, string header)
{
    Console.WriteLine(header);
    PrintIndexedSessions(candidates);
    Console.Write($"Select session [1-{candidates.Count}] (Enter to cancel): ");
    var raw = Console.ReadLine()?.Trim();
    if (string.IsNullOrWhiteSpace(raw))
    {
        return null;
    }

    if (int.TryParse(raw, out var idx) && idx >= 1 && idx <= candidates.Count)
    {
        return candidates[idx - 1];
    }

    Console.Error.WriteLine($"Invalid selection: '{raw}'");
    return null;
}

static string MapConsoleKeyToVt(ConsoleKeyInfo key) => key.Key switch
{
    ConsoleKey.Enter => "\r",
    ConsoleKey.Backspace => "\x7f",
    ConsoleKey.Tab => "\t",
    ConsoleKey.Escape => "\x1b",
    ConsoleKey.UpArrow => "\x1b[A",
    ConsoleKey.DownArrow => "\x1b[B",
    ConsoleKey.RightArrow => "\x1b[C",
    ConsoleKey.LeftArrow => "\x1b[D",
    ConsoleKey.Home => "\x1b[H",
    ConsoleKey.End => "\x1b[F",
    ConsoleKey.Delete => "\x1b[3~",
    ConsoleKey.PageUp => "\x1b[5~",
    ConsoleKey.PageDown => "\x1b[6~",
    _ => key.KeyChar != '\0' ? key.KeyChar.ToString() : string.Empty
};

static void EnableVirtualTerminalOutput()
{
    if (!OperatingSystem.IsWindows())
    {
        return;
    }

    const int StdOutputHandle = -11;
    const uint EnableVirtualTerminalProcessing = 0x0004;
    var handle = ConsoleNative.GetStdHandle(StdOutputHandle);
    if (handle != IntPtr.Zero && ConsoleNative.GetConsoleMode(handle, out var mode))
    {
        ConsoleNative.SetConsoleMode(handle, mode | EnableVirtualTerminalProcessing);
    }
}

internal static partial class ConsoleNative
{
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool SetConsoleMode(IntPtr hConsoleHandle, uint dwMode);
}
