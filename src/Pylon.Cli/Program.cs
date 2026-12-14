using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Pylon.Cli;
using Pylon.Core.Domain;
using Pylon.Core.Services;
using Velopack;

var velopackBuilder = VelopackApp.Build();
if (OperatingSystem.IsWindows())
{
    velopackBuilder
        .OnAfterInstallFastCallback(_ => PylonPathEnvironmentHelper.AddCurrentAppDirectoryToUserPath())
        .OnAfterUpdateFastCallback(_ => PylonPathEnvironmentHelper.AddCurrentAppDirectoryToUserPath())
        .OnBeforeUninstallFastCallback(_ =>
        {
            try
            {
                PylonTerminalDaemonClient.StopDaemonAsync(timeoutMs: 1000).GetAwaiter().GetResult();
            }
            catch
            {
                // Best-effort daemon shutdown on uninstall.
            }

            PylonPathEnvironmentHelper.RemoveCurrentAppDirectoryFromUserPath();
        });
}

velopackBuilder.Run();

var installer = new PylonPluginInstallerService();
var skillInstaller = new PylonSkillInstallerService();

var command = args.Length == 0 ? string.Empty : args[0].Trim().ToLowerInvariant().TrimStart('-');

#if DEBUG
// A Debug build has no setup program: opening a screen puts the agent hooks and the skill in place.
if (command is "" or "tui" or "ui" or "app")
{
    var installed = PylonDevSetup.EnsureAgentIntegration();
    if (installed.Count > 0 && command is not "")
    {
        Console.Error.WriteLine($"[debug] installed: {string.Join(", ", installed)}");
    }
}
#endif

if (args.Length == 0)
{
    return await PylonTuiApp.RunAsync();
}

