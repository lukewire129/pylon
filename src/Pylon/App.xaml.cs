using System.Windows;
using System.Windows.Threading;
using Pylon.Adapters;
using Pylon.Core.Automation;
using Pylon.Windows;
using Pylon.Core.Domain;
using Pylon.Core.Plugins;
using Pylon.Core.Plugins.Cards;
using Pylon.Views.Plugins;
using Pylon.Core.Plugins.Catalog;
using Pylon.Core.Plugins.AgentStart;
using Pylon.Core.Plugins.AttentionQueue;
using Pylon.Core.Plugins.Notifications;
using Pylon.Core.Plugins.SessionJournal;
using Pylon.Core.Plugins.UsageLedger;
using Pylon.Core.Plugins.PrTraffic;
using Pylon.Core.Plugins.InstructionHealth;
using Pylon.Core.Plugins.SafetyScan;
using Pylon.Core.Plugins.WorktreeHygiene;
using Pylon.Core.Services;
using Pylon.Core.Workers;
using Pylon.Core.ViewModels.Features.Inspector;
using Pylon.Core.ViewModels.Features.Plugins;
using Pylon.Core.ViewModels.Features.Sidebar;
using Pylon.Core.ViewModels.Features.Workspace;
using Pylon.Core.ViewModels.Shell;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Velopack;

namespace Pylon;

public partial class App : Application
{
    private IHost? _host;
    private bool _hasUnhandledException;

    [STAThread]
    public static void Main(string[] args)
    {
        VelopackApp.Build()
            .OnAfterUpdateFastCallback(_ =>
            {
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

                PylonPluginInstallerService.UninstallHooksIfNoSiblingInstalled(PylonUpdateChannels.AppPackId);
            })
            .Run();

        PylonPathEnvironmentHelper.EnsureInstalledCliOnUserPath();

        var app = new App();
        app.InitializeComponent();
        app.Run();
    }

    public static WebView2EnvironmentProvider WebViewEnvironment { get; private set; } = new();
    public static IThemeService? ThemeService { get; private set; }
    public static WpfThemeAdapter? ThemeAdapter { get; private set; }
    public static PluginSidebarViewModel? PluginSidebar { get; private set; }
    public static NotificationQueueViewModel? Notifications { get; private set; }
    public static IAgentStartService? AgentStart { get; private set; }
    public static IPluginService? Plugins { get; private set; }

    /// <summary>Where each plugin card opens: a window or the fixed panel. Null in a smoke test.</summary>
    public static PluginCardPlacementStore? CardPlacements { get; private set; }

    /// <summary>Bot automations (scheduled unattended runs of pinned scratch pads). Null in a smoke test.</summary>
    public static BotAutomationService? Automations { get; private set; }
    private readonly CancellationTokenSource _automationCts = new();

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var isDaemonMode = e.Args.Any(a =>
            string.Equals(a, "--daemon", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a, "daemon", StringComparison.OrdinalIgnoreCase));
        var isBackgroundMode = e.Args.Any(a =>
            string.Equals(a, "--background", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a, "background", StringComparison.OrdinalIgnoreCase));
        var keepAlive = isBackgroundMode || e.Args.Any(a =>
            string.Equals(a, "--keep-alive", StringComparison.OrdinalIgnoreCase));

