using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using AgentIde.App.Adapters;
using AgentIde.Core.Core.Domain;
using AgentIde.Core.ViewModels.Features.Workspace;
using Microsoft.Web.WebView2.Core;

namespace AgentIde.App.Views.Workspace;

public partial class TerminalTabView : UserControl
{
    private const string VirtualHostName = "xterm.agentide.local";

    private TerminalTabViewModel? _boundVm;
    private bool _isInitializing;
    private bool _isWebViewReady;
    private bool _isTerminalReady;
    private bool _isDisposed;

    public TerminalTabView()
    {
        InitializeComponent();
        TerminalWebView.DefaultBackgroundColor = GetCurrentCanvasColor();

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += OnIsVisibleChanged;
        DataContextChanged += OnDataContextChanged;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        AttachViewModel(DataContext as TerminalTabViewModel);
        SubscribeTheme();

        if (IsVisible)
        {
            await EnsureInitializedAsync();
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
                PostControlMessage("focus");
                TerminalWebView.Focus();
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

            TerminalWebView.CoreWebView2.SetVirtualHostNameToFolderMapping(
                VirtualHostName,
                xtermDir,
                CoreWebView2HostResourceAccessKind.Allow);

            TerminalWebView.CoreWebView2.WebMessageReceived += OnWebMessageReceived;

            var themeParam = App.ThemeService?.CurrentTheme == AppThemeMode.Light ? "light" : "dark";
            TerminalWebView.CoreWebView2.Navigate($"https://{VirtualHostName}/terminal.html?theme={themeParam}");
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

        DetachViewModel();
        _boundVm = vm;
        if (_boundVm is not null)
        {
            _boundVm.OutputChunkReceived += OnOutputChunkReceived;
            if (_isTerminalReady)
            {
                FlushInitialOutput();
            }
        }
    }

    private void DetachViewModel()
    {
        if (_boundVm is not null)
        {
            _boundVm.OutputChunkReceived -= OnOutputChunkReceived;
            _boundVm.DetachRenderer();
            _boundVm = null;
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
            if (string.Equals(type, "input", StringComparison.Ordinal))
            {
                var data = root.TryGetProperty("data", out var dataProp) ? dataProp.GetString() : null;
                if (!string.IsNullOrEmpty(data) && _boundVm is not null)
                {
                    _ = _boundVm.SendRawInputAsync(data);
                }

                return;
            }

            if (string.Equals(type, "resize", StringComparison.Ordinal))
            {
                var cols = root.TryGetProperty("cols", out var colsProp) ? colsProp.GetInt32() : 120;
                var rows = root.TryGetProperty("rows", out var rowsProp) ? rowsProp.GetInt32() : 30;
                _boundVm?.ResizeTerminal(cols, rows);
                return;
            }

            if (string.Equals(type, "ready", StringComparison.Ordinal))
            {
                var cols = root.TryGetProperty("cols", out var colsProp) ? colsProp.GetInt32() : 120;
                var rows = root.TryGetProperty("rows", out var rowsProp) ? rowsProp.GetInt32() : 30;
                _isTerminalReady = true;

                _boundVm?.ResizeTerminal(cols, rows);
                PushCurrentTheme();
                FlushInitialOutput();

                if (IsVisible)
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

    private void FlushInitialOutput()
    {
        if (_boundVm is null || !_isTerminalReady || _isDisposed)
        {
            return;
        }

        var initial = _boundVm.AttachRendererAndTakeInitialOutput();
        if (!string.IsNullOrEmpty(initial))
        {
            PostOutputToTerminal(initial);
        }
    }

    private void OnOutputChunkReceived(object? sender, string chunk)
    {
        if (_isDisposed || !_isTerminalReady || string.IsNullOrEmpty(chunk))
        {
            return;
        }

        Dispatcher.InvokeAsync(() => PostOutputToTerminal(chunk));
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
