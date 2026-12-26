using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;
using Pylon.Adapters;
using Pylon.Core.Domain;
using Pylon.Core.ViewModels.Features.Workspace;

namespace Pylon.Views.Workspace;

public partial class TeamOfficeTabView : UserControl
{
    private static readonly System.Drawing.Color StudioFloorColor = System.Drawing.Color.FromArgb(0xFF, 0x17, 0x14, 0x12);

    private TeamOfficeTabViewModel? _boundVm;
    private bool _isInitializing;
    private bool _isInitialized;
    private bool _isNavigationCompleted;
    private bool _isDisposed;
    private bool _hasPendingStatePush;

    public TeamOfficeTabView()
    {
        InitializeComponent();
        OfficeWebView.DefaultBackgroundColor = StudioFloorColor;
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

        AttachViewModel(DataContext as TeamOfficeTabViewModel);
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
            WebView2EnvironmentProvider.ResumeIfSuspended(OfficeWebView);
            _hasPendingStatePush = false;
            PushCurrentState();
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

            WebView2EnvironmentProvider.ResumeIfSuspended(OfficeWebView);
            if (_hasPendingStatePush)
            {
                _hasPendingStatePush = false;
                PushCurrentState();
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
            await App.WebViewEnvironment.InitializeWebViewAsync(OfficeWebView, StudioFloorColor);
            if (_isDisposed || OfficeWebView.CoreWebView2 is null)
            {
                return;
            }

            OfficeWebView.CoreWebView2.WebMessageReceived += OnWebMessageReceived;
            OfficeWebView.NavigationCompleted += OnNavigationCompleted;

            var htmlPath = Path.Combine(AppContext.BaseDirectory, "Assets", "team-office.html");
            if (File.Exists(htmlPath))
            {
                var html = await File.ReadAllTextAsync(htmlPath);
                if (_isDisposed || OfficeWebView.CoreWebView2 is null)
                {
                    return;
                }

                OfficeWebView.NavigateToString(html);
            }
            else
            {
                FallbackText.Text = $"팀 오피스 리소스 파일을 찾을 수 없습니다: {htmlPath}";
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

    private void ScheduleSuspendIfHidden()
    {
        _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, async () =>
        {
            if (!_isDisposed && !IsVisible && _isInitialized)
            {
                await WebView2EnvironmentProvider.TrySuspendWhenHiddenAsync(OfficeWebView);
            }
        });
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        // WPF fires Unloaded during temporary visual-tree detachments (splitting, moving, or switching tabs).
        // Detach theme listeners and suspend while hidden, but only dispose WebView2 when the tab itself is closed.
        if (App.ThemeService is not null)
        {
            App.ThemeService.ThemeChanged -= OnThemeChanged;
        }

        if (_isInitialized)
        {
            ScheduleSuspendIfHidden();
        }
    }

    private void DisposeWebView()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        _isNavigationCompleted = false;
        DetachViewModel();
        if (App.ThemeService is not null)
        {
            App.ThemeService.ThemeChanged -= OnThemeChanged;
        }

        try
        {
            if (OfficeWebView.CoreWebView2 is not null)
            {
                OfficeWebView.CoreWebView2.WebMessageReceived -= OnWebMessageReceived;
            }

            OfficeWebView.NavigationCompleted -= OnNavigationCompleted;
            OfficeWebView.Dispose();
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

        AttachViewModel(e.NewValue as TeamOfficeTabViewModel);
        if (_isNavigationCompleted)
        {
            if (IsVisible)
            {
                PushCurrentState();
            }
            else
            {
                _hasPendingStatePush = true;
            }
        }
    }

    private void OnThemeChanged(object? sender, AppThemeMode mode)
    {
        if (_isDisposed)
        {
            return;
        }

        Dispatcher.InvokeAsync(() =>
        {
            if (!_isDisposed)
            {
                _boundVm?.UpdateTheme(mode);
            }
        });
    }

    private void AttachViewModel(TeamOfficeTabViewModel? vm)
    {
        if (ReferenceEquals(_boundVm, vm))
        {
            return;
        }

        DetachViewModel();
        _boundVm = vm;
        if (_boundVm is not null)
        {
            _boundVm.WebMessageOutbound += OnWebMessageOutbound;
            _boundVm.Closed += OnViewModelClosed;
        }
    }

    private void DetachViewModel()
    {
        if (_boundVm is not null)
        {
            _boundVm.WebMessageOutbound -= OnWebMessageOutbound;
            _boundVm.Closed -= OnViewModelClosed;
            _boundVm = null;
        }
    }

    private void OnViewModelClosed(object? sender, EventArgs e)
    {
        // Defer disposal so WPF DataTemplate reuse updates DataContext/_boundVm first.
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
        {
            if (!_isDisposed && !IsLoaded && ReferenceEquals(_boundVm, sender))
            {
                DisposeWebView();
            }
        });
    }

    private void OnWebMessageOutbound(object? sender, string jsonEnvelope)
    {
        if (_isDisposed)
        {
            return;
        }

        Dispatcher.InvokeAsync(() =>
        {
            if (_isDisposed || !_isNavigationCompleted || OfficeWebView.CoreWebView2 is null)
            {
                _hasPendingStatePush = true;
                return;
            }

            if (!IsVisible)
            {
                _hasPendingStatePush = true;
                return;
            }

            PostJsonToWebView(jsonEnvelope);
        });
    }

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (_isDisposed)
        {
            return;
        }

        _isNavigationCompleted = true;
        PushCurrentState();
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (_isDisposed)
        {
            return;
        }

        var raw = e.TryGetWebMessageAsString();
        if (string.IsNullOrWhiteSpace(raw) || _boundVm is null)
        {
            return;
        }

        _ = _boundVm.HandleWebMessageAsync(raw);
    }

    private void PushCurrentState()
    {
        if (_isDisposed || !_isNavigationCompleted || _boundVm is null || OfficeWebView.CoreWebView2 is null)
        {
            return;
        }

        PostJsonToWebView(_boundVm.StateEnvelopeJson);
    }

    private void PostJsonToWebView(string jsonEnvelope)
    {
        if (_isDisposed || OfficeWebView.CoreWebView2 is null || string.IsNullOrWhiteSpace(jsonEnvelope))
        {
            return;
        }

        try
        {
            OfficeWebView.CoreWebView2.PostWebMessageAsJson(jsonEnvelope);
        }
        catch
        {
            // Ignore transient bridge errors during tab disposal or transitions.
        }
    }
}