switch (command)
{
    case "h":
    case "help":
        PrintUsage();
        return 0;

    case "tui":
        return await PylonTuiApp.RunAsync();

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
        if (string.Equals(target, "all", StringComparison.OrdinalIgnoreCase))
        {
            exitCode = Math.Max(exitCode, PrintSkillResults(skillInstaller.Install()));
        }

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

        if (string.Equals(target, "all", StringComparison.OrdinalIgnoreCase))
        {
            exitCode = Math.Max(exitCode, PrintSkillResults(skillInstaller.Uninstall()));
        }

        return exitCode;
    }

    case "status":
    {
        Console.WriteLine($"Pylon home : {PylonPaths.UserRootDirectory}");
        Console.WriteLine($"Works root : {PylonPaths.DefaultWorksDirectory}");
        Console.WriteLine($"Hook script: {installer.HookScriptPath} ({(File.Exists(installer.HookScriptPath) ? "present" : "missing")})");
        var ping = await PylonTerminalDaemonClient.PingAsync();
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

        Console.WriteLine();
        PrintSkillStatus(skillInstaller);
        return 0;
    }

    case "skill":
        return HandleSkillCommand(args.Skip(1).ToArray(), skillInstaller);

    case "agent":
        return await HandleAgentCommandAsync(args.Skip(1).ToArray());

    case "card":
        return await HandleCardCommandAsync(args.Skip(1).ToArray());

    case "daemon":
        return await HandleDaemonCommandAsync(args.Skip(1).ToArray());

    case "doctor":
        return await RunDoctorAsync(args.Skip(1).ToArray());

    case "update":
        return await HandleUpdateCommandAsync(args.Skip(1).ToArray());

    case "v":
    case "version":
        Console.WriteLine($"pylon {PylonUpdateConfig.GetAssemblyVersionString()}");
        return 0;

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

            using var server = new PylonTerminalDaemonServer();
            var started = await server.RunAsync(cts.Token);
            if (!started)
            {
                Console.WriteLine("Pylon PTY daemon is already running.");
            }

            return 0;
        }

        case "status":
        {
            var ping = await PylonTerminalDaemonClient.PingAsync();
            if (ping is null)
            {
                Console.WriteLine("Pylon PTY daemon is not running.");
                return 1;
            }

            Console.WriteLine($"Pylon PTY daemon is running (pid {ping.Pid}, sessions {ping.SessionCount}, v{ping.Version}).");
            return 0;
        }

        case "list":
        {
            var sessions = await PylonTerminalDaemonClient.ListSessionsAsync();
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
            var stopped = await PylonTerminalDaemonClient.StopDaemonAsync();
            Console.WriteLine(stopped ? "Pylon PTY daemon stopped." : "Pylon PTY daemon is not running.");
            return stopped ? 0 : 1;
        }

        case "attach":
        {
            var ping = await PylonTerminalDaemonClient.PingAsync();
            if (ping is null)
            {
                Console.Error.WriteLine("Pylon PTY daemon is not running.");
                return 1;
            }

            var sessions = await PylonTerminalDaemonClient.ListSessionsAsync();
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
                PylonTerminalDaemonProtocol.DefaultPipeName,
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
        Console.Error.WriteLine("Pylon desktop UI executable (Pylon.exe) not found.");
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
        Console.Error.WriteLine($"Failed to launch Pylon UI: {ex.Message}");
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
        // Legacy Inno Setup layout: {app}\cli\pylon.exe -> {app}\app\Pylon.exe
        candidates.Add(Path.GetFullPath(Path.Combine(dir, "..", "app", "Pylon.exe")));

        // Published alongside pylon.exe (different file name check on case-insensitive Windows)
        var sameDir = Path.Combine(dir, "Pylon.Desktop.exe");
        candidates.Add(sameDir);

        // Dev repo layout: src/Pylon.Cli/bin/{Debug|Release}/net10.0/pylon.exe -> src/Pylon/bin/{Debug|Release}/net10.0-windows/Pylon.exe
        // Checked before global Velopack install so local dev CLI launches the local dev desktop app.
        foreach (var cfg in new[] { "Debug", "Release" })
        {
            candidates.Add(Path.GetFullPath(Path.Combine(dir, "..", "..", "..", "..", "Pylon", "bin", cfg, "net10.0-windows", "Pylon.exe")));
        }

        // Installed Velopack App layout: %LocalAppData%\Pylon\current\Pylon.exe
        var velopackApp = PylonUpdateConfig.FindInstalledAppExecutable();
        if (!string.IsNullOrWhiteSpace(velopackApp))
        {
            candidates.Add(velopackApp);
        }
    }

    foreach (var cfg in new[] { "Debug", "Release" })
    {
        candidates.Add(Path.GetFullPath(Path.Combine(Environment.CurrentDirectory, "src", "Pylon", "bin", cfg, "net10.0-windows", "Pylon.exe")));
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

// pylon doctor [--report <file>] [--clean [--yes]]: exit code 0 = fine, 1 = warnings, 2 = problems.
// The installer runs it after setup and opens the report when the code is not 0.
static async Task<int> RunDoctorAsync(string[] subArgs)
{
    var findings = PylonDoctor.Check(await PylonDoctor.GatherAsync()).ToList();
    var clean = subArgs.Any(a => string.Equals(a, "--clean", StringComparison.OrdinalIgnoreCase));
    var cleanable = FindCleanable();
    if (cleanable.Count > 0 && !clean)
    {
        findings.Add(new(DoctorLevel.Ok, "정리할 파일",
            $"{cleanable.Count}개, {FormatSize(cleanable.Sum(c => c.Bytes))} (옛 백업·오래된 기록·주인 없는 스냅샷)",
            "pylon doctor --clean"));
    }

    var marks = new Dictionary<DoctorLevel, string>
    {
        [DoctorLevel.Ok] = "[정상]",
        [DoctorLevel.Warn] = "[주의]",
        [DoctorLevel.Error] = "[문제]"
    };

    var text = new StringBuilder();
    text.AppendLine($"Pylon 점검 · {Environment.ProcessPath}");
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

    if (clean)
    {
        RunClean(cleanable, subArgs.Any(a => string.Equals(a, "--yes", StringComparison.OrdinalIgnoreCase)));
    }

    return PylonDoctor.ExitCode(findings);
}

static IReadOnlyList<CleanupItem> FindCleanable()
{
    IReadOnlySet<string>? owners = null;
    try
    {
        if (new JsonAppStateStore().Load() is { } state)
        {
            owners = PylonCleaner.OwnerIds(state);
        }
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
    {
        // State unreadable: contexts can't be matched to an owner, so they are left alone.
    }

    return PylonCleaner.Find(PylonPaths.UserRootDirectory, owners, DateTime.UtcNow);
}

static string FormatSize(long bytes) => bytes >= 1024 * 1024 ? $"{bytes / 1024.0 / 1024.0:0.#} MB" : $"{Math.Max(1, bytes / 1024)} KB";

// Lists what would go and asks first; --yes skips the question (no console to answer = no).
static void RunClean(IReadOnlyList<CleanupItem> items, bool assumeYes)
{
    if (items.Count == 0)
    {
        Console.WriteLine("정리할 파일이 없습니다.");
        return;
    }

    foreach (var group in items.GroupBy(i => i.Reason))
    {
        Console.WriteLine($"- {group.Key}: {group.Count()}개, {FormatSize(group.Sum(i => i.Bytes))}");
    }

    if (!assumeYes)
    {
        if (Console.IsInputRedirected)
        {
            Console.WriteLine("입력을 받을 수 없어 지우지 않았습니다. --yes 를 붙이면 묻지 않고 지웁니다.");
            return;
        }

        Console.Write($"위 {items.Count}개 파일을 지울까요? (y/N) ");
        if (!string.Equals(Console.ReadLine()?.Trim(), "y", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine("지우지 않았습니다.");
            return;
        }
    }

    var failed = PylonCleaner.Delete(items);
    Console.WriteLine($"{items.Count - failed.Count}개를 지웠습니다.");
    foreach (var path in failed)
    {
        Console.WriteLine($"지우지 못함 (사용 중이거나 권한 없음): {path}");
    }
}

static int PrintSkillResults(IReadOnlyList<PylonSkillResult> results)
{
    var exitCode = 0;
    foreach (var r in results)
    {
        var mark = r.Succeeded ? "[OK]" : "[ERR]";
        Console.WriteLine($"{mark} skill:{r.Agent,-8} {r.Message}");
        if (r.Outcome is PylonSkillOutcome.Installed or PylonSkillOutcome.Updated or PylonSkillOutcome.Removed)
        {
            Console.WriteLine($"             {r.SkillFilePath}");
        }

        if (!r.Succeeded)
        {
            exitCode = 1;
        }
    }

    return exitCode;
}

static void PrintSkillStatus(PylonSkillInstallerService skills)
{
    Console.WriteLine($"Skill '{PylonSkillContent.SkillName}' (pylon agent list/read/send):");
    foreach (var item in skills.GetStatus())
    {
        var state = !item.AgentPresent ? "NO AGENT" : item.IsInstalled ? (item.IsCurrent ? "INSTALLED" : "OUTDATED") : "NOT INSTALLED";
        Console.WriteLine($"  {item.Agent,-8} [{state,-13}] {item.SkillFilePath}");
    }
}

static int HandleSkillCommand(string[] subArgs, PylonSkillInstallerService skills)
{
    var sub = subArgs.Length == 0 ? "status" : subArgs[0].Trim().ToLowerInvariant();
    switch (sub)
    {
        case "install":
            return PrintSkillResults(skills.Install());
        case "uninstall":
            return PrintSkillResults(skills.Uninstall());
        case "status":
            PrintSkillStatus(skills);
            return 0;
        default:
            Console.Error.WriteLine("Usage: pylon skill [install|uninstall|status]");
            return 1;
    }
}

static bool TakeFlag(List<string> list, string flag)
{
    var i = list.FindIndex(a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase));
    if (i < 0)
    {
        return false;
    }

    list.RemoveAt(i);
    return true;
}

static string? TakeOption(List<string> list, string option)
{
    var i = list.FindIndex(a => string.Equals(a, option, StringComparison.OrdinalIgnoreCase));
    if (i < 0 || i + 1 >= list.Count)
    {
        return null;
    }

    var value = list[i + 1];
    list.RemoveRange(i, 2);
    return value;
}

static async Task<int> HandleCardCommandAsync(string[] subArgs)
{
    const string usage = "Usage: pylon card open (--dir left|right|up|down | --branch <name>) [--agent claude|codex | --shell] [--handoff <file>] [--json]";
    if (subArgs.Length == 0 || !string.Equals(subArgs[0], "open", StringComparison.OrdinalIgnoreCase))
    {
        Console.Error.WriteLine(usage);
        return 1;
    }

    var rest = subArgs.Skip(1).ToList();
    var dir = TakeOption(rest, "--dir");
    var branch = TakeOption(rest, "--branch");
    var agent = TakeOption(rest, "--agent") ?? Environment.GetEnvironmentVariable("PYLON_AGENT");
    var handoff = TakeOption(rest, "--handoff");
    var json = TakeFlag(rest, "--json");
    if (TakeFlag(rest, "--shell"))
    {
        agent = "shell";
    }

    if (rest.Count > 0 || (dir is null) == (branch is null))
    {
        Console.Error.WriteLine(usage);
        Console.Error.WriteLine("Give exactly one of --dir (a card beside this one, reused if one is already there) or --branch (a new worktree with its own agent).");
        return 1;
    }

    if (handoff is not null)
    {
        handoff = Path.GetFullPath(handoff);
    }

    var request = new AgentHookEventRequest(
        AgentReviewRules.OpenCardEvent,
        AgentType: agent,
        BranchName: branch,
        Direction: dir,
        OriginKey: Environment.GetEnvironmentVariable("PYLON_TERMINAL_KEY"),
        HandoffFile: handoff);
    var trace = new List<string>();
    var response = await AgentReviewNotifier.SendRequestToFrontendsAsync(request, trace: trace);
    if (response is null)
    {
        const string notRunning = "No Pylon screen is running (open the Pylon app or the TUI first).";
        Console.Error.WriteLine(json
            ? System.Text.Json.JsonSerializer.Serialize(new { ok = false, message = notRunning })
            : notRunning);
        return 1;
    }

    if (!response.Matched && string.Equals(response.Message, AgentReviewRules.OriginNotHereMessage, StringComparison.Ordinal))
    {
        // Every running screen answered "not mine": this terminal is not one of their cards.
        response = response with
        {
            Message = "열린 Pylon 카드 안의 터미널에서 실행해야 합니다 (PYLON_TERMINAL_KEY가 어느 화면의 카드와도 맞지 않습니다)."
        };
    }

    if (json)
    {
        var payload = System.Text.Json.JsonSerializer.Serialize(
            new { ok = response.Matched, message = response.Message, key = response.SessionKey, worktreeId = response.WorktreeId, asked = trace });
        (response.Matched ? Console.Out : Console.Error).WriteLine(payload);
        return response.Matched ? 0 : 1;
    }

    if (!response.Matched)
    {
        Console.Error.WriteLine(response.Message);
        foreach (var line in trace)
        {
            Console.Error.WriteLine($"  asked {line}");
        }

        return 1;
    }

    Console.WriteLine(response.Message);
    if (!string.IsNullOrWhiteSpace(response.SessionKey))
    {
        Console.WriteLine($"key: {response.SessionKey}");
    }

    return 0;
}

static async Task<int> HandleAgentCommandAsync(string[] subArgs)
{
    var sub = subArgs.Length == 0 ? "list" : subArgs[0].Trim().ToLowerInvariant();
    var rest = subArgs.Skip(1).ToList();
    var selfKey = Environment.GetEnvironmentVariable("PYLON_TERMINAL_KEY");

    if (sub is not ("list" or "read" or "send" or "run" or "wait"))
    {
        Console.Error.WriteLine("Usage: pylon agent list [--json] | read <target> [--lines N] [--raw] | send <target> <text...|-> [--no-enter] [--force] | run <target> <command...> | wait <target> [--quiet SEC | --match TEXT] [--timeout SEC]");
        return 1;
    }

    if (await PylonTerminalDaemonClient.PingAsync() is null)
    {
        Console.Error.WriteLine("Pylon PTY daemon is not running (open Pylon first).");
        return 1;
    }

    var sessions = await PylonTerminalDaemonClient.ListSessionsAsync();

    if (sub == "list")
    {
        if (TakeFlag(rest, "--json"))
        {
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(sessions, PylonTerminalDaemonProtocol.JsonOptions));
            return 0;
        }

        if (sessions.Count == 0)
        {
            Console.WriteLine("No active Pylon terminal sessions.");
            return 0;
        }

        foreach (var s in sessions)
        {
            var me = string.Equals(s.SessionKey, selfKey, StringComparison.OrdinalIgnoreCase) ? "*" : " ";
            Console.WriteLine($"{me} {s.SessionKey}\tagent={s.ActiveAgent ?? "-"}\trunning={s.IsRunning}\t{s.WorkingDirectory}");
        }

        return 0;
    }

    var raw = TakeFlag(rest, "--raw");
    var noEnter = TakeFlag(rest, "--no-enter");
    var force = TakeFlag(rest, "--force");
    var linesText = TakeOption(rest, "--lines");
    var quietText = TakeOption(rest, "--quiet");
    var timeoutText = TakeOption(rest, "--timeout");
    var matchText = TakeOption(rest, "--match");
    var lines = PylonTerminalDaemonProtocol.DefaultReadMaxLines;
    if (linesText is not null && (!int.TryParse(linesText, out lines) || lines < 1))
    {
        Console.Error.WriteLine($"Invalid --lines value '{linesText}'.");
        return 1;
    }

    if (rest.Count == 0)
    {
        Console.Error.WriteLine($"Missing <target>. Run 'pylon agent list'.");
        return 1;
    }

    var resolution = DaemonSessionResolver.Resolve(sessions, rest[0]);
    if (resolution.Session is null)
    {
        if (resolution.IsAmbiguous)
        {
            Console.Error.WriteLine($"'{rest[0]}' matches {resolution.Candidates.Count} terminals; use a full session key:");
            foreach (var c in resolution.Candidates)
            {
                Console.Error.WriteLine($"  {c.SessionKey}\tagent={c.ActiveAgent ?? "-"}\t{c.WorkingDirectory}");
            }

            return 2;
        }

        Console.Error.WriteLine($"No Pylon terminal matches '{rest[0]}'. Run 'pylon agent list'.");
        return 1;
    }

    var target = resolution.Session;

    if (sub == "read")
    {
        var read = await PylonTerminalDaemonClient.ReadSessionAsync(target.SessionKey, raw, lines);
        if (!read.Ok)
        {
            Console.Error.WriteLine(read.Error);
            return 1;
        }

        Console.WriteLine(read.Text);
        return 0;
    }

    if (sub == "wait")
    {
        if (!int.TryParse(quietText ?? "5", out var quietSec) || quietSec < 1 ||
            !int.TryParse(timeoutText ?? "300", out var timeoutSec) || timeoutSec < 1)
        {
            Console.Error.WriteLine("--quiet and --timeout must be whole seconds of 1 or more.");
            return 1;
        }

        if (string.Equals(target.SessionKey, selfKey, StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("That is this terminal; waiting on yourself would never end.");
            return 1;
        }

        var deadline = DateTime.UtcNow.AddSeconds(timeoutSec);
        while (true)
        {
            var probe = await PylonTerminalDaemonClient.ReadSessionAsync(
                target.SessionKey, maxLines: matchText is null ? 1 : PylonTerminalDaemonProtocol.DefaultReadMaxLines);
            if (!probe.Ok)
            {
                // The daemon drops a session the moment its shell exits, so "not found" after we resolved it
                // means it ended while we were waiting.
                if (probe.Error == "Session not found.")
                {
                    Console.WriteLine("exited");
                    return 3;
                }

                Console.Error.WriteLine(probe.Error);
                return 1;
            }

            // The screen is checked before the exit: a command that printed its result and then closed still matches.
            if (matchText is not null && probe.Text.Contains(matchText, StringComparison.Ordinal))
            {
                Console.WriteLine($"matched '{matchText}'");
                return 0;
            }

            if (!probe.IsRunning)
            {
                Console.WriteLine("exited");
                return 3;
            }

            if (matchText is null && probe.IdleMs >= quietSec * 1000L)
            {
                Console.WriteLine($"quiet for {probe.IdleMs / 1000}s");
                return 0;
            }

            if (DateTime.UtcNow >= deadline)
            {
                Console.Error.WriteLine(matchText is null
                    ? $"timeout after {timeoutSec}s (terminal still producing output)"
                    : $"timeout after {timeoutSec}s ('{matchText}' did not appear)");
                return 4;
            }

            await Task.Delay(500);
        }
    }

    // send
    if (string.Equals(target.SessionKey, selfKey, StringComparison.OrdinalIgnoreCase))
    {
        Console.Error.WriteLine("That is this terminal; refusing to send to yourself.");
        return 1;
    }

    if (sub == "run" && target.ActiveAgent is not null)
    {
        Console.Error.WriteLine($"An agent ({target.ActiveAgent}) is running in that terminal; 'run' is for plain shells. Use 'send' to talk to an agent.");
        return 1;
    }

    if (sub == "send" && target.ActiveAgent is null && !force)
    {
        Console.Error.WriteLine("No agent is detected in that terminal, so the text would run as a shell command. Use --force if that is intended.");
        return 1;
    }

    var text = string.Join(' ', rest.Skip(1));
    if (text == "-")
    {
        text = (await Console.In.ReadToEndAsync()).TrimEnd('\r', '\n');
    }

    if (string.IsNullOrWhiteSpace(text))
    {
        Console.Error.WriteLine("Nothing to send.");
        return 1;
    }

    var sent = await PylonTerminalDaemonClient.SendToSessionAsync(
        target.SessionKey, text, submit: !noEnter, paste: text.Contains('\n') ? true : null);
    if (!sent.Ok)
    {
        Console.Error.WriteLine(sent.Error);
        return 1;
    }

    Console.WriteLine(sub == "run" ? $"Ran in {target.SessionKey}." : $"Sent to {target.SessionKey}.");
    return 0;
}

static void PrintUsage()
{
    Console.WriteLine("Pylon CLI — Terminal Workspace, Agent Hook & PTY Daemon Manager");
    Console.WriteLine();
    Console.WriteLine("Usage:");
    Console.WriteLine("  pylon                                      Launch terminal workspace TUI (left sidebar + live terminal)");
    Console.WriteLine("  pylon --ui | --app                         Launch Pylon desktop UI (detached, returns prompt immediately)");
    Console.WriteLine("  pylon --install <claude|codex|agy|all>     Install Pylon lifecycle hooks");
    Console.WriteLine("  pylon --uninstall <claude|codex|agy|all>   Remove Pylon lifecycle hooks");
    Console.WriteLine("  pylon --status                             Show Pylon paths, daemon, hook and skill status");
    Console.WriteLine("  pylon update [--check] [--yes] [--prerelease]  Check and apply Pylon CLI updates");
    Console.WriteLine("  pylon --version                            Show Pylon CLI version");
    Console.WriteLine("  pylon skill [install|uninstall|status]     Install the pylon-agents skill into every installed agent");
    Console.WriteLine("  pylon agent list [--json]                  List running Pylon terminals");
    Console.WriteLine("  pylon agent read <target> [--lines N]      Read another terminal's recent output");
    Console.WriteLine("  pylon agent send <target> <text|-> [--no-enter] [--force]  Type into another agent's terminal");
    Console.WriteLine("  pylon agent run <target> <command...>      Run a command in a plain shell terminal (refuses where an agent runs)");
    Console.WriteLine("  pylon agent wait <target> [--quiet SEC | --match TEXT] [--timeout SEC]  Wait until the terminal goes quiet, or TEXT shows on its screen");
    Console.WriteLine("  pylon card open --dir left|right|up|down [--agent A | --shell] [--handoff F] [--json]  Open a card beside this one (reuses one already there)");
    Console.WriteLine("  pylon card open --branch <name> [--agent A] [--handoff F]          Make a new worktree and start the agent there");
    Console.WriteLine("  pylon doctor [--report <file>]             Check state file, running Pylon builds, hooks, PATH");
    Console.WriteLine("  pylon doctor --clean [--yes]               Also delete old backups, stale logs and orphaned context snapshots");
    Console.WriteLine("  pylon --daemon [start|status|list|stop]    Manage persistent ConPTY terminal daemon");
    Console.WriteLine("  pylon --daemon attach [index|query]        Mirror a running Pylon terminal session");
    Console.WriteLine("  pylon --help                               Show this help message");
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

static async Task<int> HandleUpdateCommandAsync(string[] subArgs)
{
    var checkOnly = subArgs.Any(a => string.Equals(a, "--check", StringComparison.OrdinalIgnoreCase));
    var autoYes = subArgs.Any(a =>
        string.Equals(a, "--yes", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(a, "-y", StringComparison.OrdinalIgnoreCase));
    bool? prerelease = subArgs.Any(a => string.Equals(a, "--prerelease", StringComparison.OrdinalIgnoreCase))
        ? true
        : null;

    var updateService = new PylonUpdateService(PylonUpdateChannels.Cli);
    Console.WriteLine($"Pylon CLI v{updateService.CurrentVersion} (channel: {updateService.Channel})");

    var result = await updateService.CheckForUpdatesAsync(prerelease);
    if (!result.IsSupported)
    {
        Console.Error.WriteLine($"[INFO] {result.ErrorMessage}");
        return 1;
    }

    if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
    {
        Console.Error.WriteLine($"[ERR] 업데이트 확인 실패: {result.ErrorMessage}");
        return 1;
    }

    if (!result.IsUpdateAvailable || string.IsNullOrWhiteSpace(result.TargetVersion))
    {
        Console.WriteLine("이미 최신 버전입니다.");
        return 0;
    }

    Console.WriteLine($"새 버전 발견: v{result.CurrentVersion} -> v{result.TargetVersion}");
    if (checkOnly)
    {
        return 0;
    }

    if (!autoYes)
    {
        Console.Write("업데이트를 다운로드하고 적용할까요? (실행 중인 터미널 데몬이 종료됩니다) [y/N]: ");
        var answer = Console.ReadLine()?.Trim();
        if (!string.Equals(answer, "y", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine("업데이트를 취소했습니다.");
            return 0;
        }
    }

    var lastPercent = -1;
    await updateService.DownloadUpdatesAsync(result, percent =>
    {
        if (percent != lastPercent && (percent == 100 || percent - lastPercent >= 10))
        {
            lastPercent = percent;
            Console.Write($"\r다운로드 중... {percent}%   ");
        }
    });
    Console.WriteLine("\r다운로드 완료 (100%).          ");

    Console.WriteLine("~/.pylon/state.json 백업 및 데몬 종료 중...");
    await updateService.PrepareForApplyAsync(result.TargetVersion);

    Console.WriteLine($"v{result.TargetVersion} 업데이트를 적용합니다...");
    updateService.ApplyUpdatesAndExit(result);
    return 0;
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
