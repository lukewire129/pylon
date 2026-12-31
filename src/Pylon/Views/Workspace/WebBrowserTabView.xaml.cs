using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Pylon.Adapters;
using Pylon.Core.Domain;
using Pylon.Core.ViewModels.Features.Workspace;

namespace Pylon.Views.Workspace;

public partial class WebBrowserTabView : UserControl
{
    private const long MaxInMemoryAssetBytes = 20L * 1024 * 1024;
    private sealed record VirtualHostMapping(string MappedRoot, string? PrimaryFileDir);

    private readonly DispatcherTimer _previewDebounceTimer;
    private readonly WebView2CornerClipper _cornerClipper;
    private readonly Dictionary<string, VirtualHostMapping> _mappedHosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _registeredFilterHosts = new(StringComparer.OrdinalIgnoreCase);
    private WebBrowserTabViewModel? _boundVm;
    private bool _hasInitialEditorSync;
    private bool _isInitializing;
    private bool _isWebViewInitialized;
    private bool _isSyncingEditorText;
    private bool _isDisposed;
    private bool _isShowingStartPage;
    private string? _lastNavigatedTarget;
    private bool _hasPendingPreviewUpdate;
    private bool _hasPendingThemeUpdate;
    private string? _pendingNavigateTarget;
    private int _htmlNavigateGeneration;
    private (string FilePath, double X, double Y)? _pendingScrollRestore;

    private bool ShouldShowWebView => !_isDisposed && IsLoaded && IsVisible && (_boundVm?.ShowPreview ?? true);

    private void RunOnUi(Action action)
    {
        if (_isDisposed)
        {
            return;
        }

        if (Dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            _ = Dispatcher.BeginInvoke(action);
        }
    }

