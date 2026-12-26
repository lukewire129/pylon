using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Pylon.Cli;
using Pylon.Core.Automation;
using Pylon.Core.Domain;
using Pylon.Core.Scratch;
using Pylon.Core.Services;
using Velopack;

var velopackBuilder = VelopackApp.Build();
if (OperatingSystem.IsWindows())
{
    velopackBuilder
        .OnAfterInstallFastCallback(_ => PylonPathEnvironmentHelper.AddCurrentAppDirectoryToUserPath())
        .OnAfterUpdateFastCallback(_ =>
        {
            PylonPathEnvironmentHelper.AddCurrentAppDirectoryToUserPath();
            try
            {
                new PylonPluginInstallerService().EnsureInstalledHooksUpToDate();
            }
            catch
            {
                // Best-effort hook refresh on update.
            }
        })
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
            PylonPluginInstallerService.UninstallHooksIfNoSiblingInstalled(PylonUpdateChannels.CliPackId);
        });
}

velopackBuilder.Run();

if (OperatingSystem.IsWindows())
{
    PylonPathEnvironmentHelper.EnsureInstalledCliOnUserPath();
}

var installer = new PylonPluginInstallerService();

var command = args.Length == 0 ? string.Empty : args[0].Trim().ToLowerInvariant().TrimStart('-');

if (args.Length == 0)
{
    return await RunTuiWithGuardAsync(args);
}

switch (command)
{
    case "h":
    case "help":
        PrintUsage();
        return 0;

    case "tui":
        return await RunTuiWithGuardAsync(args.Skip(1).ToArray());

    case "allow-nested":
        return await RunTuiWithGuardAsync(args);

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

        return 0;
    }

    case "agent":
        return await HandleAgentCommandAsync(args.Skip(1).ToArray());

    case "card":
        return await HandleCardCommandAsync(args.Skip(1).ToArray());

    case "daemon":
        return await HandleDaemonCommandAsync(args.Skip(1).ToArray());

    case "automation":
        return await HandleAutomationCommandAsync(args.Skip(1).ToArray());

    case "scratch":
        return await HandleScratchCommandAsync(args.Skip(1).ToArray());

    case "delegation":
        return await DelegationCliHandler.ExecuteAsync(args.Skip(1).ToArray());

    case "doctor":
        return await RunDoctorAsync(args.Skip(1).ToArray());

    case "update":
        return await HandleUpdateCommandAsync(args.Skip(1).ToArray());

    case "v":
    case "version":
        Console.WriteLine($"v{PylonUpdateConfig.GetAssemblyVersionString()}");
        return 0;

    default:
        Console.Error.WriteLine($"Unknown command: '{args[0]}'");
        PrintUsage();
        return 1;
}

