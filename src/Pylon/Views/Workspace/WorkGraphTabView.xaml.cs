using System.IO;
using System.Windows;
using System.Windows.Controls;
using Pylon.Adapters;
using Pylon.Core.Domain;
using Pylon.Core.ViewModels.Features.Workspace;
using Microsoft.Web.WebView2.Core;

namespace Pylon.Views.Workspace;

public partial class WorkGraphTabView : UserControl
{
    private WorkGraphTabViewModel? _boundVm;
    private bool _isInitializing;
    private bool _isInitialized;
    private bool _isNavigationCompleted;
    private bool _isDisposed;
    private bool _hasPendingGraphUpdate;
    private bool _hasPendingThemeUpdate;

    public WorkGraphTabView()
    {
        InitializeComponent();
        GraphWebView.DefaultBackgroundColor = GetCurrentCanvasColor();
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

        AttachViewModel(DataContext as WorkGraphTabViewModel);
        if (App.ThemeService is not null)
        {
            App.ThemeService.ThemeChanged -= OnThemeChanged;
            App.ThemeService.ThemeChanged += OnThemeChanged;
        }

        if (!IsVisible)
        {
            return;
        }

        if (_isInitialized)
        {
            WebView2EnvironmentProvider.ResumeIfSuspended(GraphWebView);
            _hasPendingThemeUpdate = false;
            _hasPendingGraphUpdate = false;
            await PushThemeAsync();
            await PushGraphPayloadAsync();
            return;
        }

        await EnsureInitializedAsync();
    }