        if (isDaemonMode)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var pipeName = ParseCliOption(e.Args, "--pipe") ?? PylonTerminalDaemonProtocol.DefaultPipeName;
            using var daemon = new PylonTerminalDaemonServer(pipeName: pipeName, keepAlive: keepAlive);
            await daemon.RunAsync();
            Shutdown(0);
            return;
        }

        if (isBackgroundMode)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            await RunBackgroundCoreAsync(keepAlive: true);
            return;
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;

        var isSmokeTest = e.Args.Any(a => string.Equals(a, "--smoke-test", StringComparison.OrdinalIgnoreCase));
        try
        {
            var statePathOverride = ParseCliOption(e.Args, "--state-path");
            var stateFile = string.IsNullOrWhiteSpace(statePathOverride)
                ? PylonPaths.DefaultStateFilePath
                : statePathOverride;
            SessionJournalStore.UseStateFile(stateFile);
            WorktreeHygieneStore.UseStateFile(stateFile);
            AttentionQueueStore.UseStateFile(stateFile);
            UsageLedgerStore.UseStateFile(stateFile);
            PrTrafficStore.UseStateFile(stateFile);
            InstructionHealthStore.UseStateFile(stateFile);
            SafetyScanStore.UseStateFile(stateFile);
            var disableDaemon = isSmokeTest || e.Args.Any(a => string.Equals(a, "--no-daemon", StringComparison.OrdinalIgnoreCase));
            var isIsolatedInstance = isSmokeTest || !string.IsNullOrWhiteSpace(statePathOverride);

            var builder = Host.CreateApplicationBuilder(e.Args);
            ConfigureServices(builder.Services, statePathOverride, useTerminalDaemon: !disableDaemon, isIsolatedInstance: isIsolatedInstance);

            _host = builder.Build();
            WebViewEnvironment = _host.Services.GetRequiredService<WebView2EnvironmentProvider>();
            ThemeService = _host.Services.GetRequiredService<IThemeService>();
            ThemeAdapter = _host.Services.GetRequiredService<WpfThemeAdapter>();

            var workspaceState = _host.Services.GetRequiredService<IWorkspaceStateService>();
            if (workspaceState.InitialUiState is { } savedUi)
            {
                ThemeService.SetTheme(savedUi.ThemeMode);
            }

            ThemeAdapter.ApplyCurrentTheme();

            WireContextCleanup(workspaceState, _host.Services.GetRequiredService<IWorktreeContextService>());

            PluginSidebar = _host.Services.GetRequiredService<PluginSidebarViewModel>();
            Notifications = _host.Services.GetRequiredService<NotificationQueueViewModel>();
            var notificationService = _host.Services.GetRequiredService<IPluginNotificationService>();
            notificationService.NavigateRequested += OnNotificationNavigateRequested;
            if (!isSmokeTest)
            {
                // Node detection spawns a process, so keep it off the UI thread.
                var plugins = _host.Services.GetRequiredService<IPluginService>();
                Plugins = plugins;
                CardPlacements = PluginCardPlacementStore.ForStateFile(stateFile);
                _ = Task.Run(() =>
                {
                    try
                    {
                        plugins.Refresh();
                        plugins.StartEnabled();
                        // Reads the plugin sources (gh / glab) for new plugins and updates; a failure only shows in the catalog's status line.
                        plugins.RefreshCatalog();
                        plugins.Refresh();
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"Plugin startup failed: {ex.Message}");
                    }
                });
            }

            if (!isSmokeTest)
            {
                var automations = _host.Services.GetRequiredService<BotAutomationService>();
                Automations = automations;
                _ = Task.Run(() =>
                {
                    try
                    {
                        automations.MigrateLegacyBotAutomations();
                    }
                    catch
                    {
                        // Best-effort startup migration.
                    }
                });
                var stop = _automationCts.Token;
                if (disableDaemon)
                {
                    // Isolated runs have no daemon, so this process is the scheduler.
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
                            while (await timer.WaitForNextTickAsync(stop))
                            {
                                await automations.TickAsync(stop);
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            // App is closing.
                        }
                        catch (Exception ex)
                        {
                            Console.Error.WriteLine($"Automation loop stopped: {ex.Message}");
                        }
                    });
                }
                else
                {
                    // The daemon owns scheduling. The GUI only starts the core and reads its queue.
                    _ = Task.Run(() => EnsureBackgroundCoreAsync(stop), stop);
                    _ = Task.Run(() => PollAutomationCoreAsync(automations, stop), stop);
                }
            }

            try
            {
                if (_host.Services.GetRequiredService<IPylonPluginInstallerService>() is PylonPluginInstallerService pluginInstaller)
                {
                    if (isIsolatedInstance)
                    {
                        pluginInstaller.EnsureHookScript();
                    }
                    else
                    {
                        pluginInstaller.EnsureInstalledHooksUpToDate();
                    }
                }
            }
            catch
            {
                // Non-fatal if hook directory or agent config is read-only.
            }

            var mainWindow = _host.Services.GetRequiredService<MainWindow>();
            MainWindow = mainWindow;

            AgentStart = _host.Services.GetRequiredService<IAgentStartService>();
            var shell = _host.Services.GetRequiredService<MainShellViewModel>();
            AgentStart.TerminalOpener = shell;
            if (Automations is { } workspaceAutomations)
            {
                workspaceAutomations.Terminal = shell;
            }
            SessionJournalNavigation.Open = shell.OpenSessionJournalPlace;
            WorktreeHygieneNavigation.Remove = shell.RemoveWorktreeFromHygieneCardAsync;
            WorktreeHygieneNavigation.Open = shell.OpenWorktreeFromHygieneCard;
            WorktreeHygieneNavigation.Refresh = () => { _ = shell.PublishWorktreeHygieneAsync(); };
            AttentionQueueNavigation.Open = shell.OpenAttentionQueuePlaceAsync;
            AttentionQueueNavigation.Refresh = shell.PublishAttentionQueue;
            UsageLedgerNavigation.Open = shell.OpenUsageLedgerPlace;
            UsageLedgerNavigation.Refresh = shell.PublishUsageLedger;
            PrTrafficNavigation.Refresh = () => { _ = shell.PublishPrTrafficAsync(); };
            InstructionHealthNavigation.Start = shell.StartFixFromInstructionCardAsync;
            InstructionHealthNavigation.Refresh = () => { _ = shell.PublishInstructionHealthAsync(); };
            SafetyScanNavigation.Refresh = () => { _ = shell.PublishSafetyScanAsync(); };
            if (Plugins is { } cardPlugins)
            {
                // These summaries are made only while their card's plugin is on. When one is switched on later
                // (installed, or turned on), make its summary right away instead of at the next trigger.
                shell.IsCardPluginOn = cardPlugins.IsEnabled;
                var publishers = new Dictionary<string, Action>(StringComparer.Ordinal)
                {
                    [AttentionQueuePaths.PluginId] = shell.PublishAttentionQueue,
                    [UsageLedgerPaths.PluginId] = shell.PublishUsageLedger,
                    [PrTrafficPaths.PluginId] = () => { _ = shell.PublishPrTrafficAsync(); },
                    [InstructionHealthPaths.PluginId] = () => { _ = shell.PublishInstructionHealthAsync(); },
                    [SafetyScanPaths.PluginId] = () => { _ = shell.PublishSafetyScanAsync(); }
                };
                var on = new HashSet<string>(publishers.Keys.Where(cardPlugins.IsEnabled), StringComparer.Ordinal);
                cardPlugins.Changed += () =>
                {
                    foreach (var (id, publish) in publishers)
                    {
                        bool turnedOn;
                        lock (on)
                        {
                            turnedOn = cardPlugins.IsEnabled(id) ? on.Add(id) : on.Remove(id) && false;
                        }

                        if (turnedOn)
                        {
                            Dispatcher.BeginInvoke(publish);
                        }
                    }
                };
            }
            var hookPipe = _host.Services.GetRequiredService<PylonHookPipeService>();
            hookPipe.CardOpener = shell.OpenCardFromAgent;
            hookPipe.ScratchRefresher = shell.RefreshScratchFromExternal;
            hookPipe.DelegationRefresher = shell.RefreshDelegationsFromExternal;
            hookPipe.SessionTelemetryObserved = shell.ApplyHookSessionTelemetry;
            if (!disableDaemon)
            {
                hookPipe.AgentObserved = (terminalKey, agent) => _ = PylonTerminalDaemonClient.NoteAgentAsync(terminalKey, agent);
            }

            // Start hosted services (PylonHookPipeService) after the hook script is refreshed and
            // MainShellViewModel + CardOpener/AgentObserved are wired, so early hooks and Ready events never race.
            await _host.StartAsync();

            mainWindow.Show();

            if (isSmokeTest)
            {
                await Task.Delay(1200);
                ThemeService.SetTheme(AppThemeMode.Light);
                await Task.Delay(900);
                ThemeService.SetTheme(AppThemeMode.Dark);
                await Task.Delay(700);
                _host.Services.GetRequiredService<MainShellViewModel>().Shutdown();
                Shutdown(_hasUnhandledException ? 1 : 0);
            }
        }
        catch (Exception ex)
        {
            _hasUnhandledException = true;
            try
            {
                System.IO.Directory.CreateDirectory(PylonPaths.UserRootDirectory);
                System.IO.File.WriteAllText(
                    System.IO.Path.Combine(PylonPaths.UserRootDirectory, "startup-error.log"),
                    $"{DateTimeOffset.Now:O}{Environment.NewLine}{ex}{Environment.NewLine}");
            }
            catch
            {
                // Ignore log write failure.
            }

            Console.Error.WriteLine($"Startup exception: {ex}");
            Shutdown(1);
        }
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        try { _automationCts.Cancel(); } catch { /* already disposed */ }

        if (_host is not null)
        {
            try
            {
                _host.Services.GetRequiredService<MainShellViewModel>().Shutdown();
            }
            catch
            {
                // Ignore if already shut down.
            }

            try
            {
                _host.Services.GetRequiredService<IPluginService>().StopAll();
            }
            catch
            {
                // Plugin processes also die with the job object; never block exit.
            }

            await _host.StopAsync();
            _host.Dispose();
        }

        base.OnExit(e);
    }

    private void OnNotificationNavigateRequested(string pluginId, string? itemId)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (Plugins?.GetCard(pluginId) is not { } card)
            {
                return;
            }

            PluginCardPlaces.Show(MainWindow, card, itemId);
        });
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _hasUnhandledException = true;
        Console.Error.WriteLine($"Unhandled exception: {e.Exception}");
    }

    private static void ConfigureServices(
        IServiceCollection services,
        string? statePathOverride,
        bool useTerminalDaemon,
        bool isIsolatedInstance)
    {
        // Core Services
        var isolatedBotsDir = !string.IsNullOrWhiteSpace(statePathOverride)
            ? System.IO.Path.Combine(
                System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(statePathOverride.Trim())) ?? System.IO.Path.GetTempPath(),
                "bots")
            : null;
        services.AddSingleton<IThemeService, ThemeService>();
        services.AddSingleton<IBotHarnessService>(_ => new BotHarnessService(isolatedBotsDir));
        services.AddSingleton<IAppStateStore>(_ => new JsonAppStateStore(statePathOverride));
        services.AddSingleton<IBotSessionStore, BotSessionStore>();
        services.AddSingleton<IGitService, GitService>();
        services.AddSingleton<IFileSystemService, FileSystemService>();
        services.AddSingleton<IDiffService, DiffService>();
        services.AddSingleton<IMarkdownRenderService, MarkdownRenderService>();
        if (useTerminalDaemon)
        {
            services.AddSingleton<IPowerShellSessionFactory>(_ => new DaemonPowerShellSessionFactory());
        }
        else
        {
            services.AddSingleton<IPowerShellSessionFactory, PowerShellSessionFactory>();
        }
        services.AddSingleton<IWorktreeContextService, WorktreeContextService>();
        services.AddSingleton<IPylonPluginInstallerService, PylonPluginInstallerService>();
        services.AddSingleton<IAgentExtensionsService, AgentExtensionsService>();
        services.AddSingleton<IPylonUpdateService>(_ => new PylonUpdateService(PylonUpdateChannels.App));
        services.AddSingleton<IAgentQuotaService, AgentQuotaService>();
        services.AddSingleton<IGitHeadWatcherService, GitHeadWatcherService>();
        services.AddSingleton<IWorkspaceFileWatcherService, WorkspaceFileWatcherService>();
        services.AddSingleton<IWorkspaceStateService>(sp => new WorkspaceStateService(
            sp.GetRequiredService<IGitService>(),
            seedData: null,
            botHarnessService: sp.GetRequiredService<IBotHarnessService>(),
            appStateStore: sp.GetRequiredService<IAppStateStore>()));

        // Port-free Windows Named Pipe IPC BackgroundService (\\.\pipe\pylon-hooks).
        // Isolated runs (--state-path / --smoke-test) use a per-process pipe and do not touch ~/.pylon/runtime.json.
        var hookPipeName = isIsolatedInstance
            ? $"{PylonHookPipeService.DefaultPipeName}-{Environment.ProcessId}"
            : PylonHookPipeService.DefaultPipeName;
        services.AddSingleton<PylonHookPipeService>(sp => new PylonHookPipeService(
            sp.GetRequiredService<IWorkspaceStateService>(),
            sp.GetRequiredService<IWorktreeContextService>(),
            pipeName: hookPipeName,
            publishRuntimeFile: !isIsolatedInstance));
        services.AddSingleton<ILocalApiInfo>(sp => sp.GetRequiredService<PylonHookPipeService>());
        services.AddHostedService(sp => new HookPipeHostedService(sp.GetRequiredService<PylonHookPipeService>()));

        // Plugins (out-of-process Node plugins; isolated next to the state file when --state-path is used)
        var pluginRoot = !string.IsNullOrWhiteSpace(statePathOverride)
            ? System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(statePathOverride.Trim()))
            : null;
