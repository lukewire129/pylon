using System.Windows;
using System.Windows.Threading;
using AgentIde.App.Adapters;
using AgentIde.App.Windows;
using AgentIde.Core.Core.Domain;
using AgentIde.Core.Core.Services;
using AgentIde.Core.Core.Workers;
using AgentIde.Core.ViewModels.Features.Inspector;
using AgentIde.Core.ViewModels.Features.Sidebar;
using AgentIde.Core.ViewModels.Features.Workspace;
using AgentIde.Core.ViewModels.Shell;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AgentIde.App;

public partial class App : Application
{
    private IHost? _host;
    private bool _hasUnhandledException;

    public static WebView2EnvironmentProvider WebViewEnvironment { get; private set; } = new();
    public static IThemeService? ThemeService { get; private set; }
    public static WpfThemeAdapter? ThemeAdapter { get; private set; }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnDispatcherUnhandledException;

        var statePathOverride = ParseCliOption(e.Args, "--state-path");

        var builder = Host.CreateApplicationBuilder(e.Args);
        ConfigureServices(builder.Services, statePathOverride);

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

        var mainWindow = _host.Services.GetRequiredService<MainWindow>();
        MainWindow = mainWindow;
        mainWindow.Show();

        if (e.Args.Any(a => string.Equals(a, "--smoke-test", StringComparison.OrdinalIgnoreCase)))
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

    private static void ConfigureServices(IServiceCollection services, string? statePathOverride)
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
        services.AddSingleton<IPowerShellSessionFactory, PowerShellSessionFactory>();
        services.AddSingleton<IWorktreeAgentProcessFactory, SystemWorktreeAgentProcessFactory>();
        services.AddSingleton<IWorkspaceStateService>(sp => new WorkspaceStateService(
            sp.GetRequiredService<IGitService>(),
            seedData: null,
            botHarnessService: sp.GetRequiredService<IBotHarnessService>(),
            appStateStore: sp.GetRequiredService<IAppStateStore>()));
        services.AddSingleton<IWorktreeAgentRunner>(sp => new WorktreeAgentRunner(
            sp.GetRequiredService<IWorkspaceStateService>(),
            sp.GetRequiredService<IWorktreeAgentProcessFactory>()));

        // Local Kestrel HTTP API BackgroundService
        services.AddSingleton<LocalApiHostService>();
        services.AddSingleton<ILocalApiInfo>(sp => sp.GetRequiredService<LocalApiHostService>());
        services.AddHostedService(sp => sp.GetRequiredService<LocalApiHostService>());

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