    private async void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_isDisposed)
        {
            return;
        }

        if (IsVisible)
        {
            if (!_isInitialized)
            {
                await EnsureInitializedAsync();
                return;
            }

            WebView2EnvironmentProvider.ResumeIfSuspended(GraphWebView);
            if (_hasPendingThemeUpdate)
            {
                _hasPendingThemeUpdate = false;
                await PushThemeAsync();
            }

            if (_hasPendingGraphUpdate)
            {
                _hasPendingGraphUpdate = false;
                await PushGraphPayloadAsync();
            }

            return;
        }

        if (_isInitialized)
        {
            ScheduleSuspendIfHidden();
        }
    }

    private async Task EnsureInitializedAsync()
    {
        if (_isInitialized || _isInitializing || _isDisposed)
        {
            return;
        }

        _isInitializing = true;
        try
        {
            await App.WebViewEnvironment.InitializeWebViewAsync(GraphWebView, GetCurrentCanvasColor());
            if (_isDisposed || GraphWebView.CoreWebView2 is null)
            {
                return;
            }

            GraphWebView.CoreWebView2.NavigationStarting += OnNavigationStarting;
            GraphWebView.CoreWebView2.FrameNavigationStarting += OnFrameNavigationStarting;
            GraphWebView.CoreWebView2.NewWindowRequested += OnNewWindowRequested;
            GraphWebView.CoreWebView2.WebMessageReceived += OnWebMessageReceived;
            GraphWebView.NavigationCompleted += OnNavigationCompleted;

            var htmlPath = Path.Combine(AppContext.BaseDirectory, "Assets", "work-graph.html");
            if (File.Exists(htmlPath))
            {
                var html = await File.ReadAllTextAsync(htmlPath);
                if (_isDisposed || GraphWebView.CoreWebView2 is null)
                {
                    return;
                }

                GraphWebView.NavigateToString(html);
            }
            else
            {
                FallbackText.Text = $"작업 그래프 리소스 파일을 찾을 수 없습니다: {htmlPath}";
                FallbackBanner.Visibility = Visibility.Visible;
            }

            _isInitialized = true;
            if (!IsVisible)
            {
                ScheduleSuspendIfHidden();
            }
        }
        catch (Exception ex)
        {
            if (!_isDisposed)
            {
                FallbackText.Text = $"WebView2 초기화 오류: {ex.Message}";
                FallbackBanner.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            _isInitializing = false;
        }
    }

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (!WebView2EnvironmentProvider.IsAllowedInternalNavigation(e.Uri))
        {
            e.Cancel = true;
            WebView2EnvironmentProvider.OpenExternalWebLink(e.Uri);
        }
    }

    private void OnFrameNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (!WebView2EnvironmentProvider.IsAllowedInternalNavigation(e.Uri))
        {
            e.Cancel = true;
        }
    }

    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        WebView2EnvironmentProvider.OpenExternalWebLink(e.Uri);
    }

    private void ScheduleSuspendIfHidden()
    {
        _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, async () =>
        {
            if (!_isDisposed && !IsVisible && _isInitialized)
            {
                await WebView2EnvironmentProvider.TrySuspendWhenHiddenAsync(GraphWebView);
            }
        });
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isDisposed = true;
        _isNavigationCompleted = false;
        DetachViewModel();
        if (App.ThemeService is not null)
        {
            App.ThemeService.ThemeChanged -= OnThemeChanged;
        }

        try
        {
            if (GraphWebView.CoreWebView2 is not null)
            {
                GraphWebView.CoreWebView2.NavigationStarting -= OnNavigationStarting;
                GraphWebView.CoreWebView2.FrameNavigationStarting -= OnFrameNavigationStarting;
                GraphWebView.CoreWebView2.NewWindowRequested -= OnNewWindowRequested;
                GraphWebView.CoreWebView2.WebMessageReceived -= OnWebMessageReceived;
            }

            GraphWebView.NavigationCompleted -= OnNavigationCompleted;
            GraphWebView.Dispose();
        }
        catch
        {
            // Ignore shutdown disposal races.
        }
    }

    private async void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_isDisposed)
        {
            return;
        }

        AttachViewModel(e.NewValue as WorkGraphTabViewModel);
        if (_isNavigationCompleted)
        {
            if (IsVisible)
            {
                await PushThemeAsync();
                await PushGraphPayloadAsync();
            }
            else
            {
                _hasPendingThemeUpdate = true;
                _hasPendingGraphUpdate = true;
            }
        }
    }

    private void OnThemeChanged(object? sender, AppThemeMode mode)
    {
        if (_isDisposed)
        {
            return;
        }

        Dispatcher.InvokeAsync(async () =>
        {
            if (_isDisposed)
            {
                return;
            }

            GraphWebView.DefaultBackgroundColor = GetCurrentCanvasColor();
            if (IsVisible)
            {
                await PushThemeAsync();
            }
            else
            {
                _hasPendingThemeUpdate = true;
            }
        });
    }

    private void AttachViewModel(WorkGraphTabViewModel? vm)
    {
        if (ReferenceEquals(_boundVm, vm))
        {
            return;
        }

        DetachViewModel();
        _boundVm = vm;
        if (_boundVm is not null)
        {
            _boundVm.GraphDataUpdated += OnGraphDataUpdated;
        }
    }

    private void DetachViewModel()
    {
        if (_boundVm is not null)
        {
            _boundVm.GraphDataUpdated -= OnGraphDataUpdated;
            _boundVm = null;
        }
    }

    private async void OnGraphDataUpdated(object? sender, EventArgs e)
    {
        if (!IsVisible)
        {
            _hasPendingGraphUpdate = true;
            return;
        }

        await PushGraphPayloadAsync();
    }

    private async void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (_isDisposed)
        {
            return;
        }

        _isNavigationCompleted = true;
        await PushThemeAsync();
        await PushGraphPayloadAsync();
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (_isDisposed)
        {
            return;
        }

        var raw = e.TryGetWebMessageAsString();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        if (raw.Contains("\"graphReady\"", StringComparison.Ordinal))
        {
            _ = Dispatcher.InvokeAsync(async () =>
            {
                if (_isDisposed)
                {
                    return;
                }

                await PushThemeAsync();
                await PushGraphPayloadAsync();
            });
            return;
        }

        _boundVm?.HandleWebMessage(raw);
    }

    private async Task PushThemeAsync()
    {
        if (_isDisposed || !_isNavigationCompleted || GraphWebView.CoreWebView2 is null)
        {
            return;
        }

        try
        {
            var themeArg = App.ThemeService?.CurrentTheme == AppThemeMode.Light ? "light" : "dark";
            await GraphWebView.ExecuteScriptAsync($"window.PylonGraph && window.PylonGraph.setTheme('{themeArg}');");
        }
        catch
        {
            // Ignore transient script calls during tab transitions.
        }
    }

    private async Task PushGraphPayloadAsync()
    {
        if (_isDisposed || !_isNavigationCompleted || _boundVm is null || GraphWebView.CoreWebView2 is null)
        {
            return;
        }

        try
        {
            var script = $"window.PylonGraph && window.PylonGraph.setPayload({_boundVm.GraphJson});";
            await GraphWebView.ExecuteScriptAsync(script);
        }
        catch
        {
            // Ignore transient script calls during tab transitions.
        }
    }

    private static System.Drawing.Color GetCurrentCanvasColor()
    {
        return App.ThemeAdapter?.CurrentCanvasDrawingColor ?? WpfThemeAdapter.DarkCanvasDrawingColor;
    }
}