#if DEBUG
        var devPluginsDir = pluginRoot is null ? FindWorkspacePluginsDirectory() : null;
#else
        string? devPluginsDir = null;
#endif
        services.AddSingleton<IPluginProcessLauncher, JobObjectPluginProcessLauncher>();
        services.AddSingleton<INodeRuntimeProbe>(_ => new NodeRuntimeProbe());
        services.AddSingleton<IPluginService>(sp => new PluginService(
            sp.GetRequiredService<IPluginProcessLauncher>(),
            sp.GetRequiredService<INodeRuntimeProbe>(),
            pluginsDirectory: pluginRoot is null ? null : System.IO.Path.Combine(pluginRoot, "plugins"),
            catalog: new PluginCatalog(pluginRoot is null ? null : System.IO.Path.Combine(pluginRoot, "plugin-catalog")),
            dataDirectory: pluginRoot is null ? null : System.IO.Path.Combine(pluginRoot, "plugin-data"),
            stateFilePath: pluginRoot is null ? null : System.IO.Path.Combine(pluginRoot, "plugins.json"),
            devPluginsDirectory: devPluginsDir));
        services.AddSingleton<IWindowsToastNotifier, WindowsToastNotifier>();
        services.AddSingleton<IPluginNotificationService>(sp => new PluginNotificationService(
            toastNotifier: sp.GetRequiredService<IWindowsToastNotifier>(),
            dataDirectory: pluginRoot is null ? null : System.IO.Path.Combine(pluginRoot, "plugin-data"),
            pluginService: sp.GetRequiredService<IPluginService>()));
        services.AddSingleton<PluginSidebarViewModel>();
        services.AddSingleton<NotificationQueueViewModel>();
        services.AddSingleton(sp =>
        {
            var automations = new BotAutomationService(
                sp.GetRequiredService<IWorkspaceStateService>(),
                new AutomationStore(pluginRoot is null ? null : System.IO.Path.Combine(pluginRoot, "automations.json")));
            Pylon.Core.Scratch.DailyMemoryCleanup.UseStoreFile(automations.DailyMemoryCleanup.Store.FilePath);
            return automations;
        });
        services.AddSingleton<IAgentStartService>(sp => new AgentStartService(
            sp.GetRequiredService<IWorkspaceStateService>(),
            sp.GetRequiredService<IGitService>(),
            contextRoot: pluginRoot is null ? null : System.IO.Path.Combine(pluginRoot, "start-contexts")));

        // WPF UI Adapters
        services.AddSingleton<WpfThemeAdapter>();
        services.AddSingleton<WebView2EnvironmentProvider>();
        services.AddSingleton<IFolderPickerService, FolderPickerAdapter>();
        services.AddSingleton<IShellLauncherService, ShellLauncherAdapter>();
        services.AddSingleton<IUiDispatcher, WpfUiDispatcher>();

        // ViewModels
        services.AddSingleton<LeftSidebarViewModel>();
        services.AddSingleton<WorkspaceTabsViewModel>();
        services.AddSingleton<RightInspectorViewModel>();
        services.AddSingleton(new WorkspaceLayoutStore());
        services.AddSingleton(_ => new Pylon.Core.Delegations.DelegationStore(
            string.IsNullOrWhiteSpace(statePathOverride)
                ? null
                : PylonPaths.ResolveDelegationsFilePath(statePathOverride)));
        services.AddSingleton<MainShellViewModel>();

        // Windows
        services.AddSingleton<MainWindow>();
    }

    /// <summary>
    /// ~/.pylon/contexts holds one snapshot per worktree / project; drop it together with its owner.
    /// Deliberately no startup sweep: Pylon never deletes a snapshot unless the user removed its worktree/project.
    /// </summary>
    private static void WireContextCleanup(IWorkspaceStateService state, IWorktreeContextService contexts)
    {
        state.WorktreeDeleted += (_, wt) => contexts.Delete(wt.Id);
        state.ProjectDeleted += (_, args) =>
        {
            contexts.Delete($"proj-{args.Project.Id}");
            foreach (var wt in args.Worktrees)
            {
                contexts.Delete(wt.Id);
            }
        };
    }

