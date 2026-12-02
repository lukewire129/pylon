using System.Windows;
using System.Windows.Controls;
using AgentIde.App.Adapters;
using AgentIde.Core.ViewModels.Features.Workspace;

namespace AgentIde.App.Views.Workspace;

public partial class MarkdownViewerTabView : UserControl
{
    private bool _isInitialized;

    public MarkdownViewerTabView()
    {
        InitializeComponent();
        MarkdownWebView.DefaultBackgroundColor = WebView2EnvironmentProvider.AppCanvasBackgroundColor;
        Loaded += OnLoaded;
        DataContextChanged += OnDataContextChanged;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized)
        {
            try
            {
                await App.WebViewEnvironment.InitializeWebViewAsync(MarkdownWebView);
                _isInitialized = true;
            }
            catch
            {
                return;
            }
        }

        RenderCurrentMarkdown();
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_isInitialized)
        {
            RenderCurrentMarkdown();
        }
    }

    private void RenderCurrentMarkdown()
    {
        if (DataContext is MarkdownViewerTabViewModel vm && MarkdownWebView.CoreWebView2 is not null)
        {
            MarkdownWebView.NavigateToString(vm.RenderedHtml);
        }
    }
}