static async Task<int> HandleAutomationCommandAsync(string[] subArgs)
{
    var sub = subArgs.Length == 0 ? "status" : subArgs[0].Trim().ToLowerInvariant();
    var rest = subArgs.Skip(1).ToList();
    var runtime = new AutomationRuntimeStore();
    var approvals = new AutomationApprovalQueue();

    static BotAutomationService CreateAutomationService()
    {
        var stateStore = new JsonAppStateStore();
        var serviceState = new WorkspaceStateService(new GitService(), appStateStore: stateStore);
        var service = new BotAutomationService(serviceState);
        DailyMemoryCleanup.UseStoreFile(service.DailyMemoryCleanup.Store.FilePath);
        return service;
    }

    switch (sub)
    {
        case "status":
        {
            var snapshot = await PylonTerminalDaemonClient.GetAutomationStatusAsync() ?? runtime.Read();
            var ping = await PylonTerminalDaemonClient.PingAsync();
            Console.WriteLine(ping is null ? "Background core : STOPPED" : $"Background core : RUNNING (pid {ping.Pid})");
            Console.WriteLine($"Running         : {snapshot.RunningCount}");
            Console.WriteLine($"Pending approve : {snapshot.PendingApprovalCount}");
            Console.WriteLine($"Today usage     : {snapshot.DailyRunsUsed}/{snapshot.DailyRunCap} runs, {snapshot.DailyTokensUsed}/{snapshot.DailyTokenCap} tokens");
            foreach (var badge in AutomationAmbientStatus.Badges(snapshot))
            {
                Console.WriteLine($"  {badge.Text}");
            }

            return ping is null ? 1 : 0;
        }

        case "list":
        {
            var json = TakeFlag(rest, "--json");
            var service = CreateAutomationService();
            var scratchRoot = ScratchFolder.ResolveRoot(new JsonAppStateStore().Load()?.Ui?.ScratchRootPath);
            service.MigrateLegacyBotAutomations(ScratchFolder.Scan(scratchRoot));
            var items = service.ListAll();

            if (json)
            {
                var payload = items.Select(i => new
                {
                    name = i.Definition.Name,
                    valid = i.Definition.IsValid,
                    approved = i.IsApproved,
                    running = i.IsRunning,
                    schedule = i.Definition.Schedule.ToText(),
                    agent = i.Definition.ResolveAgent(),
                    place = i.Definition.PlaceText,
                    workspace = i.Definition.Workspace,
                    botFolder = i.Definition.BotFolder,
                    lastResult = i.LastResult,
                    nextRunAt = i.NextRunAt
                });
                Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(payload, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
                return 0;
            }

            if (items.Count == 0)
            {
                Console.WriteLine("No automations.");
                return 0;
            }

            foreach (var item in items)
            {
                var on = !item.Definition.IsValid ? "err" : item.IsApproved ? "on" : "off";
                Console.WriteLine($"{item.Definition.Name}\t{on}\t{item.Definition.Schedule.Describe()}\t{item.Definition.ResolveAgent()}\t{item.Definition.PlaceText}\t{item.LastResult ?? "-"}");
            }

            return 0;
        }

        case "logs":
        {
            if (rest.Count < 1)
            {
                Console.Error.WriteLine("Usage: pylon automation logs <name>");
                return 1;
            }

            var name = rest.Count >= 2 ? rest[1] : rest[0];
            var service = CreateAutomationService();
            var entries = service.ReadHistory(name).Take(20).ToList();
            if (entries.Count == 0)
            {
                Console.WriteLine($"No logs for '{name}'.");
                return 0;
            }

            foreach (var entry in entries)
            {
                Console.WriteLine($"{entry.LocalTimeText}\t{entry.OutcomeBadgeText}\t{entry.ResultText}");
            }

            return 0;
        }

        case "run":
        {
            if (rest.Count < 1)
            {
                Console.Error.WriteLine("Usage: pylon automation run <name>");
                return 1;
            }

            var name = string.Join(' ', rest).Trim();
            var result = await PylonTerminalDaemonClient.RunAutomationNowAsync(name);
            if (result is null)
            {
                var service = CreateAutomationService();
                result = await service.RunNowAsync(name);
            }

            if (result is null)
            {
                Console.Error.WriteLine($"Automation not found or invalid: '{name}'");
                return 1;
            }

            Console.WriteLine(result.ResultText);
            if (!string.IsNullOrWhiteSpace(result.Output))
            {
                Console.WriteLine(result.Output);
            }

            return result.Succeeded || result.InTerminal ? 0 : 1;
        }

        case "migrate":
        {
            var service = CreateAutomationService();
            var scratchRoot = ScratchFolder.ResolveRoot(new JsonAppStateStore().Load()?.Ui?.ScratchRootPath);
            var migrated = service.MigrateLegacyBotAutomations(ScratchFolder.Scan(scratchRoot));
            if (migrated.MigratedCount == 0 && migrated.Errors.Count == 0)
            {
                Console.WriteLine("No legacy bot automations to migrate.");
                return 0;
            }

            foreach (var item in migrated.Items)
            {
                var status = item.PreservedApproval ? "approved preserved" : "unapproved";
                Console.WriteLine($"[MIGRATED] {item.SourceBotName}/{item.OldName} -> {item.NewName} ({status})");
            }

            foreach (var err in migrated.Errors)
            {
                Console.Error.WriteLine($"[ERR] {err}");
            }

            return migrated.Errors.Count == 0 ? 0 : 1;
        }

        case "approvals":
        {
            var pending = approvals.List();
            if (pending.Count == 0)
            {
                Console.WriteLine("No pending automation approvals.");
                return 0;
            }

            foreach (var item in pending)
            {
                Console.WriteLine($"{item.Key}");
                Console.WriteLine(item.Message);
                Console.WriteLine();
            }

            return 0;
        }

        case "approve":
        case "decline":
        {
            if (rest.Count < 1)
            {
                Console.Error.WriteLine($"Usage: pylon automation {sub} <key-or-name>");
                return 1;
            }

            var targetKeyOrName = string.Join(' ', rest).Trim();
            var accepted = sub == "approve";
            if (await PylonTerminalDaemonClient.ResolveAutomationApprovalAsync(targetKeyOrName, accepted))
            {
                Console.WriteLine(accepted ? "Approved." : "Declined.");
                return 0;
            }

            var service = CreateAutomationService();
            if (!service.ResolveApproval(targetKeyOrName, accepted))
            {
                Console.Error.WriteLine("Approval request was not found or the automation file changed.");
                return 1;
            }

            Console.WriteLine(accepted ? "Approved." : "Declined.");
            return 0;
        }

        default:
            Console.Error.WriteLine("Usage: pylon automation [status|list|logs|run|approvals|approve|decline|migrate]");
            return 1;
    }
}

static void PrintScratchUsage()
{
    Console.WriteLine("Manage Pylon scratch pads and pinned assistant bots");
    Console.WriteLine();
    Console.WriteLine("Usage: pylon scratch <COMMAND>");
    Console.WriteLine();
    Console.WriteLine("Commands:");
    Console.WriteLine("  list [--pinned] [--json]                                         List scratch pads and pinned assistant bots");
    Console.WriteLine("  new [name] [--pin] [--agent claude|agy|grok] [--soul <file>] [--json]");
    Console.WriteLine("                                                                   Create a scratch pad (giving a name pins it as a bot)");
    Console.WriteLine("  pin <target> <name> [--json]                                     Pin a scratch pad as an assistant bot");
    Console.WriteLine("  unpin <target> [--json]                                          Unpin an assistant bot back to a throwaway pad");
    Console.WriteLine("  remove <target> [--force] [--yes] [--json]                       Remove a scratch pad folder (--force required if pinned)");
}

static async Task<int> HandleScratchCommandAsync(string[] subArgs)
{
    if (subArgs.Length == 0 || subArgs[0].Trim().ToLowerInvariant() is "-h" or "--help" or "help")
    {
        PrintScratchUsage();
        return 0;
    }

    var sub = subArgs[0].Trim().ToLowerInvariant();
    var rest = subArgs.Skip(1).ToList();
    if (TakeFlag(rest, "--help") || TakeFlag(rest, "-h"))
    {
        PrintScratchUsage();
        return 0;
    }

    var stateStore = new JsonAppStateStore();
    var persisted = stateStore.Load();
    var scratchRoot = ScratchFolder.ResolveRoot(persisted?.Ui?.ScratchRootPath);
    var workspaces = (persisted?.Projects ?? [])
        .Where(p => p.IsRealPath && !string.Equals(p.GroupId, DefaultProjectGroupIds.Scratch, StringComparison.OrdinalIgnoreCase))
        .Select(p => new ScratchWorkspaceEntry(p.Name, p.RootPath))
        .ToList();

    async Task SyncStateAfterMutationAsync()
    {
        var response = await AgentReviewNotifier.SendRequestToFrontendsAsync(
            new AgentHookEventRequest(AgentReviewRules.RefreshScratchEvent),
            includeApp: true);
        if (response is { Matched: true })
        {
            return;
        }

        try
        {
            var state = new WorkspaceStateService(new GitService(), appStateStore: stateStore);
            await ScratchWorkspace.SyncAsync(state, scratchRoot);
        }
        catch
        {
            // Disk (.memory/bot.json) is the source of truth; state.json sync is best-effort.
        }
    }

    switch (sub)
    {
        case "list":
        {
            var pinnedOnly = TakeFlag(rest, "--pinned");
            var json = TakeFlag(rest, "--json");
            if (rest.Count > 0)
            {
                Console.Error.WriteLine("Usage: pylon scratch list [--pinned] [--json]");
                return 1;
            }

            var items = ScratchManager.List(scratchRoot, pinnedOnly);
            if (json)
            {
                Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(items, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
                return 0;
            }

            if (items.Count == 0)
            {
                Console.WriteLine(pinnedOnly ? "No pinned assistant bots." : "No scratch pads.");
                return 0;
            }

            foreach (var item in items)
            {
                var kind = item.Pinned ? "BOT " : "TEMP";
                Console.WriteLine($"{kind}\t{item.Name}\t{item.Agent}\t{item.FolderName}\t{item.Path}");
            }

            return 0;
        }

        case "new":
        {
            var pinFlag = TakeFlag(rest, "--pin");
            var agentRaw = TakeOption(rest, "--agent");
            var soulFile = TakeOption(rest, "--soul");
            var nameOpt = TakeOption(rest, "--name");
            var json = TakeFlag(rest, "--json");

            string? agent = null;
            if (agentRaw is not null)
            {
                agent = ScratchManager.NormalizeAgent(agentRaw);
                if (agent is null)
                {
                    Console.Error.WriteLine($"Unsupported scratch agent '{agentRaw}'. Supported: claude, agy, grok.");
                    return 1;
                }
            }
            else
            {
                agent = ScratchManager.NormalizeAgent(persisted?.Ui?.DefaultAgent) ?? "claude";
            }

            var pinName = nameOpt ?? (rest.Count > 0 ? string.Join(' ', rest).Trim() : null);
            if (pinFlag && string.IsNullOrWhiteSpace(pinName))
            {
                Console.Error.WriteLine("Usage: pylon scratch new <name> [--agent claude|agy|grok] [--soul <file>] [--json]");
                Console.Error.WriteLine("--pin requires a bot name.");
                return 1;
            }

            string? soulContent = null;
            if (!string.IsNullOrWhiteSpace(soulFile))
            {
                var fullSoul = Path.GetFullPath(soulFile);
                if (!File.Exists(fullSoul))
                {
                    Console.Error.WriteLine($"SOUL file not found: {fullSoul}");
                    return 1;
                }

                soulContent = File.ReadAllText(fullSoul);
            }

            var created = ScratchManager.Create(scratchRoot, pinName, agent, soulContent, workspaces);
            await SyncStateAfterMutationAsync();

            if (json)
            {
                Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(created, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            }
            else
            {
                var label = created.Pinned ? $"Created assistant bot '{created.Name}'" : $"Created scratch pad '{created.Name}'";
                Console.WriteLine($"{label} ({created.Agent})");
                Console.WriteLine(created.Path);
            }

            return 0;
        }

        case "pin":
        {
            var json = TakeFlag(rest, "--json");
            if (rest.Count < 2)
            {
                Console.Error.WriteLine("Usage: pylon scratch pin <target> <name> [--json]");
                return 1;
            }

            var target = rest[0];
            var newName = string.Join(' ', rest.Skip(1)).Trim();
            if (string.IsNullOrWhiteSpace(newName))
            {
                Console.Error.WriteLine("Bot name cannot be empty.");
                return 1;
            }

            var resolved = ScratchManager.Resolve(scratchRoot, target);
            if (!resolved.Succeeded || resolved.Match is null)
            {
                Console.Error.WriteLine(resolved.Error);
                return 1;
            }

            var updated = ScratchManager.Pin(scratchRoot, resolved.Match.Path, newName, workspaces);
            await SyncStateAfterMutationAsync();

            if (json)
            {
                Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(updated, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            }
            else
            {
                Console.WriteLine($"Pinned '{updated.Name}' ({updated.Path})");
            }

            return 0;
        }

        case "unpin":
        {
            var json = TakeFlag(rest, "--json");
            if (rest.Count < 1)
            {
                Console.Error.WriteLine("Usage: pylon scratch unpin <target> [--json]");
                return 1;
            }

            var target = string.Join(' ', rest).Trim();
            var resolved = ScratchManager.Resolve(scratchRoot, target);
            if (!resolved.Succeeded || resolved.Match is null)
            {
                Console.Error.WriteLine(resolved.Error);
                return 1;
            }

            var updated = ScratchManager.Unpin(scratchRoot, resolved.Match.Path, workspaces);
            await SyncStateAfterMutationAsync();

            if (json)
            {
                Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(updated, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            }
            else
            {
                Console.WriteLine($"Unpinned '{resolved.Match.Name}' -> {updated.FolderName}");
            }

            return 0;
        }

        case "remove":
        case "rm":
        {
            var force = TakeFlag(rest, "--force");
            var assumeYes = TakeFlag(rest, "--yes") || TakeFlag(rest, "-y");
            var json = TakeFlag(rest, "--json");
            if (rest.Count < 1)
            {
                Console.Error.WriteLine("Usage: pylon scratch remove <target> [--force] [--yes] [--json]");
                return 1;
            }

            var target = string.Join(' ', rest).Trim();
            var resolved = ScratchManager.Resolve(scratchRoot, target);
            if (!resolved.Succeeded || resolved.Match is null)
            {
                Console.Error.WriteLine(resolved.Error);
                foreach (var dup in resolved.AmbiguousMatches)
                {
                    Console.Error.WriteLine($"  - {dup.Name} ({dup.FolderName}) {dup.Path}");
                }

                return 1;
            }

            var item = resolved.Match;
            if (item.Pinned && !force)
            {
                Console.Error.WriteLine($"고정된 비서봇 '{item.Name}'은(는) 먼저 'pylon scratch unpin'하거나 --force 옵션을 지정해야 삭제할 수 있습니다.");
                return 1;
            }

            if (!assumeYes)
            {
                if (Console.IsInputRedirected)
                {
                    Console.Error.WriteLine("비대화형 환경에서는 --yes 옵션이 필요합니다.");
                    return 1;
                }

                Console.Write($"'{item.Name}' 낙서를 폴더째 삭제할까요? ({item.Path}) (y/N) ");
                if (!string.Equals(Console.ReadLine()?.Trim(), "y", StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine("삭제하지 않았습니다.");
                    return 0;
                }
            }

            // Kill any daemon terminal sessions still open inside this folder so directory deletion succeeds cleanly.
            try
            {
                var sessions = await PylonTerminalDaemonClient.ListSessionsAsync(timeoutMs: 600);
                foreach (var session in sessions.Where(s => s.IsRunning && WorkspacePath.IsSameOrUnder(s.WorkingDirectory, item.Path)))
                {
                    await PylonTerminalDaemonClient.KillSessionAsync(session.SessionKey, timeoutMs: 800);
                }
            }
            catch
            {
                // Best-effort daemon session cleanup.
            }

            var (removed, error) = ScratchManager.Remove(scratchRoot, item.Path, force, workspaces);
            if (!removed)
            {
                Console.Error.WriteLine(error ?? "낙서를 삭제하지 못했습니다.");
                return 1;
            }

            await SyncStateAfterMutationAsync();

            if (json)
            {
                Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { removed = true, item.Name, item.FolderName, item.Path },
                    new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            }
            else
            {
                Console.WriteLine($"Removed '{item.Name}' ({item.Path})");
            }

            return 0;
        }

        default:
            Console.Error.WriteLine($"Unknown scratch subcommand: '{subArgs[0]}'");
            PrintScratchUsage();
            return 1;
    }
}

static async Task<int> HandleDaemonCommandAsync(string[] subArgs)
{
    var keepAlive = subArgs.Any(a => string.Equals(a.Trim().TrimStart('-'), "keep-alive", StringComparison.OrdinalIgnoreCase));
    var sub = subArgs.Length == 0 ? "start" : subArgs[0].Trim().ToLowerInvariant().TrimStart('-');
    if (sub is "keep-alive")
    {
        sub = "start";
    }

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

            using var server = new PylonTerminalDaemonServer(keepAlive: keepAlive);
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
                Console.WriteLine($"[{i + 1}] {s.SessionKey}\tname={s.DisplayName ?? "-"}\tclients={s.ClientCount}\trunning={s.IsRunning}\t{s.WorkingDirectory}");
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
                    var resolved = DaemonSessionResolver.Resolve(sessions, query);
                    if (resolved.Session is not null)
                    {
                        targetSession = resolved.Session;
                    }
                    else if (resolved.IsAmbiguous)
                    {
                        targetSession = PromptSelectSession(resolved.Candidates, $"Multiple sessions match '{query}':");
                        if (targetSession is null)
                        {
                            return 0;
                        }
                    }
                    else
                    {
                        Console.Error.WriteLine($"Session not found: '{query}'");
                        PrintIndexedSessions(sessions);
                        return 1;
                    }
                }
            }

            var sessionKey = targetSession.SessionKey;
            if (PylonNestedSessionGuard.IsSelfSessionAttach(sessionKey))
            {
                Console.Error.WriteLine($"Cannot attach to current terminal session '{sessionKey}' recursively.");
                return 1;
            }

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

                        // The mirror does not know whether an agent runs in the session; ESC+CR is the
                        // form agents take as "new line", and a plain shell ignores it instead of running the line.
                        var seq = key.Key == ConsoleKey.Enter && key.Modifiers == ConsoleModifiers.Shift
                            ? Pylon.Core.Terminal.TerminalKeys.EscEnter
                            : MapConsoleKeyToVt(key);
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

static async Task<int> RunTuiWithGuardAsync(string[] tuiArgs)
{
    var check = PylonNestedSessionGuard.CheckTuiLaunch(tuiArgs);
    if (check.IsBlocked)
    {
        Console.Error.WriteLine(check.Message);
        return 1;
    }

    return await PylonTuiApp.RunAsync();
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
            UseShellExecute = false,
            WorkingDirectory = Environment.CurrentDirectory
        };
        PylonNestedSessionGuard.StripPylonSessionMarkers(psi.Environment);
        foreach (var arg in forwardArgs)
        {
            psi.ArgumentList.Add(arg);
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
    if (subArgs.Any(a => string.Equals(a, "--keys", StringComparison.OrdinalIgnoreCase)))
    {
        return RunDoctorKeys();
    }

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

// pylon doctor --keys: shows, for every key pressed, what this terminal handed to Pylon and what Pylon
// would send on to a pane. Terminals differ in which modifiers they pass on (Shift+Enter is the usual one).
static int RunDoctorKeys()
{
    Console.OutputEncoding = Encoding.UTF8;
    if (Console.IsInputRedirected)
    {
        Console.Error.WriteLine("키 점검은 터미널에서 직접 실행해야 합니다 (입력이 파일이나 파이프로 연결되어 있습니다).");
        return 2;
    }

    Console.WriteLine("Pylon 키 점검 · 키를 누르면 이 터미널이 Pylon에 넘긴 값과, Pylon이 패인으로 보낼 값을 보여 줍니다.");
    Console.WriteLine("끝내려면 Esc를 두 번 누르세요.");
    Console.WriteLine();
    Console.WriteLine("  Shift+Enter를 눌렀는데 '누른 키'가 Enter로만 나오면, 이 터미널이 Shift를 넘기지 않는 것입니다.");
    Console.WriteLine("  Shift+Tab은 에이전트 패인으로 ESC [Z (backtab)를 보냅니다. Tab만 나오면 Shift가 빠진 것입니다.");
    Console.WriteLine("  한글은 글자가 완성된 뒤에 한 줄로 나옵니다.");
    Console.WriteLine();
    Console.WriteLine($"  {PadCells("누른 키", 22)}{PadCells("셸로 보냄", 34)}에이전트로 보냄");

    var prevTreatCtrlC = Console.TreatControlCAsInput;
    Console.TreatControlCAsInput = true;
    try
    {
        var lastWasEscape = false;
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            var ctrl = key.Modifiers.HasFlag(ConsoleModifiers.Control);
            var shift = key.Modifiers.HasFlag(ConsoleModifiers.Shift);
            var alt = key.Modifiers.HasFlag(ConsoleModifiers.Alt);
            var plainEscape = key.Key == ConsoleKey.Escape && key.Modifiers == 0;
            if (plainEscape && lastWasEscape)
            {
                return 0;
            }

            lastWasEscape = plainEscape;

            var name = (ctrl ? "Ctrl+" : "") + (alt ? "Alt+" : "") + (shift ? "Shift+" : "") +
                (key.Key == 0 ? $"'{key.KeyChar}'" : key.Key.ToString());
            var toShell = Pylon.Core.Terminal.TerminalKeys.FromKey((ushort)key.Key, key.KeyChar, ctrl, shift, alt, agentActive: false);
            var toAgent = Pylon.Core.Terminal.TerminalKeys.FromKey((ushort)key.Key, key.KeyChar, ctrl, shift, alt, agentActive: true);
            Console.WriteLine($"  {PadCells(name, 22)}{PadCells(Pylon.Core.Terminal.TerminalKeys.Describe(toShell), 34)}{Pylon.Core.Terminal.TerminalKeys.Describe(toAgent)}");
        }
    }
    finally
    {
        Console.TreatControlCAsInput = prevTreatCtrlC;
    }

    // Pads to a screen width: Hangul takes two cells.
    static string PadCells(string text, int width)
    {
        var cells = text.Sum(c => c >= 0x1100 ? 2 : 1);
        return text + new string(' ', Math.Max(1, width - cells));
    }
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

static List<string> TakeOptions(List<string> list, string option)
{
    var values = new List<string>();
    while (true)
    {
        var value = TakeOption(list, option);
        if (value is null)
        {
            return values;
        }

        values.Add(value);
    }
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

static void PrintAgentUsage()
{
    Console.WriteLine("Control and inspect Pylon agent terminals");
    Console.WriteLine();
    Console.WriteLine("Usage: pylon agent <COMMAND>");
    Console.WriteLine();
    Console.WriteLine("Commands:");
    Console.WriteLine("  list [--json]                                                          List running Pylon terminals");
    Console.WriteLine("  read <target> [--lines N] [--raw]                                      Read another terminal's recent output");
    Console.WriteLine("  prompt <target> <text...|-> [--wait] [--until STATUS] [--timeout MS|Ns] [--quiet SEC] [--no-enter] [--force] [--json]");
    Console.WriteLine("                                                                         Submit a prompt to another agent terminal");
    Console.WriteLine("  run <target> <command...>                                              Run a command in a plain shell terminal");
    Console.WriteLine("  wait <target> [--quiet SEC | --match TEXT] [--timeout SEC]             Wait until quiet or TEXT appears");
    Console.WriteLine();
    Console.WriteLine("Target can be a session key, display name (pinned scratch pad / workspace / worktree), or folder path.");
}

static void PrintAgentPromptUsage()
{
    Console.WriteLine("Submit a prompt to an agent terminal");
    Console.WriteLine();
    Console.WriteLine("Usage: pylon agent prompt <target> <text...|-> [OPTIONS]");
    Console.WriteLine();
    Console.WriteLine("Options:");
    Console.WriteLine("  --wait             Wait for the first matching state observed after submission");
    Console.WriteLine("  --until <STATUS>   State to match after --wait; repeat for more than one state");
    Console.WriteLine("                     [possible values: idle, working, blocked, done, unknown]");
    Console.WriteLine("  --timeout <MS|Ns>  Fail after this duration (milliseconds, or Ns for seconds; default: 300000)");
    Console.WriteLine("  --quiet <SEC>      Quiet window in seconds when hook status is unavailable (default: 5)");
    Console.WriteLine("  --no-enter         Type the prompt without pressing Enter (cannot be combined with --wait)");
    Console.WriteLine("  --force            Allow prompting a terminal where no agent is detected");
    Console.WriteLine("  --json             Emit structured JSON output");
    Console.WriteLine();
    Console.WriteLine("If the agent is already blocked, submission is rejected with agent_blocked before any input is sent.");
    Console.WriteLine("When an accepted submission starts from a non-working state, --wait requires observed working/blocked");
    Console.WriteLine("or new terminal output within 5000ms; otherwise it returns agent_prompt_stalled.");
}

static async Task<int> HandleAgentCommandAsync(string[] subArgs)
{
    if (subArgs.Length == 0 || subArgs[0].Trim().ToLowerInvariant() is "-h" or "--help" or "help")
    {
        PrintAgentUsage();
        return 0;
    }

    var sub = subArgs[0].Trim().ToLowerInvariant();
    var rest = subArgs.Skip(1).ToList();
    var selfKey = Environment.GetEnvironmentVariable("PYLON_TERMINAL_KEY");

    if (sub == "prompt" && (TakeFlag(rest, "--help") || TakeFlag(rest, "-h")))
    {
        PrintAgentPromptUsage();
        return 0;
    }

    if (sub is not ("list" or "read" or "prompt" or "run" or "wait"))
    {
        Console.Error.WriteLine("Usage: pylon agent list [--json] | read <target> [--lines N] [--raw] | prompt <target> <text...|-> [--wait] [--until STATUS] [--timeout MS|Ns] [--no-enter] [--force] [--json] | run <target> <command...> | wait <target> [--quiet SEC | --match TEXT] [--timeout SEC]");
        return 1;
    }

    if (await PylonTerminalDaemonClient.PingAsync() is null)
    {
        Console.Error.WriteLine("Pylon PTY daemon is not running (open Pylon first).");
        return 1;
    }

    var sessions = await PylonTerminalDaemonClient.ListSessionsAsync();
    var addresses = DaemonSessionResolver.BuildAddresses(sessions);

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
            var addr = addresses.TryGetValue(s.SessionKey, out var resolvedAddr) ? resolvedAddr : (s.DisplayName ?? "-");
            Console.WriteLine($"{me} {s.SessionKey}\tname={addr}\tagent={s.ActiveAgent ?? "-"}\tstatus={s.AgentStatus ?? "-"}\trunning={s.IsRunning}\t{s.WorkingDirectory}");
        }

        return 0;
    }

    var raw = TakeFlag(rest, "--raw");
    var noEnter = TakeFlag(rest, "--no-enter");
    var force = TakeFlag(rest, "--force");
    var wait = TakeFlag(rest, "--wait");
    var json = TakeFlag(rest, "--json");
    var linesText = TakeOption(rest, "--lines");
    var quietText = TakeOption(rest, "--quiet");
    var timeoutText = TakeOption(rest, "--timeout");
    var matchText = TakeOption(rest, "--match");
    var untilRaw = TakeOptions(rest, "--until");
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
            Console.Error.WriteLine($"'{rest[0]}' matches {resolution.Candidates.Count} terminals; use a project/pane name or full session key:");
            foreach (var c in resolution.Candidates)
            {
                var addr = addresses.TryGetValue(c.SessionKey, out var resolvedAddr) ? resolvedAddr : (c.DisplayName ?? "-");
                Console.Error.WriteLine($"  {c.SessionKey}\tname={addr}\tagent={c.ActiveAgent ?? "-"}\tstatus={c.AgentStatus ?? "-"}\t{c.WorkingDirectory}");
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
            if (matchText is not null && probe.Text is not null && probe.Text.Contains(matchText, StringComparison.Ordinal))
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

    // prompt / run
    int WritePromptError(string code, string message, int exitCode = 1)
    {
        if (json)
        {
            Console.Error.WriteLine(System.Text.Json.JsonSerializer.Serialize(
                new { ok = false, error = code, message, sessionKey = target.SessionKey }));
        }
        else
        {
            Console.Error.WriteLine(message);
        }

        return exitCode;
    }

    if (string.Equals(target.SessionKey, selfKey, StringComparison.OrdinalIgnoreCase))
    {
        return WritePromptError("self_target", "That is this terminal; refusing to send to yourself.");
    }

    if (sub == "run" && target.ActiveAgent is not null)
    {
        Console.Error.WriteLine($"An agent ({target.ActiveAgent}) is running in that terminal; 'run' is for plain shells. Use 'prompt' to talk to an agent.");
        return 1;
    }

    if (sub == "prompt" && target.ActiveAgent is null && !force)
    {
        return WritePromptError("no_agent", "No agent is detected in that terminal, so the text would run as a shell command. Use --force if that is intended.");
    }

    if (sub == "prompt" && noEnter && wait)
    {
        return WritePromptError("invalid_options", "--no-enter cannot be combined with --wait.");
    }

    var untilTargets = new List<string>();
    if (sub == "prompt")
    {
        foreach (var rawStatus in untilRaw)
        {
            if (!AgentPromptRules.TryNormalizeStatus(rawStatus, out var normalized))
            {
                return WritePromptError(
                    "invalid_status",
                    $"Invalid --until value '{rawStatus}'. Expected one of: {string.Join(", ", AgentPromptRules.ValidStatuses)}.");
            }

            untilTargets.Add(normalized);
        }

        if (untilTargets.Count == 0)
        {
            untilTargets.AddRange(AgentPromptRules.DefaultUntilStatuses);
        }
    }

    var promptTimeoutMs = AgentPromptRules.DefaultTimeoutMs;
    if (sub == "prompt" && timeoutText is not null && !AgentPromptRules.TryParseTimeoutMs(timeoutText, out promptTimeoutMs))
    {
        return WritePromptError("invalid_timeout", $"Invalid --timeout value '{timeoutText}'. Use milliseconds (e.g. 120000) or seconds (e.g. 120s).");
    }

    var promptQuietSec = AgentPromptRules.DefaultQuietMs / 1000;
    if (sub == "prompt" && quietText is not null && (!int.TryParse(quietText, out promptQuietSec) || promptQuietSec < 1))
    {
        return WritePromptError("invalid_quiet", $"Invalid --quiet value '{quietText}'. Must be whole seconds of 1 or more.");
    }

    var text = string.Join(' ', rest.Skip(1));
    if (text == "-")
    {
        text = (await Console.In.ReadToEndAsync()).TrimEnd('\r', '\n');
    }

    if (string.IsNullOrWhiteSpace(text))
    {
        return WritePromptError("empty_prompt", "Nothing to send.");
    }

    DaemonReadResult? beforeProbe = null;
    if (sub == "prompt")
    {
        beforeProbe = await PylonTerminalDaemonClient.ReadSessionAsync(target.SessionKey, maxLines: 1);
        if (!beforeProbe.Ok)
        {
            return WritePromptError("read_failed", beforeProbe.Error ?? "Failed to inspect target session.");
        }

        if (string.Equals(beforeProbe.AgentStatus, AgentPromptRules.Blocked, StringComparison.OrdinalIgnoreCase))
        {
            return WritePromptError(
                "agent_blocked",
                $"agent_blocked: {target.SessionKey} is waiting for approval or user input. Inspect it with 'pylon agent read {target.SessionKey}' before sending.");
        }
    }

    var sent = await PylonTerminalDaemonClient.SendToSessionAsync(
        target.SessionKey, text, submit: !noEnter, paste: text.Contains('\n') ? true : null);
    if (!sent.Ok)
    {
        return WritePromptError("send_failed", sent.Error ?? "Failed to submit prompt.");
    }

    if (sub == "run")
    {
        Console.WriteLine($"Ran in {target.SessionKey}.");
        return 0;
    }

    if (!wait)
    {
        if (json)
        {
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(
                new { ok = true, sessionKey = target.SessionKey, status = "submitted" }));
        }
        else
        {
            Console.WriteLine($"Prompted {target.SessionKey}.");
        }

        return 0;
    }

    var startedWorking = string.Equals(beforeProbe?.AgentStatus, AgentPromptRules.Working, StringComparison.OrdinalIgnoreCase);
    var beforeOutputSeq = beforeProbe?.OutputSeq ?? 0;
    var activityObserved = startedWorking;
    var sw = System.Diagnostics.Stopwatch.StartNew();

    while (true)
    {
        var probe = await PylonTerminalDaemonClient.ReadSessionAsync(target.SessionKey, maxLines: 1);
        if (!probe.Ok)
        {
            if (probe.Error == "Session not found.")
            {
                return WritePromptError("exited", "exited", exitCode: 3);
            }

            return WritePromptError("read_failed", probe.Error ?? "Failed to read target session.");
        }

        if (!probe.IsRunning)
        {
            return WritePromptError("exited", "exited", exitCode: 3);
        }

        var tick = AgentPromptRules.EvaluateWaitTick(
            startedWorking,
            activityObserved,
            probe.AgentStatus,
            probe.IdleMs,
            probe.OutputSeq,
            beforeOutputSeq,
            untilTargets,
            sw.ElapsedMilliseconds,
            promptTimeoutMs,
            quietMs: promptQuietSec * 1000);
        activityObserved = tick.ActivityObserved;

        switch (tick.Kind)
        {
            case AgentPromptRules.WaitTickKind.Matched:
                if (json)
                {
                    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(
                        new { ok = true, sessionKey = target.SessionKey, status = tick.Status, elapsedMs = sw.ElapsedMilliseconds }));
                }
                else
                {
                    Console.WriteLine($"Prompted {target.SessionKey} ({tick.Status}).");
                }
                return 0;

            case AgentPromptRules.WaitTickKind.Stalled:
                return WritePromptError(
                    "agent_prompt_stalled",
                    $"agent_prompt_stalled: {target.SessionKey} showed no activity within {AgentPromptRules.DefaultActivityGateMs}ms after submission.",
                    exitCode: 5);

            case AgentPromptRules.WaitTickKind.Timeout:
                return WritePromptError(
                    "timeout",
                    $"timeout after {promptTimeoutMs}ms waiting for {string.Join('|', untilTargets)}.",
                    exitCode: 4);
        }

        await Task.Delay(250);
    }
}

static void PrintUsage()
{
    Console.WriteLine("Pylon CLI — Terminal Workspace, Agent Hook & PTY Daemon Manager");
    Console.WriteLine();
    Console.WriteLine("Usage:");
    Console.WriteLine("  pylon [--allow-nested]                     Launch terminal workspace TUI (left sidebar + live terminal)");
    Console.WriteLine("  pylon --ui | --app                         Launch Pylon desktop UI (detached, returns prompt immediately)");
    Console.WriteLine("  pylon --install <claude|codex|agy|grok|all>    Install Pylon lifecycle hooks");
    Console.WriteLine("  pylon --uninstall <claude|codex|agy|grok|all>  Remove Pylon lifecycle hooks");
    Console.WriteLine("  pylon --status                             Show Pylon paths, daemon and hook status");
    Console.WriteLine("  pylon update [--check] [--prerelease]          Check and apply Pylon updates");
    Console.WriteLine("  pylon --version                            Show Pylon CLI version");
    Console.WriteLine("  pylon agent list [--json]                  List running Pylon terminals");
    Console.WriteLine("  pylon agent read <target> [--lines N]      Read another terminal's recent output");
    Console.WriteLine("  pylon agent prompt <target> <text|-> [--wait] [--until STATUS] [--timeout MS|Ns] [--no-enter] [--force] [--json]  Submit a prompt to another agent");
    Console.WriteLine("  pylon agent run <target> <command...>      Run a command in a plain shell terminal (refuses where an agent runs)");
    Console.WriteLine("  pylon agent wait <target> [--quiet SEC | --match TEXT] [--timeout SEC]  Wait until the terminal goes quiet, or TEXT shows on its screen");
    Console.WriteLine("  pylon card open --dir left|right|up|down [--agent A | --shell] [--handoff F] [--json]  Open a card beside this one (reuses one already there)");
    Console.WriteLine("  pylon card open --branch <name> [--agent A] [--handoff F]          Make a new worktree and start the agent there");
    Console.WriteLine("  pylon doctor [--report <file>]             Check state file, running Pylon builds, hooks, PATH");
    Console.WriteLine("  pylon doctor --keys                        Show what each key press sends to a pane (Shift+Enter, Shift+Tab, Ctrl keys, ...)");
    Console.WriteLine("  pylon doctor --clean [--yes]               Also delete old backups, stale logs and orphaned context snapshots");
    Console.WriteLine("  pylon --daemon [start|status|list|stop]    Manage persistent ConPTY terminal daemon");
    Console.WriteLine("  pylon --daemon attach [index|query]        Mirror a running Pylon terminal session");
    Console.WriteLine("  pylon scratch [list|new|pin|unpin|remove]  Manage scratch pads and pinned assistant bots");
    Console.WriteLine("  pylon delegation [list|upsert|start|progress|report|done|remove]  Manage Team Office delegations");
    Console.WriteLine("  pylon automation [status|list|logs|run|approvals|approve|decline|migrate]  Manage background automations");
    Console.WriteLine("  pylon --help                               Show this help message");
}

static void PrintIndexedSessions(IReadOnlyList<DaemonSessionInfo> sessions)
{
    for (var i = 0; i < sessions.Count; i++)
    {
        var s = sessions[i];
        var label = string.IsNullOrWhiteSpace(s.DisplayName) ? string.Empty : $"  [{s.DisplayName}]";
        Console.WriteLine($"  [{i + 1}] {s.SessionKey}{label}  (clients={s.ClientCount})  {s.WorkingDirectory}");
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
    ConsoleKey.Tab => key.Modifiers.HasFlag(ConsoleModifiers.Shift)
        && !key.Modifiers.HasFlag(ConsoleModifiers.Control)
        && !key.Modifiers.HasFlag(ConsoleModifiers.Alt)
            ? Pylon.Core.Terminal.TerminalKeys.BackTab
            : "\t",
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
    bool? prerelease = subArgs.Any(a => string.Equals(a, "--prerelease", StringComparison.OrdinalIgnoreCase))
        ? true
        : null;

    var cliUpdateService = new PylonUpdateService(PylonUpdateChannels.Cli);
    Console.WriteLine($"Pylon v{cliUpdateService.CurrentVersion}");

    var cliResult = await cliUpdateService.CheckForUpdatesAsync(prerelease);
    var appUpdateService = PylonUpdateService.TryCreateSibling(PylonUpdateChannels.App);
    PylonUpdateCheckResult? appResult = null;
    if (appUpdateService is not null)
    {
        try
        {
            appResult = await appUpdateService.CheckForUpdatesAsync(prerelease);
        }
        catch
        {
            appResult = null;
        }
    }

    var cliHasUpdate = cliResult.IsUpdateAvailable && !string.IsNullOrWhiteSpace(cliResult.TargetVersion);
    var appHasUpdate = appResult is { IsUpdateAvailable: true, TargetVersion: { Length: > 0 } };

    if (!cliResult.IsSupported && !(appResult?.IsSupported ?? false))
    {
        Console.Error.WriteLine($"[INFO] {cliResult.ErrorMessage}");
        return 1;
    }

    if (!cliHasUpdate && !appHasUpdate)
    {
        if (!string.IsNullOrWhiteSpace(cliResult.ErrorMessage))
        {
            Console.Error.WriteLine($"[ERR] 업데이트 확인 실패: {cliResult.ErrorMessage}");
            return 1;
        }

        if (appResult is not null && !string.IsNullOrWhiteSpace(appResult.ErrorMessage) && !cliResult.IsSupported)
        {
            Console.Error.WriteLine($"[ERR] 업데이트 확인 실패: {appResult.ErrorMessage}");
            return 1;
        }

        Console.WriteLine("이미 최신 버전입니다.");
        return 0;
    }

    var targetVersion = cliHasUpdate ? cliResult.TargetVersion! : appResult!.TargetVersion!;
    var currentDisplay = cliHasUpdate ? cliResult.CurrentVersion : appResult!.CurrentVersion;
    Console.WriteLine($"새 버전 발견: v{currentDisplay} -> v{targetVersion}");
    if (checkOnly)
    {
        return 0;
    }

    async Task DownloadWithProgressAsync(PylonUpdateService service, PylonUpdateCheckResult check, string label)
    {
        var lastPercent = -1;
        await service.DownloadUpdatesAsync(check, percent =>
        {
            if (percent != lastPercent && (percent == 100 || percent - lastPercent >= 10))
            {
                lastPercent = percent;
                Console.Write($"\r{label} 다운로드 중... {percent}%   ");
            }
        });
        Console.WriteLine($"\r{label} 다운로드 완료 (100%).          ");
    }

    if (cliHasUpdate)
    {
        await DownloadWithProgressAsync(cliUpdateService, cliResult, "Pylon");
    }

    if (appHasUpdate && appUpdateService is not null && appResult is not null)
    {
        try
        {
            await DownloadWithProgressAsync(appUpdateService, appResult, cliHasUpdate ? "Pylon 데스크탑" : "Pylon");
        }
        catch (Exception ex) when (cliHasUpdate)
        {
            Console.Error.WriteLine($"[WARN] 데스크탑 앱 다운로드 건너뜀: {ex.Message}");
            appHasUpdate = false;
        }
    }

    await cliUpdateService.PrepareForApplyAsync(targetVersion);

    if (appHasUpdate && appUpdateService is not null && appResult is not null)
    {
        var desktopExe = PylonUpdateConfig.FindInstalledAppExecutable();
        var wasDesktopRunning = !string.IsNullOrWhiteSpace(desktopExe)
            && await PylonUpdateService.StopRunningDesktopAppAsync(desktopExe);
        try
        {
            Console.WriteLine($"v{targetVersion} 업데이트를 적용합니다...");
            await appUpdateService.ApplySiblingUpdatesAsync(appResult, restart: wasDesktopRunning);
        }
        catch (Exception ex) when (cliHasUpdate)
        {
            Console.Error.WriteLine($"[WARN] 데스크탑 앱 업데이트 적용 실패: {ex.Message}");
        }
    }

    if (cliHasUpdate)
    {
        if (!appHasUpdate)
        {
            Console.WriteLine($"v{targetVersion} 업데이트를 적용합니다...");
        }
        cliUpdateService.ApplyUpdatesAndExit(cliResult);
        return 0;
    }

    Console.WriteLine($"v{targetVersion} 업데이트를 완료했습니다.");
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
