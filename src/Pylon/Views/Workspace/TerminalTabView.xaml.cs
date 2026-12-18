using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Pylon.Adapters;
using Pylon.Core.Domain;
using Pylon.Core.ViewModels.Features.Workspace;
using Microsoft.Web.WebView2.Core;

namespace Pylon.Views.Workspace;

public partial class TerminalTabView : UserControl
{
    private const string VirtualHostName = "xterm.pylon.local";

    /// <summary>Set while the window walks workspaces / agents with the arrow keys (Ctrl+B w / a).</summary>
    public static bool HoldAutoFocus { get; set; }
    private const int OutputFlushIntervalMs = 20;

    private readonly object _outputBatchSync = new();
    private readonly StringBuilder _outputBatchBuffer = new();
    private bool _outputFlushScheduled;

    private TerminalTabViewModel? _boundVm;
    private bool _isInitializing;
    private bool _isWebViewReady;
    private bool _isTerminalReady;
    private bool _isDisposed;
    private int _lastFitCols;
    private int _lastFitRows;
    private Point _headerDragStartPoint;
    private bool _isHeaderDragPending;

    public TerminalTabView()
    {
        InitializeComponent();
        TerminalWebView.DefaultBackgroundColor = GetCurrentCanvasColor();

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += OnIsVisibleChanged;
        DataContextChanged += OnDataContextChanged;
        PrimaryTerminalHost.SizeChanged += OnPrimaryHostSizeChanged;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        AttachViewModel(DataContext as TerminalTabViewModel);
        SubscribeTheme();
        ApplyEstimatedSizeBeforeReady();

        if (IsVisible)
        {
            await EnsureInitializedAsync();
        }
    }

