using System.ComponentModel;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using AgentIde.App.Adapters;
using AgentIde.Core.Core.Domain;
using AgentIde.Core.ViewModels.Features.Workspace;
using Microsoft.Web.WebView2.Core;

namespace AgentIde.App.Views.Workspace;

public partial class MarkdownViewerTabView : UserControl
{
    private readonly DispatcherTimer _previewDebounceTimer;
    private MarkdownViewerTabViewModel? _boundVm;
    private bool _isWebViewInitialized;
    private bool _isDocumentLoaded;
    private bool _isSyncingEditorText;

    public MarkdownViewerTabView()
    {
        InitializeComponent();
        MarkdownWebView.DefaultBackgroundColor = GetCurrentCanvasColor();

        _previewDebounceTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(160)
        };
        _previewDebounceTimer.Tick += OnPreviewDebounceTick;

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        DataContextChanged += OnDataContextChanged;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        AttachViewModel(DataContext as MarkdownViewerTabViewModel);
        if (App.ThemeService is not null)
        {
            App.ThemeService.ThemeChanged -= OnThemeChanged;
            App.ThemeService.ThemeChanged += OnThemeChanged;
        }

        SyncEditorFromViewModel();
        ApplyViewModeLayout();
        ApplyEditorTheme();

        if (!_isWebViewInitialized)
        {
            try
            {
                await App.WebViewEnvironment.InitializeWebViewAsync(MarkdownWebView, GetCurrentCanvasColor());
                MarkdownWebView.NavigationCompleted += OnNavigationCompleted;
                _isWebViewInitialized = true;
            }
            catch
            {
                return;
            }
        }

        NavigateFullMarkdown();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _previewDebounceTimer.Stop();
        DetachViewModel();
        if (App.ThemeService is not null)
        {
            App.ThemeService.ThemeChanged -= OnThemeChanged;
        }
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        AttachViewModel(e.NewValue as MarkdownViewerTabViewModel);
        SyncEditorFromViewModel();
        ApplyViewModeLayout();
        ApplyEditorTheme();

