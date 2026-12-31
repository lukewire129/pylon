using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Pylon;
using Pylon.Adapters;
using Pylon.Core.Chat;
using Pylon.Core.Domain;
using Pylon.Core.ViewModels.Features.Workspace;
using Pylon.Core.ViewModels.Shell;
using Microsoft.Web.WebView2.Core;

namespace Pylon.Views.Workspace;

/// <summary>
/// Claude 대화 탭의 WebView 호스트. 화면(Assets/chat/index.html)은 렌더링만 하고,
/// 이 뷰는 C#과 JS 사이의 JSON 메시지를 중계한다.
/// </summary>
public partial class AgentChatTabView : UserControl
{
    private const string VirtualHostName = "chat.pylon.local";

    private readonly WebView2CornerClipper _cornerClipper;
    private AgentChatTabViewModel? _boundVm;
    private bool _isInitializing;
    private bool _isInitialized;
    private bool _isPageReady;
    private bool _isDisposed;
    private bool _isDetachedWhileHidden;
    private Action<string>? _sink;

    public AgentChatTabView()
    {
        InitializeComponent();
        ChatWebView.DefaultBackgroundColor = GetCurrentCanvasColor();
        _cornerClipper = new WebView2CornerClipper(ChatWebView);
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

        _boundVm = DataContext as AgentChatTabViewModel;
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
            WebView2EnvironmentProvider.ResumeIfSuspended(ChatWebView);
            if (_isPageReady)
            {
                _isDetachedWhileHidden = false;
                AttachAndReplay();
            }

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

            WebView2EnvironmentProvider.ResumeIfSuspended(ChatWebView);
            if (_isPageReady && (_isDetachedWhileHidden || _sink is null))
            {
                _isDetachedWhileHidden = false;
                AttachAndReplay();
            }

            return;
        }

