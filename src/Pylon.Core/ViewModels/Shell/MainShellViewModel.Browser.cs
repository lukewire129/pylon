using CommunityToolkit.Mvvm.Input;
using Pylon.Core.Domain;
using Pylon.Core.ViewModels.Features.Workspace;

namespace Pylon.Core.ViewModels.Shell;

public sealed record WebLinkOpenModeOption(string Key, string Label, string Description)
{
    public override string ToString() => Label;
}

public sealed record WebLinkOpenChoice(bool OpenInInternalBrowser, bool RememberChoice);

public sealed partial class MainShellViewModel
{
    public const string WebLinkOpenModeAsk = "ask";
    public const string WebLinkOpenModeInternal = "internal";
    public const string WebLinkOpenModeExternal = "external";

    private string _webLinkOpenMode = WebLinkOpenModeAsk;

    /// <summary>
    /// Shown when <see cref="WebLinkOpenMode"/> is <see cref="WebLinkOpenModeAsk"/> and the user clicks a web URL
    /// in a terminal or agent chat. Null means the user cancelled.
    /// </summary>
    public Func<string, WebLinkOpenChoice?>? PickWebLinkOpenTarget { get; set; }

    /// <summary>Opens a URL in the OS default external browser (wired by the WPF host).</summary>
    public Action<string>? OpenExternalUrl { get; set; }

    public static IReadOnlyList<WebLinkOpenModeOption> WebLinkOpenModeOptions { get; } =
    [
        new(WebLinkOpenModeAsk, "매번 물어보기", "터미널·채팅에서 웹 링크를 열 때 매번 선택합니다."),
        new(WebLinkOpenModeInternal, "Pylon 내장 브라우저", "웹 링크를 Pylon 내장 브라우저 타일로 엽니다."),
        new(WebLinkOpenModeExternal, "외부 기본 브라우저", "웹 링크를 Windows 기본 브라우저로 엽니다.")
    ];

    public string WebLinkOpenMode => _webLinkOpenMode;

    public WebLinkOpenModeOption SelectedWebLinkOpenModeOption
    {
        get => WebLinkOpenModeOptions.FirstOrDefault(o => string.Equals(o.Key, _webLinkOpenMode, StringComparison.OrdinalIgnoreCase))
            ?? WebLinkOpenModeOptions[0];
        set
        {
            if (value is null)
            {
                return;
            }

            SetWebLinkOpenMode(value.Key);
        }
    }

    private void InitWebLinkOpenMode()
    {
        _webLinkOpenMode = NormalizeWebLinkOpenMode(_workspaceState.InitialUiState?.WebLinkOpenMode);
    }

    public void SetWebLinkOpenMode(string? mode)
    {
        var normalized = NormalizeWebLinkOpenMode(mode);
        if (string.Equals(_webLinkOpenMode, normalized, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _webLinkOpenMode = normalized;
        OnPropertyChanged(nameof(WebLinkOpenMode));
        OnPropertyChanged(nameof(SelectedWebLinkOpenModeOption));
        PersistAppState(force: true);
    }

    private static string NormalizeWebLinkOpenMode(string? raw)
    {
        var trimmed = raw?.Trim();
        if (string.Equals(trimmed, WebLinkOpenModeInternal, StringComparison.OrdinalIgnoreCase))
        {
            return WebLinkOpenModeInternal;
        }

        if (string.Equals(trimmed, WebLinkOpenModeExternal, StringComparison.OrdinalIgnoreCase))
        {
            return WebLinkOpenModeExternal;
        }

        return WebLinkOpenModeAsk;
    }

    [RelayCommand]
    public void OpenBrowserTile(string? initialUrl = null)
    {
        var (projectId, projectName) = ResolveCurrentBrowserProjectContext();
        Workspace.OpenOrFocusBrowser(
            initialUrl,
            projectId,
            projectName,
            createNewCard: string.IsNullOrWhiteSpace(initialUrl));
        StatusMessage = string.IsNullOrWhiteSpace(initialUrl)
            ? "내장 브라우저 열기"
            : $"내장 브라우저 열기: {initialUrl}";
    }

    public void OpenWebUrlInInternalBrowser(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        var (projectId, projectName) = ResolveCurrentBrowserProjectContext();
        Workspace.OpenOrFocusBrowser(url, projectId, projectName, createNewCard: false);
        StatusMessage = $"내장 브라우저로 열기: {url}";
    }

    /// <summary>
    /// Handles a clicked http/https URL from terminal (Ctrl+click) or agent chat (click)
    /// according to <see cref="WebLinkOpenMode"/>. When <paramref name="invertPreference"/> is true
    /// (e.g. Ctrl+click in chat), opens in the opposite browser without changing the saved preference.
    /// </summary>
    public bool OpenClickedWebLink(string url, bool invertPreference = false)
    {
        if (!WebBrowserTabViewModel.TryParseHttpUrl(url, out var normalizedUrl))
        {
            return false;
        }

        if (string.Equals(_webLinkOpenMode, WebLinkOpenModeInternal, StringComparison.OrdinalIgnoreCase))
        {
            if (invertPreference)
            {
                OpenExternalUrl?.Invoke(normalizedUrl);
            }
            else
            {
                OpenWebUrlInInternalBrowser(normalizedUrl);
            }

            return true;
        }

        if (string.Equals(_webLinkOpenMode, WebLinkOpenModeExternal, StringComparison.OrdinalIgnoreCase))
        {
            if (invertPreference)
            {
                OpenWebUrlInInternalBrowser(normalizedUrl);
            }
            else
            {
                OpenExternalUrl?.Invoke(normalizedUrl);
            }

            return true;
        }

        var choice = PickWebLinkOpenTarget?.Invoke(normalizedUrl);
        if (choice is null)
        {
            return false;
        }

        if (choice.RememberChoice)
        {
            SetWebLinkOpenMode(choice.OpenInInternalBrowser ? WebLinkOpenModeInternal : WebLinkOpenModeExternal);
        }

        if (choice.OpenInInternalBrowser)
        {
            OpenWebUrlInInternalBrowser(normalizedUrl);
        }
        else
        {
            OpenExternalUrl?.Invoke(normalizedUrl);
        }

        return true;
    }

    /// <summary>Opens a local file path inside Pylon's document/web viewer (used by terminal and agent chat links).</summary>
    public void OpenFileInPylon(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return;
        }

        OnTerminalFileOpenRequested(this, fullPath);
    }

    private (string? ProjectId, string ProjectName) ResolveCurrentBrowserProjectContext()
    {
        if (!string.IsNullOrWhiteSpace(Workspace.ActiveProjectId) &&
            _workspaceState.GetProject(Workspace.ActiveProjectId) is { } activeProj)
        {
            return (activeProj.Id, activeProj.Name);
        }

        if (!string.IsNullOrWhiteSpace(Sidebar.SelectedProjectId) &&
            _workspaceState.GetProject(Sidebar.SelectedProjectId) is { } selectedProj)
        {
            return (selectedProj.Id, selectedProj.Name);
        }

        if (!string.IsNullOrWhiteSpace(Sidebar.SelectedWorktreeId) &&
            _workspaceState.GetWorktree(Sidebar.SelectedWorktreeId) is { } selectedWt &&
            _workspaceState.GetProject(selectedWt.ProjectId) is { } selectedWtProj)
        {
            return (selectedWtProj.Id, selectedWtProj.Name);
        }

        return (Workspace.ActiveProjectId, "Workspace");
    }
}
