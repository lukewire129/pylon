using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Pylon.Core.Domain;
using Pylon.Core.Plugins.WorktreeHygiene;
using Pylon.Core.Services;
using Pylon.Core.ViewModels.Features.Plugins;
using Pylon.Core.ViewModels.Features.Sidebar;
using Pylon.Core.ViewModels.Features.Workspace;
using Pylon.Core.ViewModels.Shell;
using Wpf.Ui.Controls;

namespace Pylon.Windows;

public partial class MainWindow : FluentWindow
{
    private readonly MainShellViewModel _viewModel;

    public MainShellViewModel ViewModel => _viewModel;
    private readonly IPylonUpdateService? _updateService;
    private PylonUpdateCheckResult? _availableUpdate;
    private PylonUpdateService? _siblingCliUpdateService;
    private PylonUpdateCheckResult? _availableCliUpdate;
    private bool _isUpdating;
    private bool _isCheckingForAppUpdates;
    private DispatcherTimer? _appUpdateCheckTimer;
    private static readonly TimeSpan AppUpdateCheckInterval = TimeSpan.FromMinutes(10);
    private bool _isModalDialogActive;
    private GridLength _savedLeftSidebarWidth = new(272);
    private GridLength _savedRightInspectorWidth = new(320);
    internal const string TabDragFormat = "Pylon.WorkspaceTab";
    private readonly Dictionary<WorkspaceTabViewModel, Window> _popoutWindows = [];
    private readonly AreaTileHostCache<Pylon.Views.Workspace.WorkspaceTileNodeView> _areaTileHostCache = new();
    private ActiveTileDragSession? _activeTileDrag;

    private sealed class ActiveTileDragSession
    {
        public WorkspaceTabViewModel? MovingTile { get; init; }
        public FileTreeNode? MovingFile { get; init; }
        public TileDetachSnapshot? DetachSnapshot { get; init; }
        public TerminalTabViewModel? DetachedTermParent { get; init; }
        public DocumentWorkspaceTabViewModel? DetachedDocParent { get; init; }
        public WorkspaceSplitOrientation DetachedPaneOrientation { get; init; }
        public Window? SourcePopoutWindow { get; init; }
        public DragGhostWindow Ghost { get; init; } = null!;
        public DropZonePreviewWindow DropPreview { get; init; } = null!;
        public Point StartScreenPx { get; init; }
        public bool HasMoved { get; set; }
        public WorkspaceTabViewModel? TargetTile { get; set; }
        public DocumentWorkspaceTabViewModel? TargetPopoutDoc { get; set; }
        public TileDropZone TargetZone { get; set; } = TileDropZone.Right;
        public bool HasValidTarget { get; set; }
    }

    public MainWindow(MainShellViewModel viewModel, IPylonUpdateService? updateService = null)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _updateService = updateService;
        DataContext = viewModel;
        NotificationHost.DataContext = App.Notifications;
        InitializePluginPanel();

        Loaded += OnLoaded;
        PreviewKeyDown += OnWindowPreviewKeyDown;
        Deactivated += OnWindowDeactivated;
        _viewModel.Sidebar.PropertyChanged += OnSidebarPropertyChanged;
        _viewModel.Sidebar.ProjectClicked += OnSidebarWorkspaceClicked;
        _viewModel.Sidebar.WorktreeClicked += OnSidebarWorkspaceClicked;
        _viewModel.Sidebar.AutomationClicked += OnSidebarWorkspaceClicked;
        _viewModel.PropertyChanged += OnShellPropertyChanged;
        if (App.PluginSidebar is { } pluginSidebar)
        {
            pluginSidebar.PropertyChanged += OnPluginSidebarPropertyChanged;
            pluginSidebar.ConfirmInstall = prompt =>
            {
                var owner = Application.Current.Windows.OfType<Window>().FirstOrDefault(window => window.IsActive && window.IsVisible)
                    ?? this;
                return System.Windows.MessageBox.Show(
                    owner,
                    prompt.Message,
                    prompt.Title,
                    System.Windows.MessageBoxButton.YesNo,
                    System.Windows.MessageBoxImage.Warning,
                    System.Windows.MessageBoxResult.No) == System.Windows.MessageBoxResult.Yes;
            };
        }