    private void OnPrimaryHostSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isDisposed || !IsVisible)
        {
            return;
        }

        if (!_isTerminalReady)
        {
            ApplyEstimatedSizeBeforeReady();
            return;
        }

        PostFitMessage(force: false);
    }

    private void ApplyEstimatedSizeBeforeReady()
    {
        if (_boundVm is null || _isTerminalReady || _isDisposed)
        {
            return;
        }

        var width = PrimaryTerminalHost.ActualWidth;
        var height = PrimaryTerminalHost.ActualHeight;
        if (width < 80 || height < 40)
        {
            return;
        }

        // Approximate xterm cell size for 13px monospace (lineHeight 1.2) minus pane header (26px) and padding/scrollbar.
        const double approxCharWidth = 7.85;
        const double approxLineHeight = 16.0;
        var usableWidth = Math.Max(0, width - 30);
        var usableHeight = Math.Max(0, height - 44);
        var estimatedCols = Math.Clamp((int)Math.Floor(usableWidth / approxCharWidth), 20, 500);
        var estimatedRows = Math.Clamp((int)Math.Floor(usableHeight / approxLineHeight), 5, 200);

        _boundVm.ResizeTerminal(estimatedCols, estimatedRows);
    }

    private void OnPaneHeaderMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        _boundVm?.NotifyPaneFocused();

        if (e.ClickCount == 2 && _boundVm is not null)
        {
            _isHeaderDragPending = false;
            if (Window.GetWindow(this) is Pylon.Windows.MainWindow mainWindow)
            {
                mainWindow.PopoutTile(_boundVm);
                e.Handled = true;
                return;
            }
        }

        _headerDragStartPoint = e.GetPosition(this);
        _isHeaderDragPending = true;
        e.Handled = true;
    }

    private void OnPaneHeaderMouseUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_isHeaderDragPending)
        {
            _isHeaderDragPending = false;
            if (_isTerminalReady && !_isDisposed)
            {
                PostControlMessage("focus");
                TerminalWebView.Focus();
            }
        }
    }

    private void OnPaneHeaderMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isHeaderDragPending || e.LeftButton != System.Windows.Input.MouseButtonState.Pressed || _boundVm is null)
        {
            _isHeaderDragPending = false;
            return;
        }

        var pos = e.GetPosition(this);
        if (Math.Abs(pos.X - _headerDragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - _headerDragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        _isHeaderDragPending = false;
        var mainWindow = (Window.GetWindow(this) as Pylon.Windows.MainWindow)
            ?? (Application.Current?.MainWindow as Pylon.Windows.MainWindow);
        if (mainWindow is not null)
        {
            mainWindow.BeginTileDrag(
                _boundVm,
                _boundVm.PaneDisplayName,
                _boundVm.WorkingDirectory,
                sourceElement: PrimaryTerminalHost);
        }
        else
        {
            var data = new DataObject(Pylon.Windows.MainWindow.TabDragFormat, _boundVm.RootTab);
            DragDrop.DoDragDrop(this, data, DragDropEffects.Move);
        }
    }

    private async void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_isDisposed)
        {
            return;
        }

        if (IsVisible)
        {
            if (!_isWebViewReady)
            {
                await EnsureInitializedAsync();
                return;
            }

            if (_isTerminalReady)
            {
                _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
                {
                    if (!_isDisposed && IsVisible && _isTerminalReady)
                    {
                        PostFitMessage(force: true);
                        if (!HoldAutoFocus)
                        {
                            PostControlMessage("focus");
                            TerminalWebView.Focus();
                        }
                    }
                });
            }
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        // Note: With the non-destructive tab host, Unloaded fires ONLY when this tab is actually closed or window shuts down.
        _isDisposed = true;
        DetachViewModel();

        if (App.ThemeService is not null)
        {
            App.ThemeService.ThemeChanged -= OnThemeChanged;
        }

        try
        {
            if (TerminalWebView.CoreWebView2 is not null)
            {
                TerminalWebView.CoreWebView2.WebMessageReceived -= OnWebMessageReceived;
                TerminalWebView.CoreWebView2.NewWindowRequested -= OnNewWindowRequested;
            }

            TerminalWebView.Dispose();
        }
        catch
        {
            // Ignore shutdown disposal races.
        }
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        AttachViewModel(e.NewValue as TerminalTabViewModel);
    }

    private async Task EnsureInitializedAsync()
    {
        if (_isWebViewReady || _isInitializing || _isDisposed)
        {
            return;
        }

        _isInitializing = true;
        try
        {
            var xtermDir = Path.Combine(AppContext.BaseDirectory, "Assets", "xterm");
            var htmlFile = Path.Combine(xtermDir, "terminal.html");
            if (!File.Exists(htmlFile))
            {
                ShowFallback($"로컬 xterm.js 리소스를 찾을 수 없습니다: {htmlFile}");
                return;
            }

            await App.WebViewEnvironment.InitializeWebViewAsync(TerminalWebView, GetCurrentCanvasColor());
            if (_isDisposed || TerminalWebView.CoreWebView2 is null)
            {
                return;
            }

            // Keep browser shortcuts (Escape/Stop, Ctrl+W, Ctrl+R, F5, etc.) from intercepting terminal keys.
            TerminalWebView.CoreWebView2.Settings.AreBrowserAcceleratorKeysEnabled = false;

            TerminalWebView.CoreWebView2.SetVirtualHostNameToFolderMapping(
                VirtualHostName,
                xtermDir,
                CoreWebView2HostResourceAccessKind.Allow);

            TerminalWebView.CoreWebView2.WebMessageReceived += OnWebMessageReceived;
            TerminalWebView.CoreWebView2.NewWindowRequested += OnNewWindowRequested;

            var themeParam = App.ThemeService?.CurrentTheme == AppThemeMode.Light ? "light" : "dark";
            // The ConPTY build, not the OS build: with the bundled OpenConsole even Windows 10 behaves like Windows 11
            // (xterm.js reflow, win32-input-mode Shift+Enter).
            var conptyBuild = Pylon.Core.Services.ConPtyApi.EffectiveBuild;
            var canClose = _boundVm?.CanCloseSelf == true ? 1 : 0;
            TerminalWebView.CoreWebView2.Navigate($"https://{VirtualHostName}/terminal.html?theme={themeParam}&conptyBuild={conptyBuild}&canClose={canClose}");
            _isWebViewReady = true;
        }
        catch (Exception ex)
        {
            ShowFallback($"터미널 WebView2 초기화 오류: {ex.Message}");
        }
        finally
        {
            _isInitializing = false;
        }
    }

    private void SubscribeTheme()
    {
        if (App.ThemeService is null)
        {
            return;
        }

        App.ThemeService.ThemeChanged -= OnThemeChanged;
        App.ThemeService.ThemeChanged += OnThemeChanged;
    }

    private void OnThemeChanged(object? sender, AppThemeMode mode)
    {
        if (_isDisposed)
        {
            return;
        }

        Dispatcher.InvokeAsync(() =>
        {
            if (_isDisposed)
            {
                return;
            }

            TerminalWebView.DefaultBackgroundColor = GetCurrentCanvasColor();
            if (_isTerminalReady && TerminalWebView.CoreWebView2 is not null)
            {
                var themeName = mode == AppThemeMode.Light ? "light" : "dark";
                var payload = JsonSerializer.Serialize(new { type = "theme", mode = themeName });
                TerminalWebView.CoreWebView2.PostWebMessageAsJson(payload);
            }
        });
    }

    private void AttachViewModel(TerminalTabViewModel? vm)
    {
        if (ReferenceEquals(_boundVm, vm))
        {
            return;
        }

        var hadPreviousVm = _boundVm is not null;
        DetachViewModel();
        _boundVm = vm;
        if (_boundVm is not null)
        {
            _boundVm.OutputChunkReceived += OnOutputChunkReceived;
            _boundVm.PropertyChanged += OnBoundVmPropertyChanged;
            _boundVm.FocusTerminalRequested += OnFocusTerminalRequested;
            UpdateInTabSplitLayout();
            if (_isTerminalReady)
            {
                if (hadPreviousVm)
                {
                    PostControlMessage("reset");
                    if (_lastFitCols > 0 && _lastFitRows > 0)
                    {
                        _boundVm.ResizeTerminal(_lastFitCols, _lastFitRows);
                    }
                }

                PushPaneState();
                FlushInitialOutput();
            }

            if (_boundVm.ConsumePendingFocusRequest())
            {
                OnFocusTerminalRequested(_boundVm, EventArgs.Empty);
            }
        }
    }

    private void DetachViewModel()
    {
        lock (_outputBatchSync)
        {
            _outputBatchBuffer.Clear();
            _outputFlushScheduled = false;
        }

        if (_boundVm is not null)
        {
            _boundVm.OutputChunkReceived -= OnOutputChunkReceived;
            _boundVm.PropertyChanged -= OnBoundVmPropertyChanged;
            _boundVm.FocusTerminalRequested -= OnFocusTerminalRequested;
            _boundVm.DetachRenderer();
            _boundVm = null;
        }
    }

    private void OnFocusTerminalRequested(object? sender, EventArgs e)
    {
        if (_isDisposed || HoldAutoFocus)
        {
            return;
        }

        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
        {
            if (_isDisposed || !IsVisible || HoldAutoFocus)
            {
                return;
            }

            TerminalWebView.Focus();
            if (_isTerminalReady)
            {
                PostControlMessage("focus");
            }
        });
    }

    private void OnBoundVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TerminalTabViewModel.HasSplitPane) or nameof(TerminalTabViewModel.SplitPaneOrientation))
        {
            Dispatcher.Invoke(UpdateInTabSplitLayout);
        }
        else if (e.PropertyName is nameof(TerminalTabViewModel.CanCloseSelf) or nameof(TerminalTabViewModel.ActiveAgentType))
        {
            Dispatcher.Invoke(PushPaneState);
        }
    }

    private void UpdateInTabSplitLayout()
    {
        if (_boundVm is null || !_boundVm.HasSplitPane)
        {
            Grid.SetRow(PrimaryTerminalHost, 0);
            Grid.SetRowSpan(PrimaryTerminalHost, 3);
            Grid.SetColumn(PrimaryTerminalHost, 0);
            Grid.SetColumnSpan(PrimaryTerminalHost, 3);

            PrimaryTerminalCol.Width = new GridLength(1, GridUnitType.Star);
            SplitTerminalCol.Width = new GridLength(0);
            PrimaryTerminalRow.Height = new GridLength(1, GridUnitType.Star);
            SplitTerminalRow.Height = new GridLength(0);

            TerminalVerticalSplitter.Visibility = Visibility.Collapsed;
            TerminalHorizontalSplitter.Visibility = Visibility.Collapsed;
            SplitTerminalContainer.Visibility = Visibility.Collapsed;
            ScheduleFitAfterLayout();
            return;
        }

        SplitTerminalContainer.Visibility = Visibility.Visible;

        if (_boundVm.SplitPaneOrientation == WorkspaceSplitOrientation.Vertical)
        {
            Grid.SetRow(PrimaryTerminalHost, 0);
            Grid.SetRowSpan(PrimaryTerminalHost, 1);
            Grid.SetColumn(PrimaryTerminalHost, 0);
            Grid.SetColumnSpan(PrimaryTerminalHost, 3);

            Grid.SetRow(SplitTerminalContainer, 2);
            Grid.SetRowSpan(SplitTerminalContainer, 1);
            Grid.SetColumn(SplitTerminalContainer, 0);
            Grid.SetColumnSpan(SplitTerminalContainer, 3);

            PrimaryTerminalCol.Width = new GridLength(1, GridUnitType.Star);
            SplitTerminalCol.Width = new GridLength(0);
            PrimaryTerminalRow.Height = new GridLength(1, GridUnitType.Star);
            SplitTerminalRow.Height = new GridLength(1, GridUnitType.Star);

            TerminalVerticalSplitter.Visibility = Visibility.Collapsed;
            TerminalHorizontalSplitter.Visibility = Visibility.Visible;
        }
        else
        {
            Grid.SetRow(PrimaryTerminalHost, 0);
            Grid.SetRowSpan(PrimaryTerminalHost, 3);
            Grid.SetColumn(PrimaryTerminalHost, 0);
            Grid.SetColumnSpan(PrimaryTerminalHost, 1);

            Grid.SetRow(SplitTerminalContainer, 0);
            Grid.SetRowSpan(SplitTerminalContainer, 3);
            Grid.SetColumn(SplitTerminalContainer, 2);
            Grid.SetColumnSpan(SplitTerminalContainer, 1);

            PrimaryTerminalCol.Width = new GridLength(1, GridUnitType.Star);
            SplitTerminalCol.Width = new GridLength(1, GridUnitType.Star);
            PrimaryTerminalRow.Height = new GridLength(1, GridUnitType.Star);
            SplitTerminalRow.Height = new GridLength(0);

            TerminalVerticalSplitter.Visibility = Visibility.Visible;
            TerminalHorizontalSplitter.Visibility = Visibility.Collapsed;
        }

        ScheduleFitAfterLayout();
    }

    private void ScheduleFitAfterLayout()
    {
        if (_isDisposed || !IsVisible)
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
        {
            if (_isDisposed || !IsVisible)
            {
                return;
            }

            if (_isTerminalReady)
            {
                PostFitMessage(force: true);
            }
            else
            {
                ApplyEstimatedSizeBeforeReady();
            }
        });
    }

    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        OpenTerminalLink(e.Uri);
    }

    private void OpenTerminalLink(string? target)
    {
        // Ctrl+click: web URLs -> default browser; files -> a Pylon tab; folders -> shell.
        if (_boundVm is not null && Adapters.LinkLauncher.ResolveExistingFile(target, _boundVm.WorkingDirectory) is { } filePath)
        {
            _boundVm.RequestOpenFileInPylon(filePath);
        }
        else
        {
            Adapters.LinkLauncher.Open(target, _boundVm?.WorkingDirectory);
        }
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (_isDisposed)
        {
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeProp))
            {
                return;
            }

            var type = typeProp.GetString();
            if (string.Equals(type, "screenClick", StringComparison.Ordinal))
            {
                if (root.TryGetProperty("row", out var rowProp) && root.TryGetProperty("col", out var colProp))
                {
                    _boundVm?.HandleScreenClick(rowProp.GetInt32(), colProp.GetInt32());
                }

                return;
            }

            if (string.Equals(type, "openLink", StringComparison.Ordinal))
            {
                var target = root.TryGetProperty("target", out var targetProp) ? targetProp.GetString() : null;
                OpenTerminalLink(target);
                return;
            }

            if (string.Equals(type, "input", StringComparison.Ordinal))
            {
                var data = root.TryGetProperty("data", out var dataProp) ? dataProp.GetString() : null;
                if (!string.IsNullOrEmpty(data) && _boundVm is not null)
                {
                    _ = _boundVm.SendRawInputAsync(data);
                }

                return;
            }

            if (string.Equals(type, "copy", StringComparison.Ordinal))
            {
                var text = root.TryGetProperty("text", out var textProp) ? textProp.GetString() : null;
                if (!string.IsNullOrEmpty(text))
                {
                    try
                    {
                        Clipboard.SetText(text);
                    }
                    catch
                    {
                        // Ignore transient Win32 clipboard lock errors.
                    }
                }

                return;
            }

            if (string.Equals(type, "pasteRequest", StringComparison.Ordinal))
            {
                try
                {
                    if (Clipboard.ContainsText())
                    {
                        var text = Clipboard.GetText();
                        if (!string.IsNullOrEmpty(text) && TerminalWebView.CoreWebView2 is not null)
                        {
                            var payload = JsonSerializer.Serialize(new { type = "paste", text });
                            TerminalWebView.CoreWebView2.PostWebMessageAsJson(payload);
                        }
                    }
                }
                catch
                {
                    // Ignore transient Win32 clipboard lock errors.
                }

                return;
            }

            if (string.Equals(type, "focus", StringComparison.Ordinal))
            {
                _boundVm?.NotifyPaneFocused();
                return;
            }

            if (string.Equals(type, "splitHorizontal", StringComparison.Ordinal))
            {
                _boundVm?.SplitHorizontalCommand.Execute(null);
                return;
            }

            if (string.Equals(type, "splitVertical", StringComparison.Ordinal))
            {
                _boundVm?.SplitVerticalCommand.Execute(null);
                return;
            }

            if (string.Equals(type, "closePane", StringComparison.Ordinal))
            {
                _boundVm?.CloseCurrentPaneCommand.Execute(null);
                return;
            }

            if (string.Equals(type, "navigate", StringComparison.Ordinal))
            {
                var dir = root.TryGetProperty("direction", out var dirProp) ? dirProp.GetString() : "next";
                _boundVm?.FocusRelativePane(string.Equals(dir, "prev", StringComparison.OrdinalIgnoreCase) ? -1 : 1);
                return;
            }

            if (string.Equals(type, "navigateTab", StringComparison.Ordinal))
            {
                var dir = root.TryGetProperty("direction", out var dirProp) ? dirProp.GetString() : "next";
                _boundVm?.RequestTabNavigation(string.Equals(dir, "prev", StringComparison.OrdinalIgnoreCase) ? "prevTab" : "nextTab");
                return;
            }

            if (string.Equals(type, "shellAction", StringComparison.Ordinal))
            {
                var action = root.TryGetProperty("action", out var actionProp) ? actionProp.GetString() : null;
                if (!string.IsNullOrWhiteSpace(action))
                {
                    _boundVm?.RequestTabNavigation(action);
                }
                return;
            }

            if (string.Equals(type, "resize", StringComparison.Ordinal))
            {
                var cols = root.TryGetProperty("cols", out var colsProp) ? colsProp.GetInt32() : 120;
                var rows = root.TryGetProperty("rows", out var rowsProp) ? rowsProp.GetInt32() : 30;
                _lastFitCols = cols;
                _lastFitRows = rows;
                _boundVm?.ResizeTerminal(cols, rows);
                return;
            }

            if (string.Equals(type, "ready", StringComparison.Ordinal))
            {
                var cols = root.TryGetProperty("cols", out var colsProp) ? colsProp.GetInt32() : 120;
                var rows = root.TryGetProperty("rows", out var rowsProp) ? rowsProp.GetInt32() : 30;
                _lastFitCols = cols;
                _lastFitRows = rows;
                _isTerminalReady = true;

                _boundVm?.ResizeTerminal(cols, rows);
                PushCurrentTheme();
                PushPaneState();
                FlushInitialOutput();
                _ = NudgeInitialAgentResizeAsync();

                if (IsVisible && !HoldAutoFocus)
                {
                    PostControlMessage("focus");
                    TerminalWebView.Focus();
                }
            }
        }
        catch
        {
            // Ignore malformed transient messages.
        }
    }

    private async Task NudgeInitialAgentResizeAsync()
    {
        try
        {
            await Task.Delay(220);
            if (_isDisposed || !_isTerminalReady || _boundVm is null)
            {
                return;
            }

            // Use the latest settled viewport dimensions (not stale early ready dims) without
            // shrinking ConPTY independently of xterm.js, which desyncs their column counts.
            var cols = _lastFitCols > 0 ? _lastFitCols : 120;
            var rows = _lastFitRows > 0 ? _lastFitRows : 30;
            _boundVm.ResizeTerminal(cols, rows);
            await Dispatcher.InvokeAsync(() =>
            {
                if (!_isDisposed && _isTerminalReady)
                {
                    PostFitMessage(force: true);
                }
            });
        }
        catch
        {
            // Ignore if view disposed during startup nudge.
        }
    }

    private void FlushInitialOutput()
    {
        if (_boundVm is null || !_isTerminalReady || _isDisposed)
        {
            return;
        }

        var vm = _boundVm;
        var (initial, isReattach) = vm.AttachRendererAndTakeInitialOutputWithState();
        if (!string.IsNullOrEmpty(initial))
        {
            PostOutputToTerminal(initial);
        }

        // On genuine reattach (e.g. popout/dock, split layout rebuild, or LRU eviction) with a live agent TUI,
        // nudge ConPTY by 1 column and back so fullscreen TUIs perform a clean repaint at exact viewport dims.
        if (isReattach && vm.ActiveAgentType.HasValue)
        {
            _ = NudgeAgentRedrawOnReattachAsync(vm);
        }
    }

    private async Task NudgeAgentRedrawOnReattachAsync(TerminalTabViewModel targetVm)
    {
        try
        {
            await Task.Delay(120);
            if (_isDisposed || !_isTerminalReady || !ReferenceEquals(_boundVm, targetVm))
            {
                return;
            }

            var cols = _lastFitCols;
            var rows = _lastFitRows;
            if (cols <= 21 || rows < 5)
            {
                return;
            }

            targetVm.ResizeTerminal(cols - 1, rows);
            await Task.Delay(40);
            if (_isDisposed || !_isTerminalReady || !ReferenceEquals(_boundVm, targetVm))
            {
                return;
            }

            var settledCols = _lastFitCols > 0 ? _lastFitCols : cols;
            var settledRows = _lastFitRows > 0 ? _lastFitRows : rows;
            targetVm.ResizeTerminal(settledCols, settledRows);
        }
        catch
        {
            // Ignore races during rapid tab close or view disposal.
        }
    }

    private void OnOutputChunkReceived(object? sender, string chunk)
    {
        if (_isDisposed || !_isTerminalReady || string.IsNullOrEmpty(chunk))
        {
            return;
        }

        var shouldSchedule = false;
        lock (_outputBatchSync)
        {
            _outputBatchBuffer.Append(chunk);
            if (!_outputFlushScheduled)
            {
                _outputFlushScheduled = true;
                shouldSchedule = true;
            }
        }

        if (shouldSchedule)
        {
            _ = FlushOutputBatchAfterDelayAsync();
        }
    }

    private async Task FlushOutputBatchAfterDelayAsync()
    {
        try
        {
            await Task.Delay(OutputFlushIntervalMs).ConfigureAwait(false);
        }
        catch
        {
            return;
        }

        if (_isDisposed)
        {
            return;
        }

        await Dispatcher.InvokeAsync(FlushBufferedOutput);
    }

    private void FlushBufferedOutput()
    {
        string? batch = null;
        lock (_outputBatchSync)
        {
            _outputFlushScheduled = false;
            if (_outputBatchBuffer.Length > 0)
            {
                batch = _outputBatchBuffer.ToString();
                _outputBatchBuffer.Clear();
            }
        }

        if (!string.IsNullOrEmpty(batch))
        {
            PostOutputToTerminal(batch);
        }
    }

    private void PostOutputToTerminal(string data)
    {
        if (_isDisposed || TerminalWebView.CoreWebView2 is null)
        {
            return;
        }

        try
        {
            var payload = JsonSerializer.Serialize(new { type = "output", data });
            TerminalWebView.CoreWebView2.PostWebMessageAsJson(payload);
        }
        catch
        {
            // Ignore transient shutdown races.
        }
    }

    private void PushCurrentTheme()
    {
        if (_isDisposed || TerminalWebView.CoreWebView2 is null)
        {
            return;
        }

        var themeName = App.ThemeService?.CurrentTheme == AppThemeMode.Light ? "light" : "dark";
        var payload = JsonSerializer.Serialize(new { type = "theme", mode = themeName });
        TerminalWebView.CoreWebView2.PostWebMessageAsJson(payload);
    }

    private void PushPaneState()
    {
        if (_isDisposed || !_isTerminalReady || TerminalWebView.CoreWebView2 is null)
        {
            return;
        }

        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                type = "paneState",
                canClose = _boundVm?.CanCloseSelf == true,
                agentActive = Pylon.Core.Terminal.TerminalKeys.UsesEscEnter(_boundVm?.ActiveAgentType)
            });
            TerminalWebView.CoreWebView2.PostWebMessageAsJson(payload);
        }
        catch
        {
            // Ignore transient shutdown races.
        }
    }

    private void PostFitMessage(bool force)
    {
        if (_isDisposed || !_isTerminalReady || TerminalWebView.CoreWebView2 is null)
        {
            return;
        }

        try
        {
            var payload = JsonSerializer.Serialize(new { type = "fit", force });
            TerminalWebView.CoreWebView2.PostWebMessageAsJson(payload);
        }
        catch
        {
            // Ignore transient shutdown races.
        }
    }

    private void PostControlMessage(string type)
    {
        if (_isDisposed || TerminalWebView.CoreWebView2 is null)
        {
            return;
        }

        try
        {
            var payload = JsonSerializer.Serialize(new { type });
            TerminalWebView.CoreWebView2.PostWebMessageAsJson(payload);
        }
        catch
        {
            // Ignore transient shutdown races.
        }
    }

    private void ShowFallback(string message)
    {
        FallbackText.Text = message;
        FallbackBanner.Visibility = Visibility.Visible;
    }

    private static System.Drawing.Color GetCurrentCanvasColor()
    {
        return App.ThemeAdapter?.CurrentCanvasDrawingColor ?? WpfThemeAdapter.DarkCanvasDrawingColor;
    }
}
