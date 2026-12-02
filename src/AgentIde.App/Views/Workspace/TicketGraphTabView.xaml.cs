using System.IO;
using System.Windows;
using System.Windows.Controls;
using AgentIde.App.Adapters;
using AgentIde.Core.Core.Domain;
using AgentIde.Core.ViewModels.Features.Workspace;
using Microsoft.Web.WebView2.Core;

namespace AgentIde.App.Views.Workspace;

public partial class TicketGraphTabView : UserControl
{
    private TicketGraphTabViewModel? _boundVm;
    private bool _isInitialized;
    private bool _isNavigationCompleted;

    public TicketGraphTabView()
    {
        InitializeComponent();
        GraphWebView.DefaultBackgroundColor = GetCurrentCanvasColor();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        DataContextChanged += OnDataContextChanged;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        AttachViewModel(DataContext as TicketGraphTabViewModel);
        if (App.ThemeService is not null)
        {
            App.ThemeService.ThemeChanged -= OnThemeChanged;
            App.ThemeService.ThemeChanged += OnThemeChanged;
        }

        if (_isInitialized)
        {
            await PushThemeAsync();
            await PushGraphPayloadAsync();
            return;
        }

        try
        {
            await App.WebViewEnvironment.InitializeWebViewAsync(GraphWebView, GetCurrentCanvasColor());
            GraphWebView.CoreWebView2.WebMessageReceived += OnWebMessageReceived;
            GraphWebView.NavigationCompleted += OnNavigationCompleted;

            var htmlPath = Path.Combine(AppContext.BaseDirectory, "Assets", "ticket-graph.html");
            if (File.Exists(htmlPath))
            {
                var html = await File.ReadAllTextAsync(htmlPath);
                GraphWebView.NavigateToString(html);
            }
            else
            {
                FallbackText.Text = $"티켓 그래프 리소스 파일을 찾을 수 없습니다: {htmlPath}";
                FallbackBanner.Visibility = Visibility.Visible;
            }

            _isInitialized = true;
        }
        catch (Exception ex)
        {
            FallbackText.Text = $"WebView2 초기화 오류: {ex.Message}";
            FallbackBanner.Visibility = Visibility.Visible;
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        DetachViewModel();
        if (App.ThemeService is not null)
        {
            App.ThemeService.ThemeChanged -= OnThemeChanged;
        }
    }

    private async void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        AttachViewModel(e.NewValue as TicketGraphTabViewModel);
        if (_isNavigationCompleted)
        {
            await PushThemeAsync();
            await PushGraphPayloadAsync();
        }
    }

    private void OnThemeChanged(object? sender, AppThemeMode mode)
    {
        Dispatcher.InvokeAsync(async () =>
        {
            GraphWebView.DefaultBackgroundColor = GetCurrentCanvasColor();
            await PushThemeAsync();
        });
    }

    private void AttachViewModel(TicketGraphTabViewModel? vm)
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
        await PushGraphPayloadAsync();
    }

    private async void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        _isNavigationCompleted = true;
        await PushThemeAsync();
        await PushGraphPayloadAsync();
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        var raw = e.TryGetWebMessageAsString();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        if (raw.Contains("\"graphReady\"", StringComparison.Ordinal))
        {
            _ = Dispatcher.InvokeAsync(async () =>
            {
                await PushThemeAsync();
                await PushGraphPayloadAsync();
            });
            return;
        }

        _boundVm?.HandleWebMessage(raw);
    }

    private async Task PushThemeAsync()
    {
        if (!_isNavigationCompleted || GraphWebView.CoreWebView2 is null)
        {
            return;
        }

        try
        {
            var themeArg = App.ThemeService?.CurrentTheme == AppThemeMode.Light ? "light" : "dark";
            await GraphWebView.ExecuteScriptAsync($"window.AgentIdeGraph && window.AgentIdeGraph.setTheme('{themeArg}');");
        }
        catch
        {
            // Ignore transient script calls during tab transitions.
        }
    }

    private async Task PushGraphPayloadAsync()
    {
        if (!_isNavigationCompleted || _boundVm is null || GraphWebView.CoreWebView2 is null)
        {
            return;
        }

        try
        {
            var script = $"window.AgentIdeGraph && window.AgentIdeGraph.setPayload({_boundVm.GraphJson});";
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
