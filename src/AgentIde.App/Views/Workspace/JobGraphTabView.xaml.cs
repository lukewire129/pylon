using System.IO;
using System.Windows;
using System.Windows.Controls;
using AgentIde.App.Adapters;
using AgentIde.Core.ViewModels.Features.Workspace;
using Microsoft.Web.WebView2.Core;

namespace AgentIde.App.Views.Workspace;

public partial class JobGraphTabView : UserControl
{
    private JobGraphTabViewModel? _boundVm;
    private bool _isInitialized;
    private bool _isNavigationCompleted;

    public JobGraphTabView()
    {
        InitializeComponent();
        GraphWebView.DefaultBackgroundColor = WebView2EnvironmentProvider.AppCanvasBackgroundColor;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        DataContextChanged += OnDataContextChanged;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        AttachViewModel(DataContext as JobGraphTabViewModel);
        if (_isInitialized)
        {
            await PushGraphPayloadAsync();
            return;
        }

        try
        {
            await App.WebViewEnvironment.InitializeWebViewAsync(GraphWebView);
            GraphWebView.CoreWebView2.WebMessageReceived += OnWebMessageReceived;
            GraphWebView.NavigationCompleted += OnNavigationCompleted;

            var htmlPath = Path.Combine(AppContext.BaseDirectory, "Assets", "job-graph.html");
            if (File.Exists(htmlPath))
            {
                var html = await File.ReadAllTextAsync(htmlPath);
                GraphWebView.NavigateToString(html);
            }
            else
            {
                FallbackText.Text = $"그래프 리소스 파일을 찾을 수 없습니다: {htmlPath}";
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
    }

    private async void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        AttachViewModel(e.NewValue as JobGraphTabViewModel);
        if (_isNavigationCompleted)
        {
            await PushGraphPayloadAsync();
        }
    }

    private void AttachViewModel(JobGraphTabViewModel? vm)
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
            _ = PushGraphPayloadAsync();
            return;
        }

        _boundVm?.HandleWebMessage(raw);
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
}