    public WebBrowserTabView()
    {
        InitializeComponent();
        BrowserWebView.DefaultBackgroundColor = GetCurrentCanvasColor();
        _cornerClipper = new WebView2CornerClipper(BrowserWebView);

        _previewDebounceTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(220)
        };
        _previewDebounceTimer.Tick += OnPreviewDebounceTick;

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += OnIsVisibleChanged;
        DataContextChanged += OnDataContextChanged;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_isDisposed)
        {
            return;
        }

        AttachViewModel(DataContext as WebBrowserTabViewModel);
        if (App.ThemeService is not null)
        {
            App.ThemeService.ThemeChanged -= OnThemeChanged;
            App.ThemeService.ThemeChanged += OnThemeChanged;
        }

        SyncEditorFromViewModel();
        ApplyViewModeLayout();
        ApplyEditorTheme();

        if (!ShouldShowWebView)
        {
            return;
        }

        await EnsureWebViewReadyAndSyncAsync(initialLoad: !_isWebViewInitialized);
    }

    private async void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        await SyncWebViewLifecycleAsync();
    }

    private async Task SyncWebViewLifecycleAsync()
    {
        if (_isDisposed)
        {
            return;
        }

        if (ShouldShowWebView)
        {
            await EnsureWebViewReadyAndSyncAsync(initialLoad: false);
            return;
        }

        _previewDebounceTimer.Stop();
        if (_isWebViewInitialized)
        {
            ScheduleSuspendIfHidden();
        }
    }

    private async Task EnsureWebViewReadyAndSyncAsync(bool initialLoad)
    {
        if (_isDisposed || !ShouldShowWebView)
        {
            return;
        }

        if (!_isWebViewInitialized)
        {
            if (_isInitializing)
            {
                return;
            }

            _isInitializing = true;
            try
            {
                await App.WebViewEnvironment.InitializeBrowserWebViewAsync(BrowserWebView, GetCurrentCanvasColor());
                if (_isDisposed || BrowserWebView.CoreWebView2 is null)
                {
                    return;
                }

                var core = BrowserWebView.CoreWebView2;
                core.NavigationStarting += OnNavigationStarting;
                core.NavigationCompleted += OnNavigationCompleted;
                core.SourceChanged += OnSourceChanged;
                core.HistoryChanged += OnHistoryChanged;
                core.DocumentTitleChanged += OnDocumentTitleChanged;
                core.NewWindowRequested += OnNewWindowRequested;
                core.WebResourceRequested += OnWebResourceRequested;
                _isWebViewInitialized = true;
            }
            catch (Exception ex)
            {
                if (_boundVm is not null)
                {
                    _boundVm.SaveStatusMessage = $"웹 뷰어 초기화 오류: {ex.Message}";
                }
                return;
            }
            finally
            {
                _isInitializing = false;
            }

            if (_isDisposed)
            {
                return;
            }

            if (!ShouldShowWebView)
            {
                _hasPendingPreviewUpdate = true;
                ScheduleSuspendIfHidden();
                return;
            }

            _hasPendingPreviewUpdate = false;
            _hasPendingThemeUpdate = false;
            UpdateWebViewBackgroundColor();
            if (_pendingNavigateTarget is { Length: > 0 } pendingNav)
            {
                _pendingNavigateTarget = null;
                NavigateTarget(pendingNav);
            }
            else
            {
                LoadInitialContent();
            }

            FocusAddressBarIfEmpty();
            return;
        }

        WebView2EnvironmentProvider.ResumeIfSuspended(BrowserWebView);
        UpdateWebViewBackgroundColor();

        if (_pendingNavigateTarget is { Length: > 0 } target)
        {
            _pendingNavigateTarget = null;
            _hasPendingPreviewUpdate = false;
            NavigateTarget(target);
        }
        else if (initialLoad)
        {
            _hasPendingPreviewUpdate = false;
            _hasPendingThemeUpdate = false;
            LoadInitialContent();
            FocusAddressBarIfEmpty();
        }
        else
        {
            if (_hasPendingPreviewUpdate)
            {
                _hasPendingPreviewUpdate = false;
                if (_boundVm?.IsLocalFile == true)
                {
                    RefreshLocalPreview(forceReload: false);
                }
            }

            if (_hasPendingThemeUpdate)
            {
                _hasPendingThemeUpdate = false;
                ApplyWebViewThemeUpdate();
            }
        }
    }

    private void FocusAddressBarIfEmpty()
    {
        if (_boundVm is { ShowAddressBar: true } vm && string.IsNullOrWhiteSpace(vm.CurrentUrl))
        {
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (!_isDisposed && AddressBarTextBox.IsVisible)
                {
                    AddressBarTextBox.Focus();
                    AddressBarTextBox.SelectAll();
                }
            }, DispatcherPriority.Input);
        }
    }

    private void ScheduleSuspendIfHidden()
    {
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, async () =>
        {
            if (!_isDisposed && !ShouldShowWebView && _isWebViewInitialized)
            {
                await WebView2EnvironmentProvider.TrySuspendWhenHiddenAsync(BrowserWebView, skipIfPlayingAudio: true);
            }
        });
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        // WPF fires Unloaded during temporary visual-tree detachments (splitting, moving, or switching tiles).
        // Pause timers and detach theme listeners, but only dispose WebView2 when the tab itself is closed.
        _previewDebounceTimer.Stop();
        if (App.ThemeService is not null)
        {
            App.ThemeService.ThemeChanged -= OnThemeChanged;
        }
    }

    private void DisposeWebView()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        _cornerClipper.Dispose();
        _previewDebounceTimer.Stop();
        _previewDebounceTimer.Tick -= OnPreviewDebounceTick;
        DetachViewModel();

        if (App.ThemeService is not null)
        {
            App.ThemeService.ThemeChanged -= OnThemeChanged;
        }

        try
        {
            if (BrowserWebView.CoreWebView2 is { } core)
            {
                core.NavigationStarting -= OnNavigationStarting;
                core.NavigationCompleted -= OnNavigationCompleted;
                core.SourceChanged -= OnSourceChanged;
                core.HistoryChanged -= OnHistoryChanged;
                core.DocumentTitleChanged -= OnDocumentTitleChanged;
                core.NewWindowRequested -= OnNewWindowRequested;
                core.WebResourceRequested -= OnWebResourceRequested;
            }

            BrowserWebView.Dispose();
        }
        catch
        {
            // Ignore shutdown disposal races.
        }
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_isDisposed)
        {
            return;
        }

        AttachViewModel(e.NewValue as WebBrowserTabViewModel);
        SyncEditorFromViewModel();
        ApplyViewModeLayout();
        ApplyEditorTheme();

        _pendingNavigateTarget = null;
        if (_isWebViewInitialized)
        {
            if (ShouldShowWebView)
            {
                WebView2EnvironmentProvider.ResumeIfSuspended(BrowserWebView);
                _hasPendingPreviewUpdate = false;
                LoadInitialContent();
            }
            else
            {
                _hasPendingPreviewUpdate = true;
            }
        }
    }

    private void AttachViewModel(WebBrowserTabViewModel? vm)
    {
        if (ReferenceEquals(_boundVm, vm))
        {
            return;
        }

        DetachViewModel();
        _boundVm = vm;
        _hasInitialEditorSync = false;
        if (_boundVm is not null)
        {
            _boundVm.PropertyChanged += OnViewModelPropertyChanged;
            _boundVm.NavigateRequested += OnNavigateRequested;
            _boundVm.GoBackRequested += OnGoBackRequested;
            _boundVm.GoForwardRequested += OnGoForwardRequested;
            _boundVm.ReloadRequested += OnReloadRequested;
            _boundVm.OpenDevToolsRequested += OnOpenDevToolsRequested;
            _boundVm.OpenExternalRequested += OnOpenExternalRequested;
            _boundVm.SourcePreviewUpdated += OnSourcePreviewUpdated;
            _boundVm.Closed += OnViewModelClosed;
        }
    }

    private void DetachViewModel()
    {
        if (_boundVm is not null)
        {
            _boundVm.PropertyChanged -= OnViewModelPropertyChanged;
            _boundVm.NavigateRequested -= OnNavigateRequested;
            _boundVm.GoBackRequested -= OnGoBackRequested;
            _boundVm.GoForwardRequested -= OnGoForwardRequested;
            _boundVm.ReloadRequested -= OnReloadRequested;
            _boundVm.OpenDevToolsRequested -= OnOpenDevToolsRequested;
            _boundVm.OpenExternalRequested -= OnOpenExternalRequested;
            _boundVm.SourcePreviewUpdated -= OnSourcePreviewUpdated;
            _boundVm.Closed -= OnViewModelClosed;
            _boundVm = null;
        }
    }

    private void OnViewModelClosed(object? sender, EventArgs e)
    {
        // Defer disposal so WPF DataTemplate reuse (switching from one HTML/web file to another
        // in the same DocumentWorkspaceTabView pane) updates DataContext/_boundVm first.
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (!_isDisposed && !IsLoaded && ReferenceEquals(_boundVm, sender))
            {
                DisposeWebView();
            }
        });
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WebBrowserTabViewModel.ViewMode))
        {
            RunOnUi(() =>
            {
                if (_isDisposed)
                {
                    return;
                }

                ApplyViewModeLayout();
                if (_boundVm?.ShowPreview == true)
                {
                    _hasPendingPreviewUpdate = true;
                }

                _ = SyncWebViewLifecycleAsync();

                if (_boundVm?.ShowEditor == true)
                {
                    SourceEditor.Focus();
                }
            });
            return;
        }

        if (e.PropertyName == nameof(WebBrowserTabViewModel.SourceContent))
        {
            RunOnUi(() =>
            {
                if (!_isDisposed)
                {
                    SyncEditorFromViewModel(preserveViewport: _hasInitialEditorSync);
                }
            });
        }
    }

    private void OnNavigateRequested(object? sender, string target)
    {
        RunOnUi(() =>
        {
            if (_isDisposed)
            {
                return;
            }

            if (!_isWebViewInitialized)
            {
                _pendingNavigateTarget = target;
                if (ShouldShowWebView)
                {
                    _ = EnsureWebViewReadyAndSyncAsync(initialLoad: false);
                }

                return;
            }

            if (!ShouldShowWebView)
            {
                _pendingNavigateTarget = target;
                return;
            }

            WebView2EnvironmentProvider.ResumeIfSuspended(BrowserWebView);
            NavigateTarget(target);
        });
    }

    private void OnGoBackRequested(object? sender, EventArgs e)
    {
        RunOnUi(() =>
        {
            if (!_isDisposed && BrowserWebView.CoreWebView2 is { CanGoBack: true } core)
            {
                core.GoBack();
            }
        });
    }

    private void OnGoForwardRequested(object? sender, EventArgs e)
    {
        RunOnUi(() =>
        {
            if (!_isDisposed && BrowserWebView.CoreWebView2 is { CanGoForward: true } core)
            {
                core.GoForward();
            }
        });
    }

    private void OnReloadRequested(object? sender, EventArgs e)
    {
        RunOnUi(() =>
        {
            if (_isDisposed || BrowserWebView.CoreWebView2 is null || _boundVm is null)
            {
                return;
            }

            _previewDebounceTimer.Stop();
            if (_boundVm.IsLocalFile)
            {
                RefreshLocalPreview(forceReload: true, preserveScroll: true);
            }
            else if (!_isShowingStartPage)
            {
                BrowserWebView.CoreWebView2.Reload();
            }
        });
    }

    private void OnOpenDevToolsRequested(object? sender, EventArgs e)
    {
        RunOnUi(() =>
        {
            if (!_isDisposed && BrowserWebView.CoreWebView2 is { } core)
            {
                core.OpenDevToolsWindow();
            }
        });
    }

    private void OnOpenExternalRequested(object? sender, string target)
    {
        RunOnUi(() =>
        {
            if (!_isDisposed)
            {
                LinkLauncher.Open(target, null);
            }
        });
    }

    private void OnSourcePreviewUpdated(object? sender, EventArgs e)
    {
        RunOnUi(() =>
        {
            if (_isDisposed)
            {
                return;
            }

            if (!ShouldShowWebView)
            {
                _hasPendingPreviewUpdate = true;
                return;
            }

            if (_boundVm?.ShowPreview != true)
            {
                return;
            }

            _previewDebounceTimer.Stop();
            _previewDebounceTimer.Start();
        });
    }

    private void OnPreviewDebounceTick(object? sender, EventArgs e)
    {
        _previewDebounceTimer.Stop();
        if (_isDisposed || _boundVm is null || !_boundVm.ShowPreview)
        {
            return;
        }

        RefreshLocalPreview(forceReload: true, preserveScroll: true);
    }

    private void OnSourceEditorTextChanged(object? sender, EventArgs e)
    {
        if (_isSyncingEditorText || _boundVm is null || _boundVm.IsReadOnly)
        {
            return;
        }

        if (!string.Equals(_boundVm.SourceContent, SourceEditor.Text, StringComparison.Ordinal))
        {
            _boundVm.SourceContent = SourceEditor.Text;
        }
    }

    private void OnSourceEditorPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.S && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            if (_boundVm is not null)
            {
                _ = _boundVm.SaveAsync();
                e.Handled = true;
            }
        }
    }

    private void OnAddressBarKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && _boundVm is not null)
        {
            _boundVm.NavigateAddressBar();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _boundVm is not null)
        {
            _boundVm.AddressBarText = _boundVm.CurrentUrl;
            BrowserWebView.Focus();
            e.Handled = true;
        }
    }

    private void OnAddressBarGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        AddressBarTextBox.SelectAll();
    }

    private void OnAddressBarPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!AddressBarTextBox.IsKeyboardFocusWithin)
        {
            AddressBarTextBox.Focus();
            AddressBarTextBox.SelectAll();
            e.Handled = true;
        }
    }

    private void OnThemeChanged(object? sender, AppThemeMode mode)
    {
        RunOnUi(() =>
        {
            if (_isDisposed)
            {
                return;
            }

            ApplyEditorTheme();
            UpdateWebViewBackgroundColor();
            if (_isWebViewInitialized && _boundVm is not null)
            {
                if (ShouldShowWebView)
                {
                    ApplyWebViewThemeUpdate();
                }
                else
                {
                    _hasPendingThemeUpdate = true;
                }
            }
        });
    }

    private void ApplyWebViewThemeUpdate()
    {
        if (_isDisposed || !_isWebViewInitialized || _boundVm is null)
        {
            return;
        }

        if (_isShowingStartPage)
        {
            NavigateToStartPage();
        }
        else if (_boundVm.ContentKind == WebBrowserContentKind.Image)
        {
            RefreshLocalPreview(forceReload: false);
        }
    }

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (_isDisposed || _boundVm is null)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(e.Uri) && !e.Uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase))
        {
            _isShowingStartPage = false;
        }

        PushNavigationState(isNavigating: true);
    }

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (_isDisposed)
        {
            return;
        }

        PushNavigationState(isNavigating: false);

        if (!e.IsSuccess &&
            e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled &&
            BrowserWebView.CoreWebView2 is not null)
        {
            _pendingScrollRestore = null;
            var detail = string.IsNullOrWhiteSpace(_lastNavigatedTarget)
                ? $"오류 코드: {e.WebErrorStatus}"
                : $"{_lastNavigatedTarget} ({e.WebErrorStatus})";
            var errorHtml = BuildErrorHtml("페이지를 불러오지 못했습니다.", detail, CurrentTheme());
            // Defer navigation out of the NavigationCompleted COM callback to avoid WebView2 re-entrancy deadlocks.
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (!_isDisposed && BrowserWebView.CoreWebView2 is not null)
                {
                    BrowserWebView.NavigateToString(errorHtml);
                }
            });
            return;
        }

        if (e.IsSuccess && _pendingScrollRestore is { } restore)
        {
            _pendingScrollRestore = null;
            if (!string.IsNullOrWhiteSpace(_lastNavigatedTarget) &&
                WorkspacePath.IsSame(restore.FilePath, _lastNavigatedTarget) &&
                (restore.X > 0 || restore.Y > 0))
            {
                var xStr = restore.X.ToString("0.##", CultureInfo.InvariantCulture);
                var yStr = restore.Y.ToString("0.##", CultureInfo.InvariantCulture);
                var script = $"window.scrollTo({xStr},{yStr});requestAnimationFrame(function(){{window.scrollTo({xStr},{yStr});}});";
                _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, async () =>
                {
                    if (_isDisposed || BrowserWebView.CoreWebView2 is not { } core)
                    {
                        return;
                    }

                    try
                    {
                        await core.ExecuteScriptAsync(script);
                    }
                    catch
                    {
                        // Ignore navigation/disposal races when restoring scroll.
                    }
                });
            }
        }
    }

    private void OnSourceChanged(object? sender, CoreWebView2SourceChangedEventArgs e)
    {
        if (_isDisposed)
        {
            return;
        }

        PushNavigationState(isNavigating: _boundVm?.IsNavigating ?? false);
    }

    private void OnHistoryChanged(object? sender, object e)
    {
        if (_isDisposed)
        {
            return;
        }

        PushNavigationState(isNavigating: _boundVm?.IsNavigating ?? false);
    }

    private void OnDocumentTitleChanged(object? sender, object e)
    {
        if (_isDisposed)
        {
            return;
        }

        PushNavigationState(isNavigating: _boundVm?.IsNavigating ?? false);
    }

    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        if (_isDisposed || BrowserWebView.CoreWebView2 is null || string.IsNullOrWhiteSpace(e.Uri))
        {
            return;
        }

        if (WebBrowserTabViewModel.TryParseHttpUrl(e.Uri, out var httpUrl))
        {
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (!_isDisposed && BrowserWebView.CoreWebView2 is { } core)
                {
                    core.Navigate(httpUrl);
                }
            });
        }
    }

    private void PushNavigationState(bool isNavigating)
    {
        if (_isDisposed || _boundVm is null || BrowserWebView.CoreWebView2 is null)
        {
            return;
        }

        var core = BrowserWebView.CoreWebView2;
        var source = _isShowingStartPage ? string.Empty : core.Source;
        var title = _isShowingStartPage ? string.Empty : core.DocumentTitle;
        _boundVm.OnNavigationStateChanged(source, title, core.CanGoBack, core.CanGoForward, isNavigating);
    }

    private void LoadInitialContent()
    {
        if (_isDisposed || _boundVm is null || BrowserWebView.CoreWebView2 is null)
        {
            return;
        }

        if (_boundVm.IsLocalFile)
        {
            RefreshLocalPreview(forceReload: true);
            return;
        }

        if (string.IsNullOrWhiteSpace(_boundVm.CurrentUrl))
        {
            NavigateToStartPage();
            return;
        }

        NavigateTarget(_boundVm.CurrentUrl);
    }

    private void NavigateTarget(string target)
    {
        if (_isDisposed || BrowserWebView.CoreWebView2 is null || string.IsNullOrWhiteSpace(target))
        {
            return;
        }

        if (File.Exists(target))
        {
            var ext = Path.GetExtension(target);
            var virtualUrl = EnsureVirtualHostUrl(target, Path.GetDirectoryName(target));
            _isShowingStartPage = false;
            _lastNavigatedTarget = target;
            if (WebBrowserTabViewModel.ClassifyExtension(ext) == WebBrowserContentKind.Image)
            {
                BrowserWebView.DefaultBackgroundColor = GetCurrentCanvasColor();
                BrowserWebView.NavigateToString(BuildImageViewerHtml(virtualUrl, Path.GetFileName(target), CurrentTheme()));
            }
            else
            {
                BrowserWebView.DefaultBackgroundColor = WebBrowserTabViewModel.ClassifyExtension(ext) == WebBrowserContentKind.Html
                    ? System.Drawing.Color.White
                    : GetCurrentCanvasColor();
                BrowserWebView.CoreWebView2.Navigate(virtualUrl);
            }
            return;
        }

        if (Uri.TryCreate(target, UriKind.Absolute, out var uri) &&
            (uri.Scheme is "http" or "https" or "about"))
        {
            _isShowingStartPage = false;
            _lastNavigatedTarget = uri.AbsoluteUri;
            BrowserWebView.DefaultBackgroundColor = System.Drawing.Color.White;
            BrowserWebView.CoreWebView2.Navigate(uri.AbsoluteUri);
        }
    }

    private void RefreshLocalPreview(bool forceReload, bool preserveScroll = false)
    {
        if (_isDisposed || _boundVm is null || !_boundVm.IsLocalFile || string.IsNullOrWhiteSpace(_boundVm.FilePath) || BrowserWebView.CoreWebView2 is null)
        {
            return;
        }

        var filePath = _boundVm.FilePath;
        if (!File.Exists(filePath))
        {
            _isShowingStartPage = false;
            _pendingScrollRestore = null;
            BrowserWebView.NavigateToString(BuildErrorHtml("파일을 찾을 수 없습니다.", filePath, CurrentTheme()));
            return;
        }

        var isSameFileReload = preserveScroll &&
                               !_isShowingStartPage &&
                               !string.IsNullOrWhiteSpace(_lastNavigatedTarget) &&
                               WorkspacePath.IsSame(_lastNavigatedTarget, filePath);

        var virtualUrl = EnsureVirtualHostUrl(filePath, _boundVm.MappingRootPath);
        _isShowingStartPage = false;
        _lastNavigatedTarget = filePath;
        UpdateWebViewBackgroundColor();

        switch (_boundVm.ContentKind)
        {
            case WebBrowserContentKind.Html:
                // Always navigate on the virtual host origin (both clean and dirty):
                // OnWebResourceRequested serves the in-memory SourceContent when dirty and
                // normalizes encoding + explicit UTF-8 Content-Type headers when clean.
                var targetUrl = (forceReload || _boundVm.IsDirty) ? AppendCacheBuster(virtualUrl) : virtualUrl;
                if (isSameFileReload)
                {
                    _ = NavigateHtmlPreservingScrollAsync(filePath, targetUrl);
                }
                else
                {
                    _htmlNavigateGeneration++;
                    _pendingScrollRestore = null;
                    BrowserWebView.CoreWebView2.Navigate(targetUrl);
                }
                break;

            case WebBrowserContentKind.Svg:
                _pendingScrollRestore = null;
                if (_boundVm.IsDirty)
                {
                    BrowserWebView.NavigateToString(BuildInlineSvgViewerHtml(_boundVm.SourceContent, _boundVm.Title, CurrentTheme()));
                }
                else
                {
                    BrowserWebView.NavigateToString(BuildImageViewerHtml(AppendCacheBuster(virtualUrl), _boundVm.Title, CurrentTheme()));
                }
                break;

            case WebBrowserContentKind.Image:
                _pendingScrollRestore = null;
                BrowserWebView.NavigateToString(BuildImageViewerHtml(AppendCacheBuster(virtualUrl), _boundVm.Title, CurrentTheme()));
                break;

            case WebBrowserContentKind.Pdf:
            default:
                _pendingScrollRestore = null;
                BrowserWebView.CoreWebView2.Navigate(forceReload ? AppendCacheBuster(virtualUrl) : virtualUrl);
                break;
        }
    }

    private async Task NavigateHtmlPreservingScrollAsync(string filePath, string targetUrl)
    {
        var generation = ++_htmlNavigateGeneration;
        double scrollX = 0;
        double scrollY = 0;

        if (!_isDisposed && BrowserWebView.CoreWebView2 is { } core)
        {
            try
            {
                var scriptTask = core.ExecuteScriptAsync(
                    "JSON.stringify({x:window.scrollX||document.documentElement.scrollLeft||0,y:window.scrollY||document.documentElement.scrollTop||0})");
                var completed = await Task.WhenAny(scriptTask, Task.Delay(150));
                if (completed == scriptTask && !_isDisposed && generation == _htmlNavigateGeneration)
                {
                    var rawResult = await scriptTask;
                    TryParseScrollCoordinates(rawResult, out scrollX, out scrollY);
                }
            }
            catch
            {
                // Ignore transient script errors if the page is mid-navigation.
            }
        }

        if (_isDisposed || generation != _htmlNavigateGeneration || BrowserWebView.CoreWebView2 is not { } activeCore)
        {
            return;
        }

        _pendingScrollRestore = (scrollX > 0 || scrollY > 0) ? (filePath, scrollX, scrollY) : null;
        activeCore.Navigate(targetUrl);
    }

    private static void TryParseScrollCoordinates(string? executeScriptResult, out double x, out double y)
    {
        x = 0;
        y = 0;
        if (string.IsNullOrWhiteSpace(executeScriptResult))
        {
            return;
        }

        try
        {
            // ExecuteScriptAsync returns a JSON-encoded string literal for JSON.stringify(...)
            var unwrapped = JsonSerializer.Deserialize<string>(executeScriptResult);
            if (string.IsNullOrWhiteSpace(unwrapped))
            {
                return;
            }

            using var doc = JsonDocument.Parse(unwrapped);
            if (doc.RootElement.TryGetProperty("x", out var xp) && xp.TryGetDouble(out var vx) && double.IsFinite(vx))
            {
                x = Math.Max(0, vx);
            }

            if (doc.RootElement.TryGetProperty("y", out var yp) && yp.TryGetDouble(out var vy) && double.IsFinite(vy))
            {
                y = Math.Max(0, vy);
            }
        }
        catch
        {
            // Best-effort scroll parsing.
        }
    }

    private string EnsureVirtualHostUrl(string filePath, string? preferredRootFolder)
    {
        var url = WebBrowserTabViewModel.BuildVirtualHostUrl(filePath, preferredRootFolder, out var hostName, out var mappedFolder);
        var primaryFileDir = Path.GetDirectoryName(Path.GetFullPath(filePath));
        _mappedHosts[hostName] = new VirtualHostMapping(mappedFolder, primaryFileDir);

        if (BrowserWebView.CoreWebView2 is { } core && _registeredFilterHosts.Add(hostName))
        {
            core.AddWebResourceRequestedFilter($"https://{hostName}/*", CoreWebView2WebResourceContext.All);
        }

        return url;
    }

    private async void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        if (_isDisposed || BrowserWebView.CoreWebView2 is not { } core)
        {
            return;
        }

        if (!Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out var uri) ||
            !_mappedHosts.TryGetValue(uri.Host, out var mapping))
        {
            return;
        }

        var env = core.Environment;
        var resolvedPath = WebBrowserTabViewModel.ResolveVirtualHostFilePath(
            mapping.MappedRoot,
            mapping.PrimaryFileDir,
            uri.AbsolutePath);

        if (resolvedPath is null)
        {
            var notFoundBytes = Encoding.UTF8.GetBytes("404 Not Found");
            e.Response = env.CreateWebResourceResponse(
                new MemoryStream(notFoundBytes) { Position = 0 },
                404,
                "Not Found",
                "Content-Type: text/plain; charset=utf-8\r\nCache-Control: no-store");
            return;
        }

        var contentType = WebBrowserTabViewModel.GetMimeType(resolvedPath);

        // Serve live unsaved edits for the currently active HTML/SVG document directly on its virtual-host origin.
        if (_boundVm is { IsLocalFile: true, IsDirty: true, FilePath: not null } dirtyVm &&
            WorkspacePath.IsSame(dirtyVm.FilePath, resolvedPath))
        {
            var dirtyBytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(dirtyVm.SourceContent ?? string.Empty);
            e.Response = env.CreateWebResourceResponse(
                new MemoryStream(dirtyBytes) { Position = 0 },
                200,
                "OK",
                $"Content-Type: {contentType}\r\nContent-Length: {dirtyBytes.Length}\r\nCache-Control: no-store\r\nAccess-Control-Allow-Origin: *");
            return;
        }

        // Perform disk I/O off the WPF STA UI thread using a WebView2 deferral so large or frequent
        // asset requests never block or deadlock the UI message pump alongside other WebView2 controls.
        using var deferral = e.GetDeferral();
        try
        {
            var isText = WebBrowserTabViewModel.IsTextMimeType(contentType);
            var isHtml = contentType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase);

            var payload = await Task.Run<(byte[]? Bytes, long Length, string? LargeFilePath)>(() =>
            {
                if (isText)
                {
                    var rawBytes = ReadFileBytesShared(resolvedPath);
                    var utf8Bytes = WebBrowserTabViewModel.NormalizeTextBytesToUtf8(rawBytes, isHtmlHint: isHtml);
                    return (utf8Bytes, utf8Bytes.Length, null);
                }

                var fileInfo = new FileInfo(resolvedPath);
                if (fileInfo.Length <= MaxInMemoryAssetBytes)
                {
                    var bytes = ReadFileBytesShared(resolvedPath);
                    return (bytes, bytes.Length, null);
                }

                return (null, fileInfo.Length, resolvedPath);
            });

            if (_isDisposed)
            {
                return;
            }

            Stream bodyStream = payload.Bytes is not null
                ? new MemoryStream(payload.Bytes) { Position = 0 }
                : new FileStream(payload.LargeFilePath!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

            e.Response = env.CreateWebResourceResponse(
                bodyStream,
                200,
                "OK",
                $"Content-Type: {contentType}\r\nContent-Length: {payload.Length}\r\nCache-Control: no-store\r\nAccess-Control-Allow-Origin: *");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!_isDisposed)
            {
                var errBytes = Encoding.UTF8.GetBytes($"파일을 읽을 수 없습니다: {ex.Message}");
                e.Response = env.CreateWebResourceResponse(
                    new MemoryStream(errBytes) { Position = 0 },
                    500,
                    "Internal Server Error",
                    "Content-Type: text/plain; charset=utf-8\r\nCache-Control: no-store");
            }
        }
    }

    private static byte[] ReadFileBytesShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream(stream.CanSeek ? (int)Math.Min(stream.Length, int.MaxValue) : 0);
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    private void UpdateWebViewBackgroundColor()
    {
        if (_boundVm is null || _isShowingStartPage)
        {
            BrowserWebView.DefaultBackgroundColor = GetCurrentCanvasColor();
            return;
        }

        // Standard HTML/web documents expect a white canvas when they do not declare an explicit background color.
        BrowserWebView.DefaultBackgroundColor = _boundVm.ContentKind is WebBrowserContentKind.Html or WebBrowserContentKind.Web
            ? System.Drawing.Color.White
            : GetCurrentCanvasColor();
    }

    private void NavigateToStartPage()
    {
        if (_isDisposed || BrowserWebView.CoreWebView2 is null)
        {
            return;
        }

        _isShowingStartPage = true;
        UpdateWebViewBackgroundColor();
        BrowserWebView.NavigateToString(BuildStartPageHtml(CurrentTheme()));
    }

    private void SyncEditorFromViewModel(bool preserveViewport = false)
    {
        if (_boundVm is null || !_boundVm.SupportsCodeEditing)
        {
            return;
        }

        _isSyncingEditorText = true;
        try
        {
            AvalonEditTextSync.SetText(SourceEditor, _boundVm.SourceContent, preserveViewport);
            _hasInitialEditorSync = true;
        }
        finally
        {
            _isSyncingEditorText = false;
        }
    }

    private void ApplyViewModeLayout()
    {
        if (_boundVm is null || !_boundVm.SupportsCodeEditing)
        {
            EditorColumn.Width = new GridLength(0);
            EditorColumn.MinWidth = 0;
            SplitterColumn.Width = new GridLength(0);
            PreviewColumn.Width = new GridLength(1, GridUnitType.Star);
            PreviewColumn.MinWidth = 0;
            BrowserWebView.Visibility = Visibility.Visible;
            _cornerClipper.SetRoundedCorners(roundBottomLeft: true, roundBottomRight: true);
            return;
        }

        switch (_boundVm.ViewMode)
        {
            case MarkdownViewMode.Edit:
                EditorColumn.Width = new GridLength(1, GridUnitType.Star);
                EditorColumn.MinWidth = 0;
                SplitterColumn.Width = new GridLength(0);
                PreviewColumn.Width = new GridLength(0);
                PreviewColumn.MinWidth = 0;
                BrowserWebView.Visibility = Visibility.Collapsed;
                break;

            case MarkdownViewMode.Split:
                EditorColumn.Width = new GridLength(1, GridUnitType.Star);
                EditorColumn.MinWidth = 220;
                SplitterColumn.Width = new GridLength(4);
                PreviewColumn.Width = new GridLength(1, GridUnitType.Star);
                PreviewColumn.MinWidth = 220;
                BrowserWebView.Visibility = Visibility.Visible;
                _cornerClipper.SetRoundedCorners(roundBottomLeft: false, roundBottomRight: true);
                break;

            default:
                EditorColumn.Width = new GridLength(0);
                EditorColumn.MinWidth = 0;
                SplitterColumn.Width = new GridLength(0);
                PreviewColumn.Width = new GridLength(1, GridUnitType.Star);
                PreviewColumn.MinWidth = 0;
                BrowserWebView.Visibility = Visibility.Visible;
                _cornerClipper.SetRoundedCorners(roundBottomLeft: true, roundBottomRight: true);
                break;
        }
    }

    private void ApplyEditorTheme()
    {
        if (_boundVm is null || !_boundVm.SupportsCodeEditing)
        {
            return;
        }

        var mode = CurrentTheme();
        var syntaxExt = _boundVm.ContentKind == WebBrowserContentKind.Svg ? ".xml" : ".html";
        WpfThemeAdapter.ApplyAvalonEditorTheme(SourceEditor, syntaxExt, mode);
    }

    private static string GetBaseDirectoryHref(string virtualUrl)
    {
        var lastSlash = virtualUrl.LastIndexOf('/');
        return lastSlash >= 0 ? virtualUrl[..(lastSlash + 1)] : virtualUrl;
    }

    private static string AppendCacheBuster(string url)
    {
        var sep = url.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        return $"{url}{sep}_pylon_r={DateTimeOffset.UtcNow.Ticks}";
    }

    private static AppThemeMode CurrentTheme() => App.ThemeService?.CurrentTheme ?? AppThemeMode.Dark;

    private static System.Drawing.Color GetCurrentCanvasColor() =>
        App.ThemeAdapter?.CurrentCanvasDrawingColor ?? WpfThemeAdapter.DarkCanvasDrawingColor;

    private static string BuildStartPageHtml(AppThemeMode mode)
    {
        var isLight = mode == AppThemeMode.Light;
        var bg = isLight ? "#F8FAFC" : "#11141A";
        var surface = isLight ? "#FFFFFF" : "#181C24";
        var border = isLight ? "#E2E8F0" : "#272D3A";
        var text = isLight ? "#0F172A" : "#E6EDF3";
        var muted = isLight ? "#64748B" : "#8B949E";
        var accent = isLight ? "#0284C7" : "#38BDF8";

        return $$"""
<!DOCTYPE html>
<html lang="ko">
<head>
<meta charset="utf-8" />
<title>Pylon 내장 브라우저</title>
<style>
  * { box-sizing: border-box; }
  html, body {
    margin: 0; padding: 0; height: 100%;
    background: {{bg}}; color: {{text}};
    font-family: "Segoe UI Variable", "Segoe UI", system-ui, sans-serif;
    display: flex; align-items: center; justify-content: center;
  }
  .card {
    width: min(520px, 90vw);
    background: {{surface}};
    border: 1px solid {{border}};
    border-radius: 12px;
    padding: 28px 28px 24px;
  }
  h1 { margin: 0 0 8px; font-size: 18px; font-weight: 600; }
  p { margin: 0 0 18px; font-size: 13px; color: {{muted}}; line-height: 1.5; }
  .section-label {
    font-size: 11px; font-weight: 600; text-transform: uppercase;
    letter-spacing: 0.04em; color: {{muted}}; margin-bottom: 10px;
  }
  .links { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 8px; }
  a.quick {
    display: block; padding: 10px 12px; border-radius: 8px;
    border: 1px solid {{border}}; background: {{bg}};
    color: {{text}}; text-decoration: none;
    font-family: "Cascadia Code", Consolas, monospace; font-size: 12.5px;
    transition: border-color 0.12s ease;
  }
  a.quick:hover { border-color: {{accent}}; color: {{accent}}; }
</style>
</head>
<body>
  <div class="card">
    <h1>Pylon 내장 브라우저</h1>
    <p>상단 주소창에 로컬 개발 서버 주소(예: <code>localhost:5173</code>), 웹 URL, 또는 로컬 HTML · PDF · 이미지 경로를 입력해 바로 띄울 수 있습니다.</p>
    <div class="section-label">자주 쓰는 로컬 개발 서버</div>
    <div class="links">
      <a class="quick" href="http://localhost:3000">localhost:3000</a>
      <a class="quick" href="http://localhost:5173">localhost:5173</a>
      <a class="quick" href="http://localhost:8080">localhost:8080</a>
      <a class="quick" href="http://127.0.0.1:8000">127.0.0.1:8000</a>
    </div>
  </div>
</body>
</html>
""";
    }

    private static string BuildImageViewerHtml(string imageUrl, string title, AppThemeMode mode)
    {
        var isLight = mode == AppThemeMode.Light;
        var bg = isLight ? "#F1F5F9" : "#0E1117";
        var checkerA = isLight ? "#E2E8F0" : "#1B202A";
        var checkerB = isLight ? "#F8FAFC" : "#141820";
        var badgeBg = isLight ? "rgba(255,255,255,0.9)" : "rgba(24,28,36,0.9)";
        var border = isLight ? "#CBD5E1" : "#2B3240";
        var text = isLight ? "#334155" : "#CBD5E1";
        var safeTitle = WebUtility.HtmlEncode(title);
        var safeUrl = WebUtility.HtmlEncode(imageUrl);

        return $$"""
<!DOCTYPE html>
<html lang="ko">
<head>
<meta charset="utf-8" />
<title>{{safeTitle}}</title>
<style>
  html, body {
    margin: 0; padding: 0; width: 100%; height: 100%;
    background: {{bg}};
    font-family: "Segoe UI", system-ui, sans-serif;
    overflow: auto;
  }
  .stage {
    min-width: 100%; min-height: 100%;
    display: flex; align-items: center; justify-content: center;
    padding: 24px; box-sizing: border-box;
  }
  .frame {
    display: inline-flex;
    background-image: linear-gradient(45deg, {{checkerA}} 25%, transparent 25%),
                      linear-gradient(-45deg, {{checkerA}} 25%, transparent 25%),
                      linear-gradient(45deg, transparent 75%, {{checkerA}} 75%),
                      linear-gradient(-45deg, transparent 75%, {{checkerA}} 75%);
    background-color: {{checkerB}};
    background-size: 16px 16px;
    background-position: 0 0, 0 8px, 8px -8px, -8px 0;
    border: 1px solid {{border}};
    border-radius: 6px;
    overflow: hidden;
  }
  img {
    display: block;
    max-width: calc(100vw - 48px);
    max-height: calc(100vh - 48px);
    object-fit: contain;
    cursor: zoom-in;
  }
  body.actual img {
    max-width: none;
    max-height: none;
    cursor: zoom-out;
  }
  .meta {
    position: fixed; right: 12px; bottom: 12px;
    padding: 4px 10px; border-radius: 6px;
    background: {{badgeBg}}; border: 1px solid {{border}};
    color: {{text}}; font-size: 11.5px;
    font-family: "Cascadia Code", Consolas, monospace;
    user-select: none;
  }
</style>
</head>
<body>
  <div class="stage">
    <div class="frame">
      <img id="img" src="{{safeUrl}}" alt="{{safeTitle}}" />
    </div>
  </div>
  <div id="meta" class="meta">로딩 중...</div>
  <script>
    const img = document.getElementById('img');
    const meta = document.getElementById('meta');
    function updateMeta() {
      const mode = document.body.classList.contains('actual') ? '100%' : '화면 맞춤';
      meta.textContent = img.naturalWidth + ' × ' + img.naturalHeight + ' px · ' + mode;
    }
    img.addEventListener('load', updateMeta);
    img.addEventListener('error', () => { meta.textContent = '이미지를 불러올 수 없습니다.'; });
    img.addEventListener('click', () => {
      document.body.classList.toggle('actual');
      updateMeta();
    });
  </script>
</body>
</html>
""";
    }

    private static string BuildInlineSvgViewerHtml(string svgMarkup, string title, AppThemeMode mode)
    {
        var isLight = mode == AppThemeMode.Light;
        var bg = isLight ? "#F1F5F9" : "#0E1117";
        var border = isLight ? "#CBD5E1" : "#2B3240";
        var safeTitle = WebUtility.HtmlEncode(title);

        return $$"""
<!DOCTYPE html>
<html lang="ko">
<head>
<meta charset="utf-8" />
<title>{{safeTitle}}</title>
<style>
  html, body {
    margin: 0; padding: 0; width: 100%; height: 100%;
    background: {{bg}};
    display: flex; align-items: center; justify-content: center;
    overflow: auto;
  }
  .wrap {
    padding: 24px;
    border: 1px solid {{border}};
    border-radius: 6px;
    max-width: calc(100vw - 48px);
    max-height: calc(100vh - 48px);
  }
  .wrap svg { max-width: 100%; max-height: calc(100vh - 96px); display: block; }
</style>
</head>
<body>
  <div class="wrap">{{svgMarkup}}</div>
</body>
</html>
""";
    }

    private static string BuildErrorHtml(string heading, string detail, AppThemeMode mode)
    {
        var isLight = mode == AppThemeMode.Light;
        var bg = isLight ? "#F8FAFC" : "#11141A";
        var text = isLight ? "#0F172A" : "#E6EDF3";
        var muted = isLight ? "#64748B" : "#8B949E";

        return $$"""
<!DOCTYPE html>
<html lang="ko">
<head>
<meta charset="utf-8" />
<style>
  body {
    margin: 0; height: 100vh; display: flex; flex-direction: column;
    align-items: center; justify-content: center;
    background: {{bg}}; color: {{text}};
    font-family: "Segoe UI", system-ui, sans-serif;
  }
  p { color: {{muted}}; font-size: 13px; max-width: 80vw; word-break: break-all; text-align: center; }
</style>
</head>
<body>
  <h3>{{WebUtility.HtmlEncode(heading)}}</h3>
  <p>{{WebUtility.HtmlEncode(detail)}}</p>
</body>
</html>
""";
    }
}
