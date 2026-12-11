using System.Windows;
using System.Windows.Threading;
using Grove.Adapters;
using Grove.Windows;
using Grove.Core.Core.Domain;
using Grove.Core.Core.Plugins;
using Grove.Core.Core.Plugins.AgentStart;
using Grove.Core.Core.Services;
using Grove.Core.Core.Workers;
using Grove.Core.ViewModels.Features.Inspector;
using Grove.Core.ViewModels.Features.Plugins;
using Grove.Core.ViewModels.Features.Sidebar;
using Grove.Core.ViewModels.Features.Workspace;
using Grove.Core.ViewModels.Shell;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Grove;

public partial class App : Application
{
    private IHost? _host;
    private bool _hasUnhandledException;

    public static WebView2EnvironmentProvider WebViewEnvironment { get; private set; } = new();
    public static IThemeService? ThemeService { get; private set; }
    public static WpfThemeAdapter? ThemeAdapter { get; private set; }
    public static PluginSidebarViewModel? PluginSidebar { get; private set; }
    public static IAgentStartService? AgentStart { get; private set; }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var isDaemonMode = e.Args.Any(a =>
            string.Equals(a, "--daemon", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a, "daemon", StringComparison.OrdinalIgnoreCase));

        if (isDaemonMode)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var pipeName = ParseCliOption(e.Args, "--pipe") ?? GroveTerminalDaemonProtocol.DefaultPipeName;
            using var daemon = new GroveTerminalDaemonServer(pipeName: pipeName);
            await daemon.RunAsync();
            Shutdown(0);
            return;
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;

        var isSmokeTest = e.Args.Any(a => string.Equals(a, "--smoke-test", StringComparison.OrdinalIgnoreCase));
        try
        {
            var statePathOverride = ParseCliOption(e.Args, "--state-path");
            var disableDaemon = isSmokeTest || e.Args.Any(a => string.Equals(a, "--no-daemon", StringComparison.OrdinalIgnoreCase));

            var builder = Host.CreateApplicationBuilder(e.Args);
            ConfigureServices(builder.Services, statePathOverride, useTerminalDaemon: !disableDaemon);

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

            await _host.StartAsync();

            WireContextCleanup(workspaceState, _host.Services.GetRequiredService<IWorktreeContextService>());

            PluginSidebar = _host.Services.GetRequiredService<PluginSidebarViewModel>();
            if (!isSmokeTest)
            {
                // Node detection spawns a process, so keep it off the UI thread.
                var plugins = _host.Services.GetRequiredService<IPluginService>();
                _ = Task.Run(() =>
                {
                    try
                    {
                        plugins.Refresh();
                        plugins.StartEnabled();
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"Plugin startup failed: {ex.Message}");
                    }
                });
            }

            try
            {
                (_host.Services.GetRequiredService<IGrovePluginInstallerService>() as GrovePluginInstallerService)?.EnsureHookScript();
            }
            catch
            {
                // Non-fatal if hook directory is read-only.
            }

            try
            {
                // Keep skills the user already installed (grove skill install) in step with this build.
                if (string.IsNullOrWhiteSpace(statePathOverride))
                {
                    new GroveSkillInstallerService().RefreshInstalled();
                }
            }
            catch
            {
                // Non-fatal: a read-only agent folder just keeps the older skill text.
            }

            var mainWindow = _host.Services.GetRequiredService<MainWindow>();
            MainWindow = mainWindow;

            AgentStart = _host.Services.GetRequiredService<IAgentStartService>();
            AgentStart.TerminalOpener = _host.Services.GetRequiredService<MainShellViewModel>();
            _host.Services.GetRequiredService<GroveHookPipeService>().CardOpener =
                _host.Services.GetRequiredService<MainShellViewModel>().OpenCardFromAgent;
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
                System.IO.Directory.CreateDirectory(GrovePaths.UserRootDirectory);
                System.IO.File.WriteAllText(
                    System.IO.Path.Combine(GrovePaths.UserRootDirectory, "startup-error.log"),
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

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _hasUnhandledException = true;
        Console.Error.WriteLine($"Unhandled exception: {e.Exception}");
    }

    private static void ConfigureServices(IServiceCollection services, string? statePathOverride, bool useTerminalDaemon)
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
        services.AddSingleton<IGrovePluginInstallerService, GrovePluginInstallerService>();
        services.AddSingleton<IAgentQuotaService, AgentQuotaService>();
        services.AddSingleton<IGitHeadWatcherService, GitHeadWatcherService>();
        services.AddSingleton<IWorkspaceStateService>(sp => new WorkspaceStateService(
            sp.GetRequiredService<IGitService>(),
            seedData: null,
            botHarnessService: sp.GetRequiredService<IBotHarnessService>(),
            appStateStore: sp.GetRequiredService<IAppStateStore>()));

        // Port-free Windows Named Pipe IPC BackgroundService (\\.\pipe\grove-hooks)
        services.AddSingleton<GroveHookPipeService>(sp => new GroveHookPipeService(
            sp.GetRequiredService<IWorkspaceStateService>(),
            sp.GetRequiredService<IWorktreeContextService>(),
            pipeName: GroveHookPipeService.DefaultPipeName,
            publishRuntimeFile: true));
        services.AddSingleton<ILocalApiInfo>(sp => sp.GetRequiredService<GroveHookPipeService>());
        services.AddHostedService(sp => sp.GetRequiredService<GroveHookPipeService>());

        // Plugins (out-of-process Node plugins; isolated next to the state file when --state-path is used)
        var pluginRoot = !string.IsNullOrWhiteSpace(statePathOverride)
            ? System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(statePathOverride.Trim()))
            : null;
        services.AddSingleton<IPluginProcessLauncher, JobObjectPluginProcessLauncher>();
        services.AddSingleton<INodeRuntimeProbe>(_ => new NodeRuntimeProbe());
        services.AddSingleton<IPluginService>(sp => new PluginService(
            sp.GetRequiredService<IPluginProcessLauncher>(),
            sp.GetRequiredService<INodeRuntimeProbe>(),
            pluginsDirectory: pluginRoot is null ? null : System.IO.Path.Combine(pluginRoot, "plugins"),
            bundledDirectory: System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "plugins"),
            dataDirectory: pluginRoot is null ? null : System.IO.Path.Combine(pluginRoot, "plugin-data"),
            stateFilePath: pluginRoot is null ? null : System.IO.Path.Combine(pluginRoot, "plugins.json")));
        services.AddSingleton<PluginSidebarViewModel>();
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
        services.AddSingleton<MainShellViewModel>();

        // Windows
        services.AddSingleton<MainWindow>();
    }

    /// <summary>
    /// ~/.grove/contexts holds one snapshot per worktree / project; drop it together with its owner.
    /// Deliberately no startup sweep: Grove never deletes a snapshot unless the user removed its worktree/project.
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
}