        if (_isWebViewInitialized)
        {
            NavigateFullMarkdown();
        }
    }

    private void AttachViewModel(MarkdownViewerTabViewModel? vm)
    {
        if (ReferenceEquals(_boundVm, vm))
        {
            return;
        }

        DetachViewModel();
        _boundVm = vm;
        if (_boundVm is not null)
        {
            _boundVm.PropertyChanged += OnViewModelPropertyChanged;
            _boundVm.PreviewContentUpdated += OnPreviewContentUpdated;
        }
    }

    private void DetachViewModel()
    {
        if (_boundVm is not null)
        {
            _boundVm.PropertyChanged -= OnViewModelPropertyChanged;
            _boundVm.PreviewContentUpdated -= OnPreviewContentUpdated;
            _boundVm = null;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MarkdownViewerTabViewModel.ViewMode))
        {
            Dispatcher.Invoke(() =>
            {
                ApplyViewModeLayout();
                if (_boundVm?.ShowPreview == true)
                {
                    _ = PushBodyHtmlOrNavigateAsync();
                }

                if (_boundVm?.ShowEditor == true)
                {
                    MarkdownEditor.Focus();
                }
            });
            return;
        }

        if (e.PropertyName == nameof(MarkdownViewerTabViewModel.MarkdownContent))
        {
            Dispatcher.Invoke(SyncEditorFromViewModel);
        }
    }

    private void OnPreviewContentUpdated(object? sender, EventArgs e)
    {
        if (_boundVm?.ShowPreview == true)
        {
            _previewDebounceTimer.Stop();
            _previewDebounceTimer.Start();
        }
    }

    private async void OnPreviewDebounceTick(object? sender, EventArgs e)
    {
        _previewDebounceTimer.Stop();
        await PushBodyHtmlOrNavigateAsync();
    }

    private void OnMarkdownEditorTextChanged(object? sender, EventArgs e)
    {
        if (_isSyncingEditorText || _boundVm is null || _boundVm.IsReadOnly)
        {
            return;
        }

        if (!string.Equals(_boundVm.MarkdownContent, MarkdownEditor.Text, StringComparison.Ordinal))
        {
            _boundVm.MarkdownContent = MarkdownEditor.Text;
        }
    }

    private void OnMarkdownEditorPreviewKeyDown(object sender, KeyEventArgs e)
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

    private void OnThemeChanged(object? sender, AppThemeMode mode)
    {
        Dispatcher.InvokeAsync(async () =>
        {
            ApplyEditorTheme();
            MarkdownWebView.DefaultBackgroundColor = GetCurrentCanvasColor();
            await PushWebViewThemeAsync(mode);
        });
    }

    private async void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        _isDocumentLoaded = e.IsSuccess;
        if (_isDocumentLoaded)
        {
            await PushWebViewThemeAsync(App.ThemeService?.CurrentTheme ?? AppThemeMode.Dark);
        }
    }

    private void SyncEditorFromViewModel()
    {
        if (_boundVm is null)
        {
            return;
        }

        if (string.Equals(MarkdownEditor.Text, _boundVm.MarkdownContent, StringComparison.Ordinal))
        {
            return;
        }

        _isSyncingEditorText = true;
        MarkdownEditor.Text = _boundVm.MarkdownContent;
        _isSyncingEditorText = false;
    }

    private void ApplyViewModeLayout()
    {
        var mode = _boundVm?.ViewMode ?? MarkdownViewMode.Preview;
        switch (mode)
        {
            case MarkdownViewMode.Edit:
                EditorColumn.Width = new GridLength(1, GridUnitType.Star);
                EditorColumn.MinWidth = 0;
                SplitterColumn.Width = new GridLength(0);
                PreviewColumn.Width = new GridLength(0);
                PreviewColumn.MinWidth = 0;
                break;

            case MarkdownViewMode.Split:
                EditorColumn.Width = new GridLength(1, GridUnitType.Star);
                EditorColumn.MinWidth = 220;
                SplitterColumn.Width = new GridLength(4);
                PreviewColumn.Width = new GridLength(1, GridUnitType.Star);
                PreviewColumn.MinWidth = 220;
                break;

            default:
                EditorColumn.Width = new GridLength(0);
                EditorColumn.MinWidth = 0;
                SplitterColumn.Width = new GridLength(0);
                PreviewColumn.Width = new GridLength(1, GridUnitType.Star);
                PreviewColumn.MinWidth = 0;
                break;
        }
    }

    private void ApplyEditorTheme()
    {
        var mode = App.ThemeService?.CurrentTheme ?? AppThemeMode.Dark;
        WpfThemeAdapter.ApplyAvalonEditorTheme(MarkdownEditor, ".md", mode);
    }

    private void NavigateFullMarkdown()
    {
        if (_boundVm is null || MarkdownWebView.CoreWebView2 is null)
        {
            return;
        }

        _isDocumentLoaded = false;
        MarkdownWebView.NavigateToString(_boundVm.RenderedHtml);
    }

    private async Task PushBodyHtmlOrNavigateAsync()
    {
        if (_boundVm is null || MarkdownWebView.CoreWebView2 is null)
        {
            return;
        }

        if (!_isDocumentLoaded)
        {
            NavigateFullMarkdown();
            return;
        }

        try
        {
            var encodedBody = JsonSerializer.Serialize(_boundVm.RenderedBodyHtml);
            await MarkdownWebView.ExecuteScriptAsync($"window.AgentIdeMarkdown && window.AgentIdeMarkdown.setBodyHtml({encodedBody});");
        }
        catch
        {
            NavigateFullMarkdown();
        }
    }

    private async Task PushWebViewThemeAsync(AppThemeMode mode)
    {
        if (!_isDocumentLoaded || MarkdownWebView.CoreWebView2 is null)
        {
            return;
        }

        try
        {
            var themeArg = mode == AppThemeMode.Light ? "light" : "dark";
            await MarkdownWebView.ExecuteScriptAsync($"window.AgentIdeMarkdown && window.AgentIdeMarkdown.setTheme('{themeArg}');");
        }
        catch
        {
            // Ignore transient script calls.
        }
    }

    private static System.Drawing.Color GetCurrentCanvasColor()
    {
        return App.ThemeAdapter?.CurrentCanvasDrawingColor ?? WpfThemeAdapter.DarkCanvasDrawingColor;
    }
}