#if DEBUG
    private static string? FindWorkspacePluginsDirectory()
    {
        try
        {
            var dir = new System.IO.DirectoryInfo(AppContext.BaseDirectory);
            for (var i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
            {
                var candidate = System.IO.Path.Combine(dir.FullName, "plugins");
                if (System.IO.Directory.Exists(candidate)
                    && System.IO.Directory.EnumerateDirectories(candidate)
                        .Any(sub => System.IO.File.Exists(System.IO.Path.Combine(sub, PluginManifestParser.FileName))))
                {
                    return candidate;
                }
            }
        }
        catch
        {
            // Ignore probe errors; fall back to ~/.pylon/plugins only.
        }

        return null;
    }
#endif

    private async Task RunBackgroundCoreAsync(bool keepAlive)
    {
        using var tray = new BackgroundCoreTray();
        tray.Show();
        await PylonTerminalDaemonClient.EnsureDaemonRunningAsync(keepAlive);
        var exit = new TaskCompletionSource();
        Exit += (_, _) =>
        {
            tray.Dispose();
            exit.TrySetResult();
        };
        tray.Closed += (_, _) =>
        {
            tray.Dispose();
            Shutdown();
        };
        await exit.Task;
    }

    private static async Task EnsureBackgroundCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            await PylonTerminalDaemonClient.EnsureDaemonRunningAsync(cancellationToken: cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // App is closing.
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Background core start failed: {ex.Message}");
        }
    }

    private async Task PollAutomationCoreAsync(BotAutomationService automations, CancellationToken cancellationToken)
    {
        var prompting = 0;
        var lastStamp = ReadAutomationFileStamp(automations);
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                var currentStamp = ReadAutomationFileStamp(automations);
                if (currentStamp != lastStamp)
                {
                    lastStamp = currentStamp;
                    automations.NotifyExternalChange();
                }

                if (automations.ConfirmApproval is not { } confirm || Interlocked.CompareExchange(ref prompting, 1, 0) != 0)
                {
                    continue;
                }

                try
                {
                    foreach (var pending in automations.PendingApprovals())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var accepted = confirm("자동화 켜기", pending.Message);
                        if (!await PylonTerminalDaemonClient.ResolveAutomationApprovalAsync(pending.Key, accepted, cancellationToken: cancellationToken))
                        {
                            automations.ResolveApproval(pending.Key, accepted);
                        }
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref prompting, 0);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // App is closing.
        }
    }

    private static (long Store, long Runtime, long Approvals, long DailyCleanup) ReadAutomationFileStamp(BotAutomationService automations)
    {
        static long WriteTicks(string path) => System.IO.File.Exists(path) ? System.IO.File.GetLastWriteTimeUtc(path).Ticks : 0L;
        return (
            WriteTicks(automations.Store.FilePath),
            WriteTicks(automations.Runtime.FilePath),
            WriteTicks(automations.Approvals.FilePath),
            WriteTicks(automations.DailyMemoryCleanup.Store.FilePath));
    }

    private static string? ParseCliOption(string[] args, string optionName)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], optionName, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }

        return null;
    }

    private sealed class HookPipeHostedService(PylonHookPipeService inner) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => inner.StartAsync(cancellationToken);
        public Task StopAsync(CancellationToken cancellationToken) => inner.StopAsync(cancellationToken);
    }
}
