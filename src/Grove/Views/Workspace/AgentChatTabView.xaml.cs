using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Grove.Adapters;
using Grove.Core.Core.Domain;
using Grove.Core.ViewModels.Features.Workspace;
using Microsoft.Web.WebView2.Core;

namespace Grove.Views.Workspace;

/// <summary>
/// Claude 대화 탭의 WebView 호스트. 화면(Assets/chat/index.html)은 렌더링만 하고,
/// 이 뷰는 C#과 JS 사이의 JSON 메시지를 중계한다.
/// </summary>
public partial class AgentChatTabView : UserControl
{
    private const string VirtualHostName = "chat.grove.local";

    private AgentChatTabViewModel? _boundVm;
    private bool _isInitialized;
    private bool _isPageReady;
    private Action<string>? _sink;

    public AgentChatTabView()
    {
        InitializeComponent();
        ChatWebView.DefaultBackgroundColor = GetCurrentCanvasColor();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        DataContextChanged += OnDataContextChanged;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _boundVm = DataContext as AgentChatTabViewModel;
        if (App.ThemeService is not null)
        {
            App.ThemeService.ThemeChanged -= OnThemeChanged;
            App.ThemeService.ThemeChanged += OnThemeChanged;
        }

        if (_isInitialized)
        {
            if (_isPageReady)
            {
                AttachAndReplay();
            }

            return;
        }

        try
        {
            var chatDir = Path.Combine(AppContext.BaseDirectory, "Assets", "chat");
            if (!File.Exists(Path.Combine(chatDir, "index.html")))
            {
                ShowFallback($"대화 화면 리소스를 찾을 수 없습니다: {chatDir}");
                return;
            }

            await App.WebViewEnvironment.InitializeWebViewAsync(ChatWebView, GetCurrentCanvasColor());
            var core = ChatWebView.CoreWebView2;
            core.SetVirtualHostNameToFolderMapping(VirtualHostName, chatDir, CoreWebView2HostResourceAccessKind.Allow);
            core.WebMessageReceived += OnWebMessageReceived;

            var theme = CurrentThemeName();
            core.Navigate($"https://{VirtualHostName}/index.html?theme={theme}");
            _isInitialized = true;
        }
        catch (Exception ex)
        {
            ShowFallback($"WebView2 초기화 오류: {ex.Message}");
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        DetachSink();
        if (App.ThemeService is not null)
        {
            App.ThemeService.ThemeChanged -= OnThemeChanged;
        }
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        DetachSink();
        _boundVm = e.NewValue as AgentChatTabViewModel;
        if (_isPageReady)
        {
            AttachAndReplay();
        }
    }

    private void OnThemeChanged(object? sender, AppThemeMode mode)
    {
        Dispatcher.InvokeAsync(() =>
        {
            ChatWebView.DefaultBackgroundColor = GetCurrentCanvasColor();
            Post(new { type = "theme", mode = CurrentThemeName() });
        });
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
            switch (type)
            {
                case "ready":
                    _isPageReady = true;
                    AttachAndReplay();
                    break;

                case "send":
                    var text = root.TryGetProperty("text", out var tx) ? tx.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        _boundVm?.SendUserMessage(text);
                    }

                    break;

                case "permission":
                    var requestId = root.TryGetProperty("requestId", out var rid) ? rid.GetString() : null;
                    if (!string.IsNullOrEmpty(requestId))
                    {
                        var allow = root.TryGetProperty("allow", out var al) && al.ValueKind == JsonValueKind.True;
                        var remember = root.TryGetProperty("remember", out var rm) && rm.ValueKind == JsonValueKind.True;
                        _boundVm?.RespondPermission(requestId, allow, remember);
                    }

                    break;

                case "interrupt":
                    _boundVm?.Interrupt();
                    break;
            }
        }
        catch (JsonException)
        {
            // 형식이 틀린 메시지는 무시한다.
        }
    }

    /// <summary>화면을 비우고 지금까지의 대화를 되감아 보낸 뒤, 이후 이벤트를 실시간으로 받는다.</summary>
    private void AttachAndReplay()
    {
        DetachSink();
        Post(new { type = "reset" });
        Post(new
        {
            type = "init",
            title = _boundVm?.Title ?? string.Empty,
            workingDirectory = _boundVm?.WorkingDirectory ?? string.Empty,
            theme = CurrentThemeName()
        });

        if (_boundVm is null)
        {
            return;
        }

        // 백그라운드 스레드에서 오는 이벤트는 UI 스레드로 넘겨 순서대로 웹뷰에 보낸다.
        _sink = json => Dispatcher.InvokeAsync(() => PostRaw(json));
        foreach (var json in _boundVm.AttachView(_sink))
        {
            PostRaw(json);
        }
    }

    private void DetachSink()
    {
        if (_sink is not null)
        {
            _boundVm?.DetachView(_sink);
            _sink = null;
        }
    }

    private void PostRaw(string json)
    {
        ChatWebView.CoreWebView2?.PostWebMessageAsJson(json);
    }

    private void Post(object payload)
    {
        if (ChatWebView.CoreWebView2 is null)
        {
            return;
        }

        ChatWebView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(payload));
    }

    private void ShowFallback(string message)
    {
        FallbackText.Text = message;
        FallbackBanner.Visibility = Visibility.Visible;
    }

    private static string CurrentThemeName() =>
        App.ThemeService?.CurrentTheme == AppThemeMode.Light ? "light" : "dark";

    private static System.Drawing.Color GetCurrentCanvasColor() =>
        App.ThemeAdapter?.CurrentCanvasDrawingColor ?? WpfThemeAdapter.DarkCanvasDrawingColor;
}