        _viewModel.Workspace.PropertyChanged += OnWorkspacePropertyChanged;
        _viewModel.Workspace.TileTreesChanged += OnWorkspaceTileTreesChanged;
        _viewModel.Workspace.ActivatePoppedOutTile = ActivatePopoutWindow;
        _viewModel.ConfirmForceRemoveWorktree = OnConfirmForceRemoveWorktree;
        _viewModel.ConfirmWorktreeSetupScript = OnConfirmWorktreeSetupScript;
        _viewModel.ConfirmWorktreeHygiene = prompt =>
            System.Windows.MessageBox.Show(this, prompt.Message, prompt.Title,
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Warning,
                prompt.DefaultIsYes ? System.Windows.MessageBoxResult.Yes : System.Windows.MessageBoxResult.No)
            == System.Windows.MessageBoxResult.Yes;
        _viewModel.ConfirmAttentionQueue = prompt =>
            System.Windows.MessageBox.Show(this, prompt.Message, prompt.Title,
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Question,
                prompt.DefaultIsYes ? System.Windows.MessageBoxResult.Yes : System.Windows.MessageBoxResult.No)
            == System.Windows.MessageBoxResult.Yes;
        _viewModel.ConfirmInstructionHealth = prompt =>
            System.Windows.MessageBox.Show(this, prompt.Message, prompt.Title,
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Warning,
                prompt.DefaultIsYes ? System.Windows.MessageBoxResult.Yes : System.Windows.MessageBoxResult.No)
            == System.Windows.MessageBoxResult.Yes;
        _viewModel.ConfirmWorkspaceCleanup = (title, message) =>
            System.Windows.MessageBox.Show(this, message, title,
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Question,
                System.Windows.MessageBoxResult.No) == System.Windows.MessageBoxResult.Yes;
        _viewModel.ConfirmExecutableLaunch = (title, message) =>
        {
            var owner = Application.Current.Windows.OfType<Window>().FirstOrDefault(window => window.IsActive && window.IsVisible)
                ?? this;
            return System.Windows.MessageBox.Show(
                owner,
                message,
                title,
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Warning,
                System.Windows.MessageBoxResult.No) == System.Windows.MessageBoxResult.Yes;
        };
        _viewModel.PickAgentForScratch = () =>
        {
            var dialog = new AgentPickerDialogWindow(
                this,
                _viewModel.ListScratchAgentChoices(),
                "새 낙서장에서 시작할 에이전트를 선택하세요.",
                showRemember: true);
            return dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.SelectedAgentKey)
                ? (dialog.SelectedAgentKey, dialog.RememberAsDefault)
                : null;
        };
        _viewModel.PickWorkspaceAgent = choices =>
        {
            var dialog = new AgentPickerDialogWindow(
                this,
                choices,
                "이 작업공간에서 시작할 에이전트를 선택하세요.",
                showRemember: false);
            return dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.SelectedAgentKey)
                ? dialog.SelectedAgentKey
                : null;
        };
        _viewModel.PickWebLinkOpenTarget = url =>
        {
            var owner = Application.Current.Windows.OfType<Window>().FirstOrDefault(window => window.IsActive && window.IsVisible)
                ?? this;
            var dialog = new LinkOpenPickerDialogWindow(owner, url);
            return dialog.ShowDialog() == true ? dialog.SelectedChoice : null;
        };
        _viewModel.OpenExternalUrl = url => Adapters.LinkLauncher.Open(url, null);
        if (App.Automations is { } automations)
        {
            // Asked from the automation loop's thread, or from the sidebar menu on this one.
            automations.ConfirmApproval = (title, message) => Dispatcher.Invoke(() =>
                System.Windows.MessageBox.Show(this, message, title,
                    System.Windows.MessageBoxButton.YesNo,
                    System.Windows.MessageBoxImage.Question,
                    System.Windows.MessageBoxResult.No) == System.Windows.MessageBoxResult.Yes);
            _viewModel.OpenAutomationEditor = info => AutomationEditorDialogWindow.Show(this, automations, info);
        }

        _viewModel.NotifyWorkspaceCleanup = (title, message) =>
            System.Windows.MessageBox.Show(this, message, title,
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Information);
    }

    private bool OnConfirmForceRemoveWorktree(string worktreeName, string reason)
    {
        var message =
            $"워크트리 '{worktreeName}'을(를) 일반 삭제하지 못했습니다.\n\n" +
            $"원인: {reason}\n\n" +
            "커밋되지 않은 변경사항이나 추적되지 않은 파일(.env 등)이 남아 있을 수 있습니다.\n" +
            "강제로 삭제(git worktree remove --force)할까요?";

        var result = System.Windows.MessageBox.Show(
            this,
            message,
            "워크트리 강제 삭제 확인",
            System.Windows.MessageBoxButton.YesNo,
            System.Windows.MessageBoxImage.Warning,
            System.Windows.MessageBoxResult.No);

        return result == System.Windows.MessageBoxResult.Yes;
    }

    private bool OnConfirmWorktreeSetupScript(WorktreeSetupPrompt prompt)
    {
        var result = System.Windows.MessageBox.Show(
            this,
            prompt.Message,
            prompt.Title,
            System.Windows.MessageBoxButton.YesNo,
            System.Windows.MessageBoxImage.Warning,
            System.Windows.MessageBoxResult.No);

        return result == System.Windows.MessageBoxResult.Yes;
    }

    private void OnWorkspaceTileTreesChanged(object? sender, EventArgs e)
    {
        if (Dispatcher.CheckAccess())
        {
            SyncUnifiedTileHost();
        }
        else
        {
            Dispatcher.Invoke(SyncUnifiedTileHost);
        }
    }

    private void SyncUnifiedTileHost()
    {
        var removed = _areaTileHostCache.Sync(
            _viewModel.Workspace.ActiveAreaScopeKey,
            _viewModel.Workspace.ActiveTileRoot,
            _viewModel.Workspace.GetTileRootForArea,
            createView: (_, root) =>
            {
                var view = new Pylon.Views.Workspace.WorkspaceTileNodeView
                {
                    DataContext = root,
                    Visibility = Visibility.Visible
                };
                UnifiedTileHost.Children.Add(view);
                return view;
            },
            syncViewRoot: (view, root) =>
            {
                if (!ReferenceEquals(view.DataContext, root))
                {
                    view.DataContext = root;
                }
            },
            setVisible: (view, visible) =>
            {
                var target = visible ? Visibility.Visible : Visibility.Collapsed;
                if (view.Visibility != target)
                {
                    view.Visibility = target;
                }
            });

        foreach (var (_, evictedView) in removed)
        {
            UnifiedTileHost.Children.Remove(evictedView);
            evictedView.DataContext = null;
        }
    }

    private void OnWorkspacePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(WorkspaceTabsViewModel.ActiveTab) &&
            _viewModel.Workspace.ActiveTab is not TerminalTabViewModel)
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
            {
                if (IsLoaded && !_isModalDialogActive)
                {
                    Focus();
                }
            });
        }
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        _viewModel.RestoreLastViewedWorkspaceOnStart = true;
        await _viewModel.InitializeAsync(restoreOpenTabs: true, autoOpenInitialTab: false);
        SyncUnifiedTileHost();
        _viewModel.StartDaemonAgentPolling();
        _ = _viewModel.RefreshDaemonStatusAsync();
        _ = WatchForAppUpdatesAsync();
    }

    private bool CanCheckForAppUpdates() =>
        _updateService is not null
        && _updateService.IsInstalled
        && !string.IsNullOrWhiteSpace(_updateService.RepoUrl);

    private async Task WatchForAppUpdatesAsync()
    {
        await CheckForAppUpdatesInBackgroundAsync();
        StartAppUpdateWatchIfNeeded();
    }

    private void StartAppUpdateWatchIfNeeded()
    {
        if (_appUpdateCheckTimer is not null
            || !IsLoaded
            || !CanCheckForAppUpdates()
            || _availableUpdate is { IsUpdateAvailable: true })
        {
            return;
        }

        _appUpdateCheckTimer = new DispatcherTimer { Interval = AppUpdateCheckInterval };
        _appUpdateCheckTimer.Tick += OnAppUpdateCheckTimerTick;
        _appUpdateCheckTimer.Start();
    }

    private void StopAppUpdateWatch()
    {
        if (_appUpdateCheckTimer is null)
        {
            return;
        }

        _appUpdateCheckTimer.Stop();
        _appUpdateCheckTimer.Tick -= OnAppUpdateCheckTimerTick;
        _appUpdateCheckTimer = null;
    }

    private async void OnAppUpdateCheckTimerTick(object? sender, EventArgs e)
    {
        await CheckForAppUpdatesInBackgroundAsync();
    }

    private async Task CheckForAppUpdatesInBackgroundAsync()
    {
        if (_isUpdating
            || _isCheckingForAppUpdates
            || _availableUpdate is { IsUpdateAvailable: true }
            || _availableCliUpdate is { IsUpdateAvailable: true }
            || !CanCheckForAppUpdates())
        {
            return;
        }

        _isCheckingForAppUpdates = true;
        try
        {
            var appResult = await _updateService!.CheckForUpdatesAsync();
            var (cliService, cliResult) = await CheckSiblingCliUpdateAsync();
            if (!IsLoaded)
            {
                return;
            }

            if (HasAnyAvailableUpdate(appResult, cliResult, out var summary))
            {
                _siblingCliUpdateService = cliService;
                _availableCliUpdate = cliResult;
                await RememberAvailableUpdateAsync(appResult, summary);
            }
        }
        catch
        {
            // Silent background update check: never interrupt user workflow.
        }
        finally
        {
            _isCheckingForAppUpdates = false;
        }
    }

    internal string CurrentAppVersion =>
        _updateService?.CurrentVersion ?? PylonUpdateConfig.GetAssemblyVersionString();

    internal PylonUpdateCheckResult? KnownAvailableAppUpdate =>
        _availableUpdate is { IsUpdateAvailable: true }
            ? _availableUpdate
            : _availableCliUpdate is { IsUpdateAvailable: true }
                ? _availableCliUpdate
                : _availableUpdate;

    internal async Task<PylonUpdateCheckResult> CheckAppUpdateNowAsync()
    {
        var current = CurrentAppVersion;
        if (_updateService is null)
        {
            return new PylonUpdateCheckResult(false, false, current, null, "업데이트 서비스를 사용할 수 없습니다.");
        }

        while (_isCheckingForAppUpdates)
        {
            await Task.Delay(50);
        }

        _isCheckingForAppUpdates = true;
        try
        {
            var appResult = await _updateService.CheckForUpdatesAsync();
            var (cliService, cliResult) = await CheckSiblingCliUpdateAsync();
            if (!IsLoaded)
            {
                return appResult;
            }

            if (HasAnyAvailableUpdate(appResult, cliResult, out var summary))
            {
                _siblingCliUpdateService = cliService;
                _availableCliUpdate = cliResult;
                await RememberAvailableUpdateAsync(appResult, summary);
                return summary;
            }

            if (appResult.IsSupported && string.IsNullOrWhiteSpace(appResult.ErrorMessage))
            {
                await ClearAvailableUpdateAsync();
            }

            return appResult;
        }
        finally
        {
            _isCheckingForAppUpdates = false;
        }
    }

    private static async Task<(PylonUpdateService? Service, PylonUpdateCheckResult? Result)> CheckSiblingCliUpdateAsync()
    {
        try
        {
            var cliService = PylonUpdateService.TryCreateSibling(PylonUpdateChannels.Cli);
            if (cliService is null)
            {
                return (null, null);
            }

            var cliResult = await cliService.CheckForUpdatesAsync();
            return (cliService, cliResult);
        }
        catch
        {
            return (null, null);
        }
    }

    private static bool HasAnyAvailableUpdate(
        PylonUpdateCheckResult appResult,
        PylonUpdateCheckResult? cliResult,
        out PylonUpdateCheckResult summary)
    {
        if (appResult.IsUpdateAvailable && !string.IsNullOrWhiteSpace(appResult.TargetVersion))
        {
            summary = appResult;
            return true;
        }

        if (cliResult is { IsUpdateAvailable: true, TargetVersion: { Length: > 0 } cliTarget })
        {
            summary = new PylonUpdateCheckResult(
                IsSupported: true,
                IsUpdateAvailable: true,
                CurrentVersion: appResult.CurrentVersion,
                TargetVersion: cliTarget,
                UpdateInfo: cliResult.UpdateInfo);
            return true;
        }

        summary = appResult;
        return false;
    }

    internal async Task ApplyAvailableUpdateAsync(Window confirmOwner)
    {
        if (_isUpdating || _updateService is null)
        {
            return;
        }

        var appUpdate = _availableUpdate is { IsUpdateAvailable: true, TargetVersion: { Length: > 0 } } a ? a : null;
        var cliUpdate = _availableCliUpdate is { IsUpdateAvailable: true, TargetVersion: { Length: > 0 } } c ? c : null;
        var targetVersion = appUpdate?.TargetVersion ?? cliUpdate?.TargetVersion;
        if (string.IsNullOrWhiteSpace(targetVersion))
        {
            return;
        }

        var confirm = System.Windows.MessageBox.Show(
            confirmOwner,
            $"Pylon v{targetVersion}(으)로 업데이트할까요?\n\n" +
            $"현재 버전: v{CurrentAppVersion}",
            "Pylon 업데이트",
            System.Windows.MessageBoxButton.YesNo,
            System.Windows.MessageBoxImage.Question,
            System.Windows.MessageBoxResult.Yes);

        if (confirm != System.Windows.MessageBoxResult.Yes)
        {
            return;
        }

        _isUpdating = true;
        UpdateAvailableButton.IsEnabled = false;
        UpdateAvailableText.Text = "다운로드 중...";

        try
        {
            if (cliUpdate is null && _siblingCliUpdateService is null)
            {
                var (cliService, refreshedCli) = await CheckSiblingCliUpdateAsync();
                if (refreshedCli is { IsUpdateAvailable: true, TargetVersion: { Length: > 0 } })
                {
                    _siblingCliUpdateService = cliService;
                    _availableCliUpdate = refreshedCli;
                    cliUpdate = refreshedCli;
                }
            }

            if (appUpdate is not null)
            {
                await _updateService.DownloadUpdatesAsync(appUpdate, percent =>
                {
                    _ = Dispatcher.InvokeAsync(() => UpdateAvailableText.Text = $"다운로드 중 {percent}%");
                });
            }

            if (cliUpdate is not null && _siblingCliUpdateService is not null)
            {
                try
                {
                    await _siblingCliUpdateService.DownloadUpdatesAsync(cliUpdate, percent =>
                    {
                        if (appUpdate is null)
                        {
                            _ = Dispatcher.InvokeAsync(() => UpdateAvailableText.Text = $"다운로드 중 {percent}%");
                        }
                    });
                }
                catch when (appUpdate is not null)
                {
                    cliUpdate = null;
                }
            }

            UpdateAvailableText.Text = "적용 중...";
            await _updateService.PrepareForApplyAsync(targetVersion);

            if (cliUpdate is not null && _siblingCliUpdateService is not null)
            {
                try
                {
                    await _siblingCliUpdateService.ApplySiblingUpdatesAsync(cliUpdate, restart: false);
                }
                catch when (appUpdate is not null)
                {
                    // Best-effort sibling apply: still proceed with desktop restart.
                }
            }

            if (appUpdate is not null)
            {
                try
                {
                    _viewModel.Shutdown();
                }
                catch
                {
                    // Best-effort cleanup before restart.
                }

                _updateService.ApplyUpdatesAndRestart(appUpdate);
            }
            else
            {
                _isUpdating = false;
                await ClearAvailableUpdateAsync();
                _viewModel.StatusMessage = $"Pylon v{targetVersion} 업데이트를 완료했습니다.";
            }
        }
        catch (Exception ex)
        {
            _isUpdating = false;
            UpdateAvailableButton.IsEnabled = true;
            UpdateAvailableText.Text = $"v{targetVersion} 업데이트";
            System.Windows.MessageBox.Show(
                confirmOwner,
                $"업데이트 중 오류가 발생했습니다.\n\n{ex.Message}",
                "Pylon 업데이트 실패",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Warning);
        }
    }

    private async Task RememberAvailableUpdateAsync(PylonUpdateCheckResult appResult, PylonUpdateCheckResult summary)
    {
        _availableUpdate = appResult;
        StopAppUpdateWatch();
        await Dispatcher.InvokeAsync(() =>
        {
            UpdateAvailableText.Text = $"v{summary.TargetVersion} 업데이트";
            UpdateAvailableButton.ToolTip = $"현재 v{summary.CurrentVersion} → v{summary.TargetVersion} 업데이트 설치";
            UpdateAvailableButton.Visibility = Visibility.Visible;
        });
    }

    private async Task ClearAvailableUpdateAsync()
    {
        if (_isUpdating)
        {
            return;
        }

        _availableUpdate = null;
        _availableCliUpdate = null;
        _siblingCliUpdateService = null;
        await Dispatcher.InvokeAsync(() =>
        {
            UpdateAvailableButton.Visibility = Visibility.Collapsed;
            UpdateAvailableButton.IsEnabled = true;
        });
        StartAppUpdateWatchIfNeeded();
    }

    private async void OnUpdateAvailableButtonClick(object sender, RoutedEventArgs e)
    {
        await ApplyAvailableUpdateAsync(this);
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        if (_viewModel.IsPrefixModeActive)
        {
            _viewModel.SetPrefixModeActive(false);
        }

        if (_viewModel.IsShortcutHelpOpen)
        {
            _viewModel.IsShortcutHelpOpen = false;
        }
    }

    private static bool IsPluginCatalogOpen => App.PluginSidebar is { IsCatalogOpen: true };

    private void UpdateLeftSidebarVisibility()
    {
        if (_viewModel.IsLeftSidebarVisible)
        {
            LeftSidebarColumn.MinWidth = 220;
            LeftSidebarColumn.MaxWidth = 420;
            LeftSidebarColumn.Width = _savedLeftSidebarWidth.Value > 0 ? _savedLeftSidebarWidth : new GridLength(272);
            LeftSplitterColumn.Width = new GridLength(6);
            LeftSidebarHost.Visibility = Visibility.Visible;
            LeftSidebarSplitter.Visibility = Visibility.Visible;
        }
        else
        {
            if (LeftSidebarColumn.Width.Value > 0)
            {
                _savedLeftSidebarWidth = LeftSidebarColumn.Width;
            }
            LeftSidebarColumn.MinWidth = 0;
            LeftSidebarColumn.MaxWidth = double.PositiveInfinity;
            LeftSidebarColumn.Width = new GridLength(0);
            LeftSplitterColumn.Width = new GridLength(0);
            LeftSidebarHost.Visibility = Visibility.Collapsed;
            LeftSidebarSplitter.Visibility = Visibility.Collapsed;
        }
    }

    // Files and git belong to the workspace, and a file opened from there would land behind the plugin catalog,
    // so the pane steps aside while the catalog is open (the user's own show/hide choice is kept).
    private void UpdateRightInspectorVisibility()
    {
        if (_viewModel.IsRightInspectorVisible && !IsPluginCatalogOpen)
        {
            RightInspectorColumn.MinWidth = 240;
            RightInspectorColumn.MaxWidth = 520;
            RightInspectorColumn.Width = _savedRightInspectorWidth.Value > 0 ? _savedRightInspectorWidth : new GridLength(320);
            RightSplitterColumn.Width = new GridLength(6);
            RightInspectorHost.Visibility = Visibility.Visible;
            RightInspectorSplitter.Visibility = Visibility.Visible;
        }
        else
        {
            if (RightInspectorColumn.Width.Value > 0)
            {
                _savedRightInspectorWidth = RightInspectorColumn.Width;
            }
            RightInspectorColumn.MinWidth = 0;
            RightInspectorColumn.MaxWidth = double.PositiveInfinity;
            RightInspectorColumn.Width = new GridLength(0);
            RightSplitterColumn.Width = new GridLength(0);
            RightInspectorHost.Visibility = Visibility.Collapsed;
            RightInspectorSplitter.Visibility = Visibility.Collapsed;
        }
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_activeTileDrag is not null)
        {
            if (e.Key == Key.Escape)
            {
                EndTileDrag(commit: false);
                e.Handled = true;
            }
            return;
        }

        if (_isModalDialogActive)
        {
            return;
        }

        // Resolve physical key even when Korean/other IME is active (Key.ImeProcessed -> ImeProcessedKey).
        var key = e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;
        var mods = Keyboard.Modifiers;

        HandleShortcutKey(key, mods, () => e.Handled = true);
    }

    /// <summary>Ctrl+B prefix mode, workspace/agent walking and the shortcut help. Keys come from this window's key handler or, for web views that hold the focus, forwarded by the page.</summary>
    private void HandleShortcutKey(Key key, ModifierKeys mods, Action markHandled)
    {
        // Ctrl+B w / a: arrows move the mark through workspaces / agents; Enter switches, anything else cancels.
        if (_viewModel.IsKeyboardNavActive)
        {
            if (key is Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt)
            {
                return;
            }

            markHandled();
            switch (key)
            {
                case Key.Up or Key.Left:
                    _viewModel.StepKeyboardNav(-1);
                    break;
                case Key.Down or Key.Right:
                    _viewModel.StepKeyboardNav(1);
                    break;
                case Key.Enter:
                    _viewModel.EndKeyboardNav(commit: true);
                    break;
                default:
                    _viewModel.EndKeyboardNav();
                    break;
            }

            return;
        }

        if (_viewModel.IsShortcutHelpOpen)
        {
            if (key is Key.Escape or Key.OemQuestion or Key.Divide or Key.Enter or Key.Space)
            {
                _viewModel.IsShortcutHelpOpen = false;
                markHandled();
            }
            return;
        }

        if (_viewModel.IsPrefixModeActive)
        {
            if (key is Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt)
            {
                return;
            }

            markHandled();

            switch (key)
            {
                case Key.Escape:
                case Key.B when mods == ModifierKeys.Control:
                    _viewModel.SetPrefixModeActive(false);
                    return;
                case Key.V:
                    _viewModel.ExecutePrefixCommand("splitHorizontal");
                    return;
                case Key.OemMinus or Key.Subtract:
                    _viewModel.ExecutePrefixCommand("splitVertical");
                    return;
                case Key.Left:
                    FocusSpatialDirection("left");
                    return;
                case Key.Right:
                    FocusSpatialDirection("right");
                    return;
                case Key.Up:
                    FocusSpatialDirection("up");
                    return;
                case Key.Down:
                    FocusSpatialDirection("down");
                    return;
                case Key.P:
                    _viewModel.ExecutePrefixCommand("prevTab");
                    return;
                case Key.N when mods.HasFlag(ModifierKeys.Shift):
                    _viewModel.ExecutePrefixCommand("addWorkspace");
                    return;
                case Key.N:
                    _viewModel.ExecutePrefixCommand("nextTab");
                    return;
                case Key.C:
                    _viewModel.ExecutePrefixCommand("newWork");
                    return;
                case Key.OemOpenBrackets:
                    _viewModel.ExecutePrefixCommand("prevWork");
                    return;
                case Key.OemCloseBrackets:
                    _viewModel.ExecutePrefixCommand("nextWork");
                    return;
                case Key.X:
                    _viewModel.ExecutePrefixCommand("closePane");
                    return;
                case Key.W:
                    _viewModel.ExecutePrefixCommand("navWorkspaces");
                    return;
                case Key.A:
                    _viewModel.ExecutePrefixCommand("navAgents");
                    return;
                case Key.OemQuestion or Key.Divide:
                    _viewModel.ExecutePrefixCommand("toggleHelp");
                    return;
                case Key.L when mods.HasFlag(ModifierKeys.Shift):
                    _viewModel.ExecutePrefixCommand("toggleLeftSidebar");
                    return;
                case Key.R when mods.HasFlag(ModifierKeys.Shift):
                    if (IsPluginCatalogOpen)
                    {
                        _viewModel.SetPrefixModeActive(false);
                        return;
                    }

                    _viewModel.ExecutePrefixCommand("toggleRightInspector");
                    return;
                default:
                    _viewModel.SetPrefixModeActive(false);
                    return;
            }
        }

        if (mods == ModifierKeys.Control && key == Key.B)
        {
            if (IsFocusInsideDocumentView())
            {
                return;
            }

            markHandled();
            Focus();
            _viewModel.SetPrefixModeActive(true);
        }
    }

    private bool IsFocusInsideDocumentView()
    {
        var current = Keyboard.FocusedElement as DependencyObject;
        while (current is not null)
        {
            if (current is Pylon.Views.Workspace.DocumentWorkspaceTabView { DataContext: DocumentWorkspaceTabViewModel { Document: AgentChatTabViewModel or TeamOfficeTabViewModel } })
            {
                return false;
            }

            if (current is Pylon.Views.Workspace.DocumentWorkspaceTabView
                or Pylon.Views.Workspace.CodeViewerTabView
                or Pylon.Views.Workspace.MarkdownViewerTabView
                or Pylon.Views.Workspace.GitDiffTabView)
            {
                return true;
            }

            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return _viewModel.Workspace.ActiveTab is DocumentWorkspaceTabViewModel { Document: not AgentChatTabViewModel and not TeamOfficeTabViewModel }
            or CodeViewerTabViewModel
            or MarkdownViewerTabViewModel
            or GitDiffTabViewModel;
    }

    public void BeginPrefixMode()
    {
        _viewModel.SetPrefixModeActive(true);
    }

    /// <summary>A key the page forwarded while prefix mode is on (<c>code</c> is the DOM key position, e.g. "KeyV").</summary>
    /// <returns>True while more shortcut keys are still expected, so the page keeps forwarding.</returns>
    public bool HandleForwardedShortcutKey(string code, bool shift, bool ctrl)
    {
        var mods = (shift ? ModifierKeys.Shift : ModifierKeys.None) | (ctrl ? ModifierKeys.Control : ModifierKeys.None);
        HandleShortcutKey(KeyFromDomCode(code), mods, () => { });
        return _viewModel.IsPrefixModeActive || _viewModel.IsKeyboardNavActive || _viewModel.IsShortcutHelpOpen;
    }

    private static Key KeyFromDomCode(string code) => code switch
    {
        "Escape" => Key.Escape,
        "Enter" or "NumpadEnter" => Key.Enter,
        "Space" => Key.Space,
        "Minus" => Key.OemMinus,
        "NumpadSubtract" => Key.Subtract,
        "NumpadDivide" => Key.Divide,
        "Slash" => Key.OemQuestion,
        "BracketLeft" => Key.OemOpenBrackets,
        "BracketRight" => Key.OemCloseBrackets,
        "ArrowLeft" => Key.Left,
        "ArrowRight" => Key.Right,
        "ArrowUp" => Key.Up,
        "ArrowDown" => Key.Down,
        _ when code.Length == 4 && code.StartsWith("Key", StringComparison.Ordinal) && Enum.TryParse<Key>(code[3..], out var letter) => letter,
        _ => Key.None
    };

    private void FocusSpatialDirection(string direction)
    {
        _viewModel.SetPrefixModeActive(false);

        // 1. If the active terminal tab has a pane beside the focused one in that direction, step within it first.
        if (_viewModel.Workspace.ActiveTab is TerminalTabViewModel activeTerm && activeTerm.IsInMultiPaneTab &&
            (activeTerm.FocusedPane ?? activeTerm).FindNeighborPane(direction) is { } neighborPane)
        {
            activeTerm.SetFocusedPane(neighborPane);
            neighborPane.RequestTerminalFocus();
            return;
        }

        if (_viewModel.Workspace.ActiveTab is DocumentWorkspaceTabViewModel activeChat &&
            activeChat.HasSplitPane &&
            (activeChat.FocusedPane ?? activeChat).FindNeighborPane(direction) is { } neighborChatPane)
        {
            activeChat.SetFocusedPane(neighborChatPane);
            return;
        }

        // 2. Spatial lookup across all visible unified tile leaves using their real screen bounds.
        var leaves = new List<(WorkspaceTabViewModel Tab, Rect ScreenBoundsPx)>();
        Pylon.Views.Workspace.WorkspaceTileNodeView.CollectVisibleLeafBounds(UnifiedTileHost, leaves);
        if (leaves.Count > 1 && _viewModel.Workspace.ActiveTab is { } currentTab)
        {
            var currentIdx = leaves.FindIndex(l => ReferenceEquals(l.Tab, currentTab));
            if (currentIdx >= 0)
            {
                var curRect = leaves[currentIdx].ScreenBoundsPx;
                var curCx = curRect.Left + curRect.Width / 2.0;
                var curCy = curRect.Top + curRect.Height / 2.0;

                WorkspaceTabViewModel? bestTab = null;
                var bestScore = double.MaxValue;

                for (var i = 0; i < leaves.Count; i++)
                {
                    if (i == currentIdx) continue;
                    var r = leaves[i].ScreenBoundsPx;
                    var cx = r.Left + r.Width / 2.0;
                    var cy = r.Top + r.Height / 2.0;
                    var dx = cx - curCx;
                    var dy = cy - curCy;

                    var valid = direction switch
                    {
                        "left" => dx < -10,
                        "right" => dx > 10,
                        "up" => dy < -10,
                        "down" => dy > 10,
                        _ => false
                    };

                    if (!valid) continue;

                    var primary = direction is "left" or "right" ? Math.Abs(dx) : Math.Abs(dy);
                    var secondary = direction is "left" or "right" ? Math.Abs(dy) : Math.Abs(dx);
                    var score = primary + secondary * 2.0;
                    if (score < bestScore)
                    {
                        bestScore = score;
                        bestTab = leaves[i].Tab;
                    }
                }

                if (bestTab is not null)
                {
                    _viewModel.Workspace.ActiveTab = bestTab;
                    if (bestTab is TerminalTabViewModel targetTerm)
                    {
                        (targetTerm.FocusedPane ?? targetTerm).RequestTerminalFocus();
                    }
                    return;
                }
            }
        }

        // 3. Fallback to cycling panes.
        _viewModel.ExecutePrefixCommand(direction is "left" or "up" ? "prevPane" : "nextPane");
    }

    private void OnCopyDaemonSessionKeyClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string sessionKey } && !string.IsNullOrWhiteSpace(sessionKey))
        {
            try
            {
                Clipboard.SetText(sessionKey);
                _viewModel.StatusMessage = $"데몬 세션 키 복사됨: {sessionKey}";
            }
            catch
            {
                // Ignore transient clipboard lock.
            }
        }
    }

    private async void OnKillDaemonSessionClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string sessionKey } && !string.IsNullOrWhiteSpace(sessionKey))
        {
            await _viewModel.KillDaemonSessionAsync(sessionKey);
        }
    }

    private void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainShellViewModel.IsKeyboardNavActive))
        {
            // Terminals shown while stepping must not take the keyboard, or the next arrow goes to them.
            Views.Workspace.TerminalTabView.HoldAutoFocus = _viewModel.IsKeyboardNavActive;
            if (_viewModel.IsKeyboardNavActive)
            {
                Keyboard.ClearFocus();
                Focus();
            }

            return;
        }

        if (e.PropertyName == nameof(MainShellViewModel.IsLeftSidebarVisible))
        {
            UpdateLeftSidebarVisibility();
            return;
        }

        if (e.PropertyName == nameof(MainShellViewModel.IsRightInspectorVisible))
        {
            UpdateRightInspectorVisibility();
            return;
        }

        if (e.PropertyName == nameof(MainShellViewModel.IsShortcutHelpOpen))
        {
            if (_viewModel.IsShortcutHelpOpen)
            {
                Keyboard.ClearFocus();
                Focus();
            }
            else if (_viewModel.Workspace.ActiveTab is TerminalTabViewModel activeTerm)
            {
                (activeTerm.FocusedPane ?? activeTerm).RequestTerminalFocus();
            }
            return;
        }

        if (e.PropertyName == nameof(MainShellViewModel.IsQuickNewWorkDialogOpen) && _viewModel.IsQuickNewWorkDialogOpen)
        {
            ShowOwnedModal(() => new QuickNewWorkDialogWindow(this, _viewModel), () => _viewModel.IsQuickNewWorkDialogOpen);
            return;
        }

        if (e.PropertyName == nameof(MainShellViewModel.IsSettingsDialogOpen) && _viewModel.IsSettingsDialogOpen)
        {
            ShowOwnedModal(() => new SettingsDialogWindow(this, _viewModel), () => _viewModel.IsSettingsDialogOpen);
        }
    }

    private void OnPluginSidebarPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PluginSidebarViewModel.IsCatalogOpen))
        {
            UpdateRightInspectorVisibility();
        }
    }

    // The plugin catalog covers the workspace area (the terminals are hidden while it is open), so picking a
    // project, worktree or agent from the sidebar has to close it or the terminal would never show.
    private void OnSidebarWorkspaceClicked(object? sender, object e)
    {
        if (App.PluginSidebar is { IsCatalogOpen: true } plugins)
        {
            plugins.IsCatalogOpen = false;
        }
    }

    private void OnSidebarPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LeftSidebarViewModel.IsAddGroupDialogOpen) && _viewModel.Sidebar.IsAddGroupDialogOpen)
        {
            ShowOwnedModal(() => new AddProjectGroupDialogWindow(this, _viewModel.Sidebar), () => _viewModel.Sidebar.IsAddGroupDialogOpen);
            return;
        }

        if (e.PropertyName == nameof(LeftSidebarViewModel.IsAddProjectDialogOpen) && _viewModel.Sidebar.IsAddProjectDialogOpen)
        {
            ShowOwnedModal(() => new AddProjectDialogWindow(this, _viewModel.Sidebar), () => _viewModel.Sidebar.IsAddProjectDialogOpen);
            return;
        }

        if (e.PropertyName == nameof(LeftSidebarViewModel.IsAddWorktreeDialogOpen) && _viewModel.Sidebar.IsAddWorktreeDialogOpen)
        {
            ShowOwnedModal(() => new AddWorktreeDialogWindow(this, _viewModel.Sidebar), () => _viewModel.Sidebar.IsAddWorktreeDialogOpen);
        }
    }

    private void ShowOwnedModal(Func<Window> dialogFactory, Func<bool>? isStillOpen = null)
    {
        if (_isModalDialogActive || !IsLoaded)
        {
            return;
        }

        Dispatcher.BeginInvoke(() =>
        {
            if (_isModalDialogActive || !IsLoaded)
            {
                return;
            }

            if (isStillOpen is not null && !isStillOpen())
            {
                return;
            }

            _isModalDialogActive = true;
            try
            {
                // Release Win32 focus from any WebView2 HwndHost before entering a modal Win32 loop.
                Keyboard.ClearFocus();
                FocusManager.SetFocusedElement(this, this);
                var dialog = dialogFactory();
                dialog.ShowDialog();
            }
            finally
            {
                _isModalDialogActive = false;
                if (IsLoaded)
                {
                    Activate();
                }
            }
        });
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        StopAppUpdateWatch();

        foreach (var win in _popoutWindows.Values.ToList())
        {
            try { win.Close(); } catch { }
        }
        _popoutWindows.Clear();

        PreviewKeyDown -= OnWindowPreviewKeyDown;
        Deactivated -= OnWindowDeactivated;
        _viewModel.Sidebar.PropertyChanged -= OnSidebarPropertyChanged;
        _viewModel.Sidebar.ProjectClicked -= OnSidebarWorkspaceClicked;
        _viewModel.Sidebar.WorktreeClicked -= OnSidebarWorkspaceClicked;
        _viewModel.Sidebar.AutomationClicked -= OnSidebarWorkspaceClicked;
        _viewModel.PropertyChanged -= OnShellPropertyChanged;
        if (App.PluginSidebar is { } pluginSidebar)
        {
            pluginSidebar.PropertyChanged -= OnPluginSidebarPropertyChanged;
            pluginSidebar.ConfirmInstall = null;
        }

        _viewModel.Workspace.PropertyChanged -= OnWorkspacePropertyChanged;
        _viewModel.Workspace.TileTreesChanged -= OnWorkspaceTileTreesChanged;
        foreach (var view in _areaTileHostCache.Clear())
        {
            UnifiedTileHost.Children.Remove(view);
            view.DataContext = null;
        }
        _viewModel.Shutdown();
        base.OnClosing(e);
    }

    private enum DropZone
    {
        Center,
        Left,
        Right,
        Top,
        Bottom
    }

    private DropZone ResolveDropZone(Point pos)
    {
        var width = WorkspaceContentHost.ActualWidth;
        var height = WorkspaceContentHost.ActualHeight;
        if (width <= 1 || height <= 1)
        {
            return DropZone.Center;
        }

        var xRatio = Math.Clamp(pos.X / width, 0, 1);
        var yRatio = Math.Clamp(pos.Y / height, 0, 1);

        var leftDist = xRatio;
        var rightDist = 1.0 - xRatio;
        var topDist = yRatio;
        var bottomDist = 1.0 - yRatio;
        var minDist = Math.Min(Math.Min(leftDist, rightDist), Math.Min(topDist, bottomDist));

        if (minDist > 0.28)
        {
            return DropZone.Center;
        }

        if (minDist == rightDist) return DropZone.Right;
        if (minDist == leftDist) return DropZone.Left;
        if (minDist == bottomDist) return DropZone.Bottom;
        return DropZone.Top;
    }

    internal void BeginTileDrag(
        WorkspaceTabViewModel tab,
        string? previewTitle = null,
        string? previewSubtitle = null,
        FrameworkElement? sourceElement = null)
    {
        if (_activeTileDrag is not null)
        {
            EndTileDrag(commit: false);
        }

        // Capture the actual on-screen card pixels (6:4 ratio) BEFORE detaching it from the tree.
        var ghost = new DragGhostWindow(
            string.IsNullOrWhiteSpace(previewTitle) ? tab.Title : previewTitle,
            string.IsNullOrWhiteSpace(previewSubtitle) ? tab.Subtitle : previewSubtitle,
            sourceElement);

        // Detach ONLY the grabbed single card (if it's part of a split cluster, peel off just this pane;
        // otherwise detach the whole leaf from the unified tile tree so remaining tiles expand to 100%).
        TileDetachSnapshot? snapshot = null;
        TerminalTabViewModel? detachedTermParent = null;
        DocumentWorkspaceTabViewModel? detachedDocParent = null;
        Window? sourcePopoutWindow = null;
        var detachedOri = WorkspaceSplitOrientation.Horizontal;

        if (tab is TerminalTabViewModel termPane && termPane.IsInMultiPaneTab)
        {
            var (parent, _, ori, wasRootWithChild) = termPane.DetachSelfForPopout();
            detachedTermParent = parent;
            detachedOri = ori;
            termPane.ProjectId ??= parent?.ProjectId ?? _viewModel.Workspace.ActiveProjectId;
            if (wasRootWithChild && parent is not null && _popoutWindows.TryGetValue(tab, out var popWin))
            {
                PromotePopoutWindowRoot(popWin, tab, parent);
            }
        }
        else if (tab is DocumentWorkspaceTabViewModel docPane && (docPane.IsSplitChild || docPane.HasSplitPane))
        {
            var (parent, _, ori, wasRootWithChild) = docPane.DetachSelfForPopout();
            detachedDocParent = parent;
            detachedOri = ori;
            docPane.ProjectId ??= parent?.ProjectId ?? _viewModel.Workspace.ActiveProjectId;
            if (wasRootWithChild && parent is not null && _popoutWindows.TryGetValue(tab, out var popWin))
            {
                PromotePopoutWindowRoot(popWin, tab, parent);
            }
        }
        else if (_popoutWindows.TryGetValue(tab, out var wholePopWin))
        {
            sourcePopoutWindow = wholePopWin;
            tab.ProjectId ??= _viewModel.Workspace.ActiveProjectId;
        }
        else
        {
            snapshot = _viewModel.Workspace.DetachTileForDrag(tab);
        }

        var dropPreview = new DropZonePreviewWindow();

        DragGhostWindow.GetCursorPos(out var startPt);
        _activeTileDrag = new ActiveTileDragSession
        {
            MovingTile = tab,
            DetachSnapshot = snapshot,
            DetachedTermParent = detachedTermParent,
            DetachedDocParent = detachedDocParent,
            DetachedPaneOrientation = detachedOri,
            SourcePopoutWindow = sourcePopoutWindow,
            Ghost = ghost,
            DropPreview = dropPreview,
            StartScreenPx = new Point(startPt.X, startPt.Y)
        };

        ghost.Show();
        StartDragCaptureHooks();
    }

    internal void BeginFileDrag(FileTreeNode fileNode)
    {
        if (_activeTileDrag is not null)
        {
            EndTileDrag(commit: false);
        }

        var ghost = new DragGhostWindow(fileNode.Name, fileNode.RelativePath, sourceElement: null);
        var dropPreview = new DropZonePreviewWindow();

        DragGhostWindow.GetCursorPos(out var startPt);
        _activeTileDrag = new ActiveTileDragSession
        {
            MovingFile = fileNode,
            Ghost = ghost,
            DropPreview = dropPreview,
            StartScreenPx = new Point(startPt.X, startPt.Y)
        };

        ghost.Show();
        StartDragCaptureHooks();
    }

    private void StartDragCaptureHooks()
    {
        WorkspaceContentHost.MouseMove += OnActiveTileDragMouseMove;
        WorkspaceContentHost.MouseLeftButtonUp += OnActiveTileDragMouseLeftButtonUp;
        WorkspaceContentHost.LostMouseCapture += OnActiveTileDragLostCapture;
        Mouse.Capture(WorkspaceContentHost, CaptureMode.SubTree);
    }

    private void OnActiveTileDragMouseMove(object sender, MouseEventArgs e)
    {
        var session = _activeTileDrag;
        if (session is null)
        {
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndTileDrag(commit: true);
            return;
        }

        session.Ghost.UpdatePositionFromCursor();

        if (!DragGhostWindow.GetCursorPos(out var cursorPx))
        {
            return;
        }

        if (!session.HasMoved)
        {
            var dx = Math.Abs(cursorPx.X - session.StartScreenPx.X);
            var dy = Math.Abs(cursorPx.Y - session.StartScreenPx.Y);
            if (dx < 8 && dy < 8)
            {
                return;
            }
            session.HasMoved = true;
        }

        UpdateActiveTileDragDropPreview(session, cursorPx);
    }

    private void UpdateActiveTileDragDropPreview(ActiveTileDragSession session, DragGhostWindow.NativePoint cursorPx)
    {
        var (invX, invY) = DragGhostWindow.GetDpiInverseScale(this);
        var cursorDip = new Point(cursorPx.X * invX, cursorPx.Y * invY);

        var hostTl = WorkspaceContentHost.PointToScreen(new Point(0, 0));
        var hostBr = WorkspaceContentHost.PointToScreen(new Point(WorkspaceContentHost.ActualWidth, WorkspaceContentHost.ActualHeight));
        var hostDipRect = new Rect(
            hostTl.X * invX,
            hostTl.Y * invY,
            Math.Max(1, (hostBr.X - hostTl.X) * invX),
            Math.Max(1, (hostBr.Y - hostTl.Y) * invY));

        if (!hostDipRect.Contains(cursorDip))
        {
            // When dragging a file from the file tree, also allow dropping directly into an open Document pop-out window.
            if (session.MovingFile is not null)
            {
                foreach (var (popTab, popWin) in _popoutWindows)
                {
                    if (popTab is not DocumentWorkspaceTabViewModel popDoc || !popWin.IsVisible)
                    {
                        continue;
                    }

                    var popRect = new Rect(popWin.Left + 6, popWin.Top + 36, Math.Max(1, popWin.ActualWidth - 12), Math.Max(1, popWin.ActualHeight - 42));
                    if (!popRect.Contains(cursorDip))
                    {
                        continue;
                    }

                    var pRelX = (cursorDip.X - popRect.Left) / Math.Max(1, popRect.Width);
                    var pRelY = (cursorDip.Y - popRect.Top) / Math.Max(1, popRect.Height);
                    var isBottom = pRelY >= 0.65;
                    var popZone = isBottom ? TileDropZone.Bottom : (pRelX < 0.5 ? TileDropZone.Left : TileDropZone.Right);
                    var popPreview = isBottom
                        ? new Rect(popRect.Left, popRect.Top + popRect.Height * 0.5, popRect.Width, popRect.Height * 0.5)
                        : (popZone == TileDropZone.Left
                            ? new Rect(popRect.Left, popRect.Top, popRect.Width * 0.5, popRect.Height)
                            : new Rect(popRect.Left + popRect.Width * 0.5, popRect.Top, popRect.Width * 0.5, popRect.Height));

                    session.TargetTile = null;
                    session.TargetPopoutDoc = popDoc;
                    session.TargetZone = popZone;
                    session.HasValidTarget = true;
                    session.DropPreview.ShowAtDipRect(popPreview, isBottom ? "별도 창 아래에 분할" : "별도 창에 분할 열기");
                    return;
                }
            }

            session.TargetPopoutDoc = null;
            session.HasValidTarget = false;
            session.DropPreview.Hide();
            return;
        }

        session.TargetPopoutDoc = null;

        var leaves = new List<(WorkspaceTabViewModel Content, Rect DipRect)>();
        Pylon.Views.Workspace.WorkspaceTileNodeView.CollectVisibleLeafBounds(UnifiedTileHost, leaves);

        WorkspaceTabViewModel? hitTile = null;
        var targetRect = hostDipRect;
        foreach (var (content, rect) in leaves)
        {
            if (rect.Contains(cursorDip))
            {
                hitTile = content;
                targetRect = rect;
                break;
            }
        }

        if (hitTile is null && leaves.Count == 0)
        {
            session.TargetTile = null;
            session.TargetZone = TileDropZone.Center;
            session.HasValidTarget = true;
            session.DropPreview.ShowAtDipRect(hostDipRect, "여기에 놓기");
            return;
        }

        var relX = (cursorDip.X - targetRect.Left) / Math.Max(1, targetRect.Width);
        var relY = (cursorDip.Y - targetRect.Top) / Math.Max(1, targetRect.Height);

        var distLeft = relX;
        var distRight = 1.0 - relX;
        var distTop = relY;
        var distBottom = 1.0 - relY;
        var minDist = Math.Min(Math.Min(distLeft, distRight), Math.Min(distTop, distBottom));

        TileDropZone zone;
        Rect previewRect;
        string label;
        if (minDist == distLeft)
        {
            zone = TileDropZone.Left;
            previewRect = new Rect(targetRect.Left, targetRect.Top, targetRect.Width * 0.5, targetRect.Height);
            label = "왼쪽에 배치";
        }
        else if (minDist == distRight)
        {
            zone = TileDropZone.Right;
            previewRect = new Rect(targetRect.Left + targetRect.Width * 0.5, targetRect.Top, targetRect.Width * 0.5, targetRect.Height);
            label = "오른쪽에 배치";
        }
        else if (minDist == distTop)
        {
            zone = TileDropZone.Top;
            previewRect = new Rect(targetRect.Left, targetRect.Top, targetRect.Width, targetRect.Height * 0.5);
            label = "위에 배치";
        }
        else
        {
            zone = TileDropZone.Bottom;
            previewRect = new Rect(targetRect.Left, targetRect.Top + targetRect.Height * 0.5, targetRect.Width, targetRect.Height * 0.5);
            label = "아래에 배치";
        }

        session.TargetTile = hitTile;
        session.TargetZone = zone;
        session.HasValidTarget = true;
        session.DropPreview.ShowAtDipRect(previewRect, label);
    }

    private void OnActiveTileDragMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        EndTileDrag(commit: true);
    }

    private void OnActiveTileDragLostCapture(object sender, MouseEventArgs e)
    {
        if (_activeTileDrag is not null)
        {
            EndTileDrag(commit: false);
        }
    }

    private void EndTileDrag(bool commit)
    {
        var session = _activeTileDrag;
        if (session is null)
        {
            return;
        }

        _activeTileDrag = null;
        WorkspaceContentHost.MouseMove -= OnActiveTileDragMouseMove;
        WorkspaceContentHost.MouseLeftButtonUp -= OnActiveTileDragMouseLeftButtonUp;
        WorkspaceContentHost.LostMouseCapture -= OnActiveTileDragLostCapture;
        if (Mouse.Captured == WorkspaceContentHost)
        {
            Mouse.Capture(null);
        }

        try { session.DropPreview.Close(); } catch { }
        try { session.Ghost.Close(); } catch { }

        if (session.MovingTile is not null)
        {
            if (commit && session.HasMoved && session.HasValidTarget)
            {
                if (session.SourcePopoutWindow is not null)
                {
                    _popoutWindows.Remove(session.MovingTile);
                    try
                    {
                        if (session.SourcePopoutWindow.Content is Grid g &&
                            g.Children.OfType<ContentControl>().FirstOrDefault() is { } cc)
                        {
                            cc.Content = null;
                        }
                        session.SourcePopoutWindow.Tag = "skip-dockback";
                        session.SourcePopoutWindow.Close();
                    }
                    catch
                    {
                    }
                }

                _viewModel.Workspace.RegisterDetachedTileTab(session.MovingTile);
                _viewModel.Workspace.DropTileRelativeTo(session.TargetTile, session.MovingTile, session.TargetZone);
                Activate();
            }
            else if (session.DetachedTermParent is not null && session.MovingTile is TerminalTabViewModel termReturn)
            {
                termReturn.ReattachToParentPane(session.DetachedTermParent, session.DetachedPaneOrientation);
            }
            else if (session.DetachedDocParent is not null && session.MovingTile is DocumentWorkspaceTabViewModel docReturn)
            {
                docReturn.ReattachToParentPane(session.DetachedDocParent, session.DetachedPaneOrientation);
            }
            else if (session.SourcePopoutWindow is null)
            {
                _viewModel.Workspace.RestoreDetachedTile(session.DetachSnapshot);
            }
        }
        else if (session.MovingFile is not null && commit && session.HasMoved && session.HasValidTarget)
        {
            if (session.TargetPopoutDoc is not null)
            {
                var orientation = session.TargetZone is TileDropZone.Top or TileDropZone.Bottom
                    ? WorkspaceSplitOrientation.Vertical
                    : WorkspaceSplitOrientation.Horizontal;
                session.TargetPopoutDoc.RequestDropFile(session.MovingFile, orientation);
            }
            else
            {
                _viewModel.OpenDroppedFileAtTile(session.MovingFile, session.TargetTile, session.TargetZone);
            }
        }
    }

    private bool ActivatePopoutWindow(WorkspaceTabViewModel tab, bool returnToWorkspace)
    {
        if (!_popoutWindows.TryGetValue(tab, out var window))
        {
            return false;
        }

        if (returnToWorkspace)
        {
            window.Close(); // its Closed handler docks the tile back where it was
            return true;
        }

        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }

        window.Activate();
        return true;
    }

    public void PopoutTile(WorkspaceTabViewModel tab)
    {
        if (_popoutWindows.TryGetValue(tab, out var existing))
        {
            if (existing.WindowState == WindowState.Minimized)
            {
                existing.WindowState = WindowState.Normal;
            }
            existing.Activate();
            return;
        }

        if (tab is TerminalTabViewModel poppedTerminal)
        {
            poppedTerminal.MarkExplicitlyOpened();
        }

        TerminalTabViewModel? detachedTermParent = null;
        DocumentWorkspaceTabViewModel? detachedDocParent = null;
        WorkspaceSplitOrientation detachedPaneOrientation = WorkspaceSplitOrientation.Horizontal;
        var detachedSinglePane = false;

        if (tab is TerminalTabViewModel termPane && termPane.IsInMultiPaneTab)
        {
            var (parent, _, ori, _) = termPane.DetachSelfForPopout();
            detachedTermParent = parent;
            detachedPaneOrientation = ori;
            detachedSinglePane = parent is not null;
        }
        else if (tab is DocumentWorkspaceTabViewModel docPane && (docPane.IsSplitChild || docPane.HasSplitPane))
        {
            var (parent, _, ori, _) = docPane.DetachSelfForPopout();
            detachedDocParent = parent;
            detachedPaneOrientation = ori;
            detachedSinglePane = parent is not null;
        }

        TileDetachSnapshot? wholeTileDetach = null;
        if (!detachedSinglePane)
        {
            wholeTileDetach = _viewModel.Workspace.DetachTileForDrag(tab);
        }

        var popoutTitle = tab switch
        {
            TerminalTabViewModel t => $"{t.PaneDisplayName} ({t.WorkingDirectory})",
            DocumentWorkspaceTabViewModel d => d.DocumentTitle,
            _ => tab.Title
        };

        var popout = new Wpf.Ui.Controls.FluentWindow
        {
            Title = $"{popoutTitle} — Pylon",
            Width = 960,
            Height = 660,
            MinWidth = 480,
            MinHeight = 360,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            ExtendsContentIntoTitleBar = true,
            WindowBackdropType = Wpf.Ui.Controls.WindowBackdropType.None,
            Background = (System.Windows.Media.Brush)FindResource("AppCanvasBrush"),
            Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush")
        };

        var rootGrid = new Grid();
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(36) });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var titleBar = new Wpf.Ui.Controls.TitleBar
        {
            Title = $"{popoutTitle} — 닫기 시 원래 자리로 복귀",
            Height = 36,
            ShowMaximize = true,
            ShowMinimize = false,
            ShowClose = true
        };
        Grid.SetRow(titleBar, 0);

        var contentHost = new ContentControl
        {
            Content = tab,
            Margin = new Thickness(6, 0, 6, 6)
        };
        Grid.SetRow(contentHost, 1);

        rootGrid.Children.Add(titleBar);
        rootGrid.Children.Add(contentHost);
        popout.Content = rootGrid;

        var dockedBack = false;
        void DockBack()
        {
            RemovePopoutWindowEntries(popout);
            if (dockedBack || Equals(popout.Tag, "skip-dockback"))
            {
                return;
            }

            dockedBack = true;
            var currentTab = contentHost.Content as WorkspaceTabViewModel ?? tab;
            contentHost.Content = null;

            if (ReferenceEquals(currentTab, tab))
            {
                if (detachedSinglePane && tab is TerminalTabViewModel termReturn && detachedTermParent is not null)
                {
                    termReturn.ReattachToParentPane(detachedTermParent, detachedPaneOrientation);
                }
                else if (detachedSinglePane && tab is DocumentWorkspaceTabViewModel docReturn && detachedDocParent is not null)
                {
                    docReturn.ReattachToParentPane(detachedDocParent, detachedPaneOrientation);
                }
                else if (_viewModel.Workspace.Tabs.Contains(tab))
                {
                    if (wholeTileDetach is not null)
                    {
                        _viewModel.Workspace.RestoreDetachedTile(wholeTileDetach);
                    }
                    else
                    {
                        _viewModel.Workspace.DropTileRelativeTo(null, tab, TileDropZone.Right);
                    }
                }
            }
            else if (_viewModel.Workspace.Tabs.Contains(currentTab))
            {
                _viewModel.Workspace.DropTileRelativeTo(null, currentTab, TileDropZone.Right);
            }

            if (IsLoaded)
            {
                Activate();
            }
        }

        popout.Closed += (_, _) => DockBack();

        _popoutWindows[tab] = popout;
        popout.Show();
    }

    private void RemovePopoutWindowEntries(Window popWin)
    {
        List<WorkspaceTabViewModel>? keysToRemove = null;
        foreach (var pair in _popoutWindows)
        {
            if (ReferenceEquals(pair.Value, popWin))
            {
                keysToRemove ??= new List<WorkspaceTabViewModel>();
                keysToRemove.Add(pair.Key);
            }
        }

        if (keysToRemove is not null)
        {
            foreach (var key in keysToRemove)
            {
                _popoutWindows.Remove(key);
            }
        }
    }

    private void PromotePopoutWindowRoot(Window popWin, WorkspaceTabViewModel oldRoot, WorkspaceTabViewModel newRoot)
    {
        _popoutWindows.Remove(oldRoot);
        _popoutWindows[newRoot] = popWin;
        if (popWin.Content is Grid g &&
            g.Children.OfType<ContentControl>().FirstOrDefault() is { } cc)
        {
            cc.Content = newRoot;
        }
    }

    private void OnWorkspaceContentDragOver(object sender, DragEventArgs e)
    {
        var isTabDrag = e.Data.GetDataPresent(TabDragFormat);
        var isFileDrag = e.Data.GetDataPresent(Pylon.Views.Workspace.DocumentWorkspaceTabView.FileTreeNodeDragFormat)
            && e.Data.GetData(Pylon.Views.Workspace.DocumentWorkspaceTabView.FileTreeNodeDragFormat) is FileTreeNode { IsDirectory: false };

        if (!isTabDrag && !isFileDrag)
        {
            e.Effects = DragDropEffects.None;
            return;
        }

        e.Effects = isFileDrag ? DragDropEffects.Copy : DragDropEffects.Move;
        e.Handled = true;

        var zone = ResolveDropZone(e.GetPosition(WorkspaceContentHost));
        TabDropPreviewOverlay.Visibility = Visibility.Visible;

        switch (zone)
        {
            case DropZone.Right:
                Grid.SetRow(DropPreviewBox, 0);
                Grid.SetRowSpan(DropPreviewBox, 2);
                Grid.SetColumn(DropPreviewBox, 1);
                Grid.SetColumnSpan(DropPreviewBox, 1);
                DropPreviewLabel.Text = "오른쪽에 분할 열기";
                break;
            case DropZone.Left:
                Grid.SetRow(DropPreviewBox, 0);
                Grid.SetRowSpan(DropPreviewBox, 2);
                Grid.SetColumn(DropPreviewBox, 0);
                Grid.SetColumnSpan(DropPreviewBox, 1);
                DropPreviewLabel.Text = "왼쪽에 분할 열기";
                break;
            case DropZone.Bottom:
                Grid.SetRow(DropPreviewBox, 1);
                Grid.SetRowSpan(DropPreviewBox, 1);
                Grid.SetColumn(DropPreviewBox, 0);
                Grid.SetColumnSpan(DropPreviewBox, 2);
                DropPreviewLabel.Text = "아래쪽에 분할 열기";
                break;
            case DropZone.Top:
                Grid.SetRow(DropPreviewBox, 0);
                Grid.SetRowSpan(DropPreviewBox, 1);
                Grid.SetColumn(DropPreviewBox, 0);
                Grid.SetColumnSpan(DropPreviewBox, 2);
                DropPreviewLabel.Text = "위쪽에 분할 열기";
                break;
            default:
                Grid.SetRow(DropPreviewBox, 0);
                Grid.SetRowSpan(DropPreviewBox, 2);
                Grid.SetColumn(DropPreviewBox, 0);
                Grid.SetColumnSpan(DropPreviewBox, 2);
                DropPreviewLabel.Text = "전체 화면으로 고정 열기";
                break;
        }
    }

    private void OnWorkspaceContentDragLeave(object sender, DragEventArgs e)
    {
        HideDropPreview();
    }

    private void OnWorkspaceContentDrop(object sender, DragEventArgs e)
    {
        HideDropPreview();

        if (e.Data.GetDataPresent(Pylon.Views.Workspace.DocumentWorkspaceTabView.FileTreeNodeDragFormat) &&
            e.Data.GetData(Pylon.Views.Workspace.DocumentWorkspaceTabView.FileTreeNodeDragFormat) is FileTreeNode { IsDirectory: false } draggedFile)
        {
            var fileZone = ResolveDropZone(e.GetPosition(WorkspaceContentHost));
            var orientation = fileZone is DropZone.Bottom or DropZone.Top
                ? WorkspaceSplitOrientation.Vertical
                : WorkspaceSplitOrientation.Horizontal;
            var placeOnRight = fileZone is not (DropZone.Left or DropZone.Top);
            _viewModel.OpenDroppedFileInWorkspace(draggedFile, orientation, placeOnRight);
            e.Handled = true;
            return;
        }

        if (!e.Data.GetDataPresent(TabDragFormat) ||
            e.Data.GetData(TabDragFormat) is not WorkspaceTabViewModel draggedTab)
        {
            return;
        }

        var zone = ResolveDropZone(e.GetPosition(WorkspaceContentHost));
        switch (zone)
        {
            case DropZone.Right:
                _viewModel.Workspace.OpenInSplitPane(draggedTab, placeOnRight: true, WorkspaceSplitOrientation.Horizontal);
                break;
            case DropZone.Left:
                _viewModel.Workspace.OpenInSplitPane(draggedTab, placeOnRight: false, WorkspaceSplitOrientation.Horizontal);
                break;
            case DropZone.Bottom:
                _viewModel.Workspace.OpenInSplitPane(draggedTab, placeOnRight: true, WorkspaceSplitOrientation.Vertical);
                break;
            case DropZone.Top:
                _viewModel.Workspace.OpenInSplitPane(draggedTab, placeOnRight: false, WorkspaceSplitOrientation.Vertical);
                break;
            default:
                _viewModel.Workspace.PinTab(draggedTab);
                _viewModel.Workspace.CloseSplitPane();
                _viewModel.Workspace.ActiveTab = draggedTab;
                break;
        }

        e.Handled = true;
    }

    private void HideDropPreview()
    {
        TabDropPreviewOverlay.Visibility = Visibility.Collapsed;
    }
}