        if (_isInitialized)
        {
            if (_isPageReady)
            {
                DetachSink();
                _isDetachedWhileHidden = true;
            }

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
            var chatDir = Path.Combine(AppContext.BaseDirectory, "Assets", "chat");
            if (!File.Exists(Path.Combine(chatDir, "index.html")))
            {
                ShowFallback($"대화 화면 리소스를 찾을 수 없습니다: {chatDir}");
                return;
            }

            await App.WebViewEnvironment.InitializeWebViewAsync(ChatWebView, GetCurrentCanvasColor());
            if (_isDisposed || ChatWebView.CoreWebView2 is null)
            {
                return;
            }

            var core = ChatWebView.CoreWebView2;
            core.SetVirtualHostNameToFolderMapping(VirtualHostName, chatDir, CoreWebView2HostResourceAccessKind.Allow);
            core.NavigationStarting += OnNavigationStarting;
            core.FrameNavigationStarting += OnFrameNavigationStarting;
            core.NewWindowRequested += OnNewWindowRequested;
            core.WebMessageReceived += OnWebMessageReceived;

            var theme = CurrentThemeName();
            core.Navigate($"https://{VirtualHostName}/index.html?theme={theme}");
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
                ShowFallback($"WebView2 초기화 오류: {ex.Message}");
            }
        }
        finally
        {
            _isInitializing = false;
        }
    }

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (!WebView2EnvironmentProvider.IsAllowedInternalNavigation(e.Uri, VirtualHostName))
        {
            e.Cancel = true;
            WebView2EnvironmentProvider.OpenExternalWebLink(e.Uri);
        }
    }

    private void OnFrameNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (!WebView2EnvironmentProvider.IsAllowedInternalNavigation(e.Uri, VirtualHostName))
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
                await WebView2EnvironmentProvider.TrySuspendWhenHiddenAsync(ChatWebView);
            }
        });
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isDisposed = true;
        _isPageReady = false;
        _cornerClipper.Dispose();
        DetachSink();
        if (App.ThemeService is not null)
        {
            App.ThemeService.ThemeChanged -= OnThemeChanged;
        }

        try
        {
            if (ChatWebView.CoreWebView2 is { } core)
            {
                core.NavigationStarting -= OnNavigationStarting;
                core.FrameNavigationStarting -= OnFrameNavigationStarting;
                core.NewWindowRequested -= OnNewWindowRequested;
                core.WebMessageReceived -= OnWebMessageReceived;
            }

            ChatWebView.Dispose();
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

        DetachSink();
        _boundVm = e.NewValue as AgentChatTabViewModel;
        if (_isPageReady)
        {
            if (IsVisible)
            {
                _isDetachedWhileHidden = false;
                AttachAndReplay();
            }
            else
            {
                _isDetachedWhileHidden = true;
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
            if (_isDisposed)
            {
                return;
            }

            ChatWebView.DefaultBackgroundColor = GetCurrentCanvasColor();
            if (IsVisible && _isPageReady)
            {
                Post(new { type = "theme", mode = CurrentThemeName() });
            }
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
                    if (IsVisible)
                    {
                        _isDetachedWhileHidden = false;
                        AttachAndReplay();
                    }
                    else
                    {
                        _isDetachedWhileHidden = true;
                        ScheduleSuspendIfHidden();
                    }

                    break;

                case "send":
                    var text = root.TryGetProperty("text", out var tx) ? tx.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(text) && _boundVm is not null)
                    {
                        var mentions = ParseMentionSelections(root);
                        if (mentions.Count > 0 && Shell() is { } mentionShell)
                        {
                            var dispatch = mentionShell.SendChatMessageWithMentions(_boundVm, text, mentions);
                            if (!dispatch.Ok && !string.IsNullOrWhiteSpace(dispatch.Message))
                            {
                                Post(new { type = "notice", message = dispatch.Message });
                            }
                        }
                        else
                        {
                            _boundVm.SendUserMessage(text);
                        }
                    }

                    break;

                case "switchAgent":
                    var targetAgent = root.TryGetProperty("agent", out var ag) ? ag.GetString() : null;
                    if (_boundVm is { } switchVm)
                    {
                        _ = Dispatcher.BeginInvoke(() =>
                        {
                            if (!_isDisposed && Shell() is { } switchShell)
                            {
                                var switchRes = switchShell.SwitchChatAgent(switchVm, targetAgent);
                                if (!switchRes.Ok && !string.IsNullOrWhiteSpace(switchRes.Message))
                                {
                                    Post(new { type = "notice", message = switchRes.Message });
                                }
                            }
                        });
                    }

                    break;

                case "listMentions":
                    PostChatMentions();
                    break;

                case "continueGuest":
                    if (_boundVm is { } guestVm)
                    {
                        var gKind = root.TryGetProperty("kind", out var gk) ? gk.GetString() : null;
                        var gPath = root.TryGetProperty("targetPath", out var gp) && gp.ValueKind == JsonValueKind.String ? gp.GetString() : null;
                        var gAgent = root.TryGetProperty("agent", out var ga) ? ga.GetString() : null;
                        _ = Dispatcher.BeginInvoke(() =>
                        {
                            if (!_isDisposed && Shell() is { } guestShell)
                            {
                                var contRes = guestShell.ContinueGuestConversation(guestVm, gKind, gPath, gAgent);
                                if (!contRes.Ok && !string.IsNullOrWhiteSpace(contRes.Message))
                                {
                                    Post(new { type = "notice", message = contRes.Message });
                                }
                            }
                        });
                    }

                    break;

                case "focusChat":
                    var focusKey = root.TryGetProperty("tabKey", out var fk) ? fk.GetString() : null;
                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (!_isDisposed)
                        {
                            Shell()?.FocusChatByTabKey(focusKey);
                        }
                    });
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

                case "setMode":
                    // mode 가 null 이면 "사용자 설정 따름".
                    var mode = root.TryGetProperty("mode", out var md) && md.ValueKind == JsonValueKind.String ? md.GetString() : null;
                    _boundVm?.SetPermissionMode(mode);
                    break;

                case "slashCatalog":
                    _boundVm?.RequestSlashCatalog();
                    break;

                case "mcpStatus":
                    _boundVm?.RequestMcpStatus();
                    break;

                case "sessionInfo":
                    _boundVm?.RequestSessionInfo();
                    break;

                case "mcpAction":
                    var mcpAction = root.TryGetProperty("action", out var ma) ? ma.GetString() : null;
                    var mcpServer = root.TryGetProperty("name", out var mn) ? mn.GetString() : null;
                    var mcpEnabled = root.TryGetProperty("enabled", out var me) && me.ValueKind == JsonValueKind.True;
                    if (mcpAction is "reconnect" or "toggle" && !string.IsNullOrEmpty(mcpServer))
                    {
                        _boundVm?.McpAction(mcpAction, mcpServer, mcpEnabled);
                    }

                    break;

                case "setModel":
                    var modelValue = root.TryGetProperty("value", out var mv) && mv.ValueKind == JsonValueKind.String ? mv.GetString() : null;
                    _boundVm?.SetModel(modelValue);
                    break;

                case "newChat":
                    _boundVm?.NewConversation();
                    break;

                case "prefixStart":
                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (!_isDisposed)
                        {
                            (Window.GetWindow(this) as Pylon.Windows.MainWindow)?.BeginPrefixMode();
                        }
                    });
                    break;

                case "prefixKey":
                {
                    var keyCode = root.TryGetProperty("code", out var kc) ? kc.GetString() : null;
                    var withShift = root.TryGetProperty("shift", out var ks) && ks.ValueKind == JsonValueKind.True;
                    var withCtrl = root.TryGetProperty("ctrl", out var kct) && kct.ValueKind == JsonValueKind.True;
                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (_isDisposed)
                        {
                            return;
                        }

                        if (Window.GetWindow(this) is Pylon.Windows.MainWindow shortcutWindow)
                        {
                            var more = shortcutWindow.HandleForwardedShortcutKey(keyCode ?? string.Empty, withShift, withCtrl);
                            Post(new { type = "keyCapture", active = more });
                        }
                        else
                        {
                            Post(new { type = "keyCapture", active = false });
                        }
                    });

                    break;
                }

                case "listSessions":
                    PostSessionList();
                    break;

                case "listChatPeers":
                    PostChatPeers();
                    break;

                case "sendToChat":
                {
                    var sendTarget = root.TryGetProperty("target", out var st) ? st.GetString() : null;
                    var sendText = root.TryGetProperty("text", out var sx) ? sx.GetString() : null;
                    var sourceVm = _boundVm;
                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (!_isDisposed)
                        {
                            PostChatTransfer(sourceVm is null ? null : Shell()?.SendChatMessage(sourceVm, sendTarget, sendText));
                        }
                    });
                    break;
                }

                case "handoffToChat":
                {
                    var handoffTarget = root.TryGetProperty("target", out var ht) ? ht.GetString() : null;
                    var sourceVm = _boundVm;
                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (!_isDisposed)
                        {
                            PostChatTransfer(sourceVm is null ? null : Shell()?.HandoffChat(sourceVm, handoffTarget));
                        }
                    });
                    break;
                }

                case "clearCleanupReply":
                    _boundVm?.ClearPendingCleanupReply();
                    break;

                case "loadSession":
                    var sessionId = root.TryGetProperty("id", out var sid) ? sid.GetString() : null;
                    if (!string.IsNullOrEmpty(sessionId) && _boundVm is not null && !_boundVm.LoadPreviousSession(sessionId))
                    {
                        Post(new { type = "error", message = "이전 대화 파일을 찾을 수 없습니다." });
                    }

                    break;

                case "openLink":
                {
                    var target = root.TryGetProperty("target", out var tg) ? tg.GetString() : null;
                    var isCtrlClick = root.TryGetProperty("ctrl", out var ctrlProp) &&
                        ctrlProp.ValueKind == JsonValueKind.True;
                    var workingDir = _boundVm?.WorkingDirectory;
                    if (!IsExecutableTarget(target))
                    {
                        // Defer cross-WebView / WPF layout operations out of the WebView2 WebMessageReceived COM callback
                        // to prevent STA re-entrancy deadlocks when opening or focusing another WebView2 pane.
                        _ = Dispatcher.BeginInvoke(() =>
                        {
                            if (_isDisposed)
                            {
                                return;
                            }

                            if (Adapters.LinkLauncher.ResolveExistingFile(target, workingDir) is { } filePath &&
                                Shell() is { } fileShell)
                            {
                                fileShell.OpenFileInPylon(filePath);
                            }
                            else if (WebBrowserTabViewModel.TryParseHttpUrl(target, out var httpUrl) &&
                                     Shell() is { } webShell)
                            {
                                webShell.OpenClickedWebLink(httpUrl, invertPreference: isCtrlClick);
                            }
                            else
                            {
                                Adapters.LinkLauncher.Open(target, workingDir);
                            }
                        });
                    }

                    break;
                }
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
            theme = CurrentThemeName(),
            mode = _boundVm?.PermissionMode,
            model = _boundVm?.Model ?? "default",
            // 화면 문구(종료 안내, 권한 모드 설명 등)와 claude 전용 기능(이전 대화, MCP, effort)을 에이전트에 맞춘다.
            agent = _boundVm?.AgentKey ?? "claude",
            agentLabel = _boundVm?.AgentLabel ?? "Claude",
            supportsHistory = _boundVm?.SupportsSessionHistory ?? true,
            installedAgents = BuildInstalledAgentsPayload()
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

        // 되감기 도중 켜졌던 진행 표시를 실제 상태로 맞춘다 (앱을 다시 켰다면 진행 중인 응답은 없다).
        Post(new { type = "busy", value = _boundVm.IsTurnRunning, label = "응답 대기 중…" });
    }

    private void PostSessionList()
    {
        var items = (_boundVm?.ListPreviousSessions() ?? [])
            .Select(s => new
            {
                id = s.Id,
                when = s.LastWriteUtc.ToLocalTime().ToString("MM-dd HH:mm"),
                preview = s.Preview
            })
            .ToList();
        Post(new { type = "sessions", items });
    }

    private MainShellViewModel? Shell() =>
        (Window.GetWindow(this) as Pylon.Windows.MainWindow)?.ViewModel
        ?? (Application.Current?.MainWindow as Pylon.Windows.MainWindow)?.ViewModel;

    private void PostChatMentions()
    {
        if (_boundVm is null || Shell() is not { } shell)
        {
            Post(new { type = "mentionCatalog", items = Array.Empty<object>() });
            return;
        }

        var items = shell.ListChatMentions(_boundVm)
            .Select(m => new
            {
                kind = m.Kind,
                id = m.Id,
                label = m.Label,
                detail = m.Detail,
                path = m.Path,
                agentKey = m.AgentKey,
                agentLabel = m.AgentLabel,
                openChatTabKey = m.OpenChatTabKey,
                isWorktree = m.IsWorktree,
                branchName = m.BranchName
            })
            .ToList();
        Post(new { type = "mentionCatalog", items });
    }

    private IReadOnlyList<object> BuildInstalledAgentsPayload()
    {
        var list = new List<(string Key, string Label)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Shell() is { } shell)
        {
            foreach (var opt in shell.ListInstalledChatAgents())
            {
                if (seen.Add(opt.Key))
                {
                    var agentType = AgentChatAgents.Parse(opt.Key);
                    list.Add((AgentChatAgents.Key(agentType), AgentChatAgents.Label(agentType)));
                }
            }
        }

        if (_boundVm is not null && seen.Add(_boundVm.AgentKey))
        {
            list.Insert(0, (_boundVm.AgentKey, _boundVm.AgentLabel));
        }

        return list.Select(x => (object)new { key = x.Key, label = x.Label }).ToList();
    }

    private static List<ChatMentionSelection> ParseMentionSelections(JsonElement root)
    {
        var result = new List<ChatMentionSelection>();
        if (!root.TryGetProperty("mentions", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var kind = el.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
            var id = el.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.String ? i.GetString() : null;
            var label = el.TryGetProperty("label", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() : null;
            var path = el.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            var mode = el.TryGetProperty("mode", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
            if (!string.IsNullOrWhiteSpace(kind) && !string.IsNullOrWhiteSpace(id))
            {
                result.Add(new ChatMentionSelection(kind, id, label ?? id, path, mode));
            }
        }

        return result;
    }

    private void PostChatPeers()
    {
        if (_boundVm is null || Shell() is not { } shell)
        {
            Post(new { type = "chatPeers", items = Array.Empty<object>() });
            return;
        }

        var items = shell.ListChatPeers(_boundVm)
            .Select(peer => new
            {
                id = peer.TabKey,
                title = peer.Title,
                path = peer.WorkingDirectory,
                preview = peer.Preview
            })
            .ToList();
        Post(new { type = "chatPeers", items });
    }

    private void PostChatTransfer(ChatTransferResult? result)
    {
        if (result is null)
        {
            Post(new { type = "chatTransfer", ok = false, message = "Chat 전달을 처리할 수 없습니다." });
            return;
        }

        Post(new { type = "chatTransfer", ok = result.Ok, message = result.Message, path = result.HandoffPath });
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
        if (_isDisposed)
        {
            return;
        }

        ChatWebView.CoreWebView2?.PostWebMessageAsJson(json);
    }

    private void Post(object payload)
    {
        if (_isDisposed || ChatWebView.CoreWebView2 is null)
        {
            return;
        }

        ChatWebView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(payload));
    }

    // 모델이 쓴 링크를 눌렀을 때 프로그램이 실행되지 않도록, 실행 파일 확장자는 열지 않는다.
    private static readonly HashSet<string> ExecutableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".com", ".bat", ".cmd", ".ps1", ".psm1", ".msi", ".msp", ".scr", ".vbs", ".vbe", ".js", ".jse",
        ".wsf", ".wsh", ".hta", ".lnk", ".reg", ".jar", ".cpl", ".dll"
    };

    internal static bool IsExecutableTarget(string? target)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            return false;
        }

        var path = System.Text.RegularExpressions.Regex.Replace(target.Trim(), @":\d+(?::\d+)?$", string.Empty);
        return ExecutableExtensions.Contains(Path.GetExtension(path));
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
