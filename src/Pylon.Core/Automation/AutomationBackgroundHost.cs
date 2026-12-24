using Pylon.Core.Domain;
using Pylon.Core.Scratch;
using Pylon.Core.Services;

namespace Pylon.Core.Automation;

/// <summary>
/// Owns the automation tick loop inside the background core. GUI and TUI never start this host.
/// </summary>
public sealed class AutomationBackgroundHost : IDisposable
{
    public static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(30);

    private readonly string? _stateFilePath;
    private readonly bool _keepAlive;
    private readonly Func<DateTimeOffset> _now;
    private readonly IAutomationRunner? _runner;
    private readonly AutomationSchedulerLease _lease;
    private readonly CancellationTokenSource _cts = new();
    private readonly ReadOnlyAppStateStore _stateStore;
    private WorkspaceStateService? _state;
    private BotAutomationService? _service;
    private Task? _loop;
    private bool _disposed;

    public AutomationBackgroundHost(
        string? stateFilePath = null,
        string? storeFilePath = null,
        bool keepAlive = false,
        IAutomationRunner? runner = null,
        Func<DateTimeOffset>? now = null,
        IAutomationTerminal? terminal = null)
    {
        _stateFilePath = stateFilePath;
        StoreFilePath = storeFilePath ?? Path.Combine(
            string.IsNullOrWhiteSpace(stateFilePath)
                ? PylonPaths.UserRootDirectory
                : Path.GetDirectoryName(Path.GetFullPath(stateFilePath)) ?? PylonPaths.UserRootDirectory,
            "automations.json");
        _keepAlive = keepAlive;
        _runner = runner;
        _now = now ?? (() => DateTimeOffset.Now);
        Terminal = terminal;
        _stateStore = new ReadOnlyAppStateStore(_stateFilePath);
        _lease = new AutomationSchedulerLease(StoreFilePath);
    }

    public string StoreFilePath { get; }
    public IAutomationTerminal? Terminal { get; set; }
    public BotAutomationService? Service => _service;
    public bool OwnsScheduler { get; private set; }

    /// <summary>True when the daemon must not idle-exit: enabled automations, pending approvals, or login residency.</summary>
    public bool ShouldStayResident
    {
        get
        {
            if (_keepAlive)
            {
                return true;
            }

            try
            {
                var settings = new BackgroundCoreSettingsStore(AutomationSidecarPaths.Settings(StoreFilePath)).Load();
                if (settings.AutoStartOnLogin)
                {
                    return true;
                }

                return _service?.HasEnabledAutomations() == true;
            }
            catch
            {
                return _keepAlive;
            }
        }
    }

    public bool TryStart()
    {
        if (!OwnsScheduler && !_lease.TryAcquire())
        {
            return false;
        }

        OwnsScheduler = true;
        EnsureService();
        _service!.RecoverInterruptedRuns();
        _loop ??= Task.Run(() => LoopAsync(_cts.Token));
        return true;
    }

    public AutomationRuntimeSnapshot ReadSnapshot()
    {
        EnsureService();
        return _service!.ReadRuntime() with
        {
            PendingApprovals = _service.PendingApprovals(),
            Running = _service.ReadRuntime().Running
        };
    }

    public async Task<AutomationRunResult?> RunNowAsync(string botFolder, string name, CancellationToken cancellationToken = default)
    {
        EnsureService();
        RefreshState();
        var bot = _service!.Bots().FirstOrDefault(b => WorkspacePath.IsSame(b.RootPath, botFolder));
        return bot is null ? null : await _service.RunNowAsync(bot, name, cancellationToken).ConfigureAwait(false);
    }

    public bool ResolveApproval(string key, bool accepted)
    {
        EnsureService();
        return _service!.ResolveApproval(key, accepted);
    }

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(TickInterval);
            // First look soon after startup so a login-started core does not wait a full half minute.
            await TickOnceAsync(cancellationToken).ConfigureAwait(false);
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                await TickOnceAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Core is stopping.
        }
    }

    private async Task TickOnceAsync(CancellationToken cancellationToken)
    {
        try
        {
            RefreshState();
            EnsureService();
            await _service!.TickAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // One bad tick must not tear down the background core.
        }
    }

    private void EnsureService()
    {
        if (_service is not null)
        {
            return;
        }

        _state = new WorkspaceStateService(new GitService(), seedData: null, appStateStore: _stateStore);
        var store = new AutomationStore(StoreFilePath);
        _service = new BotAutomationService(_state, store, _runner, _now);
        if (Terminal is not null)
        {
            _service.Terminal = Terminal;
        }
    }

    private void RefreshState()
    {
        _state?.ReloadProjectsFromStore();
        if (_service is not null && Terminal is not null)
        {
            _service.Terminal = Terminal;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try { _cts.Cancel(); } catch { /* already stopped */ }
        try { _loop?.Wait(TimeSpan.FromSeconds(2)); } catch { /* shutting down */ }
        _cts.Dispose();
        _lease.Dispose();
    }
}

/// <summary>Loads app state for the background core without writing it back over the GUI/TUI.</summary>
internal sealed class ReadOnlyAppStateStore : IAppStateStore
{
    private readonly IAppStateStore _inner;

    public ReadOnlyAppStateStore(string? stateFilePath)
    {
        _inner = new JsonAppStateStore(stateFilePath);
    }

    public string StateFilePath => _inner.StateFilePath;

    public AppPersistedState? Load() => _inner.Load();

    public void Save(AppPersistedState state)
    {
        // The GUI and TUI own state.json. The background core only reads pinned bots and workspaces.
    }
}

/// <summary>
/// Opens a workspace terminal through the daemon itself, so a workspace automation can start while the GUI is closed.
/// </summary>
public sealed class DaemonAutomationTerminal : IAutomationTerminal
{
    private readonly Func<string, string, string, string, CancellationToken, Task<string?>> _start;

    public DaemonAutomationTerminal(Func<string, string, string, string, CancellationToken, Task<string?>> start)
    {
        _start = start;
    }

    public Task<string?> StartAsync(ProjectModel project, string automationName, string launchCommand, CancellationToken cancellationToken) =>
        _start(project.RootPath, project.Name, automationName, launchCommand, cancellationToken);
}
