using Pylon.Core.Domain;
using Pylon.Core.Services;
using Pylon.Core.ViewModels.Features.Inspector;
using Pylon.Core.ViewModels.Features.Sidebar;
using Pylon.Core.ViewModels.Features.Workspace;
using Pylon.Core.ViewModels.Shell;

namespace Pylon.Tests;

public sealed class WebBrowserAndLinkModeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pylon-browser-tests-" + Guid.NewGuid().ToString("N"));

    public WebBrowserAndLinkModeTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* temp cleanup */ }
    }

    [Theory]
    [InlineData(".html", WebBrowserContentKind.Html)]
    [InlineData(".HTM", WebBrowserContentKind.Html)]
    [InlineData(".svg", WebBrowserContentKind.Svg)]
    [InlineData(".pdf", WebBrowserContentKind.Pdf)]
    [InlineData(".png", WebBrowserContentKind.Image)]
    [InlineData(".jpg", WebBrowserContentKind.Image)]
    [InlineData(".jpeg", WebBrowserContentKind.Image)]
    [InlineData(".gif", WebBrowserContentKind.Image)]
    [InlineData(".webp", WebBrowserContentKind.Image)]
    [InlineData(".bmp", WebBrowserContentKind.Image)]
    [InlineData(".ico", WebBrowserContentKind.Image)]
    public void Classifies_web_viewable_extensions(string ext, WebBrowserContentKind expected)
    {
        Assert.Equal(expected, WebBrowserTabViewModel.ClassifyExtension(ext));
        Assert.True(WebBrowserTabViewModel.IsWebViewableExtension(ext));
    }

    [Theory]
    [InlineData(".cs")]
    [InlineData(".md")]
    [InlineData(".json")]
    [InlineData("")]
    [InlineData(null)]
    public void Non_web_extensions_are_not_classified_as_web_viewable(string? ext)
    {
        Assert.Null(WebBrowserTabViewModel.ClassifyExtension(ext));
        Assert.False(WebBrowserTabViewModel.IsWebViewableExtension(ext));
    }

    [Theory]
    [InlineData("localhost:5173", "http://localhost:5173")]
    [InlineData("127.0.0.1:8000/docs", "http://127.0.0.1:8000/docs")]
    [InlineData("example.com", "https://example.com")]
    [InlineData("https://pylon.dev/path?a=1", "https://pylon.dev/path?a=1")]
    [InlineData(@"C:\temp\report.html", @"C:\temp\report.html")]
    public void Normalizes_address_bar_input(string input, string expected)
    {
        Assert.Equal(expected, WebBrowserTabViewModel.NormalizeAddressInput(input));
    }

    [Fact]
    public void Virtual_host_url_maps_project_root_and_encodes_unicode_segments()
    {
        var projectDir = Directory.CreateDirectory(Path.Combine(_root, "proj")).FullName;
        var nestedDir = Directory.CreateDirectory(Path.Combine(projectDir, "리포트 폴더")).FullName;
        var filePath = Path.Combine(nestedDir, "결과 #1.html");
        File.WriteAllText(filePath, "<h1>hi</h1>");

        var url = WebBrowserTabViewModel.BuildVirtualHostUrl(filePath, projectDir, out var host, out var mappedFolder);

        Assert.Equal(Path.GetFullPath(projectDir), mappedFolder);
        Assert.EndsWith(".localhost", host);
        Assert.StartsWith($"https://{host}/", url);
        Assert.Contains("%231.html", url);
        Assert.DoesNotContain("#1", url);
    }

    [Fact]
    public void Inject_base_href_inserts_into_head_without_duplicating()
    {
        var html = "<html><head><title>Test</title></head><body>Hi</body></html>";
        var withBase = WebBrowserTabViewModel.InjectBaseHref(html, "https://pylon-local.localhost/sub/");

        Assert.Contains("<head><base href=\"https://pylon-local.localhost/sub/\"><title>Test</title>", withBase);
        Assert.Equal(withBase, WebBrowserTabViewModel.InjectBaseHref(withBase, "https://other.localhost/"));
    }

    [Fact]
    public void Opening_html_svg_pdf_and_image_routes_to_web_browser_viewer()
    {
        var (shell, _, _) = CreateShell();
        var dir = Directory.CreateDirectory(Path.Combine(_root, "files")).FullName;

        var htmlPath = Path.Combine(dir, "index.html");
        var pdfPath = Path.Combine(dir, "spec.pdf");
        var imgPath = Path.Combine(dir, "shot.png");
        File.WriteAllText(htmlPath, "<h1>Hello</h1>");
        File.WriteAllBytes(pdfPath, [0x25, 0x50, 0x44, 0x46]);
        File.WriteAllBytes(imgPath, [0x89, 0x50, 0x4E, 0x47]);

        var htmlCard = shell.Workspace.OpenOrFocusDocument(
            new FileTreeNode { Name = "index.html", FullPath = htmlPath, RelativePath = "index.html", Extension = ".html", IsDirectory = false, IsVirtual = false },
            "<h1>Hello</h1>",
            projectId: "p1",
            projectName: "Proj");
        var htmlVm = Assert.IsType<WebBrowserTabViewModel>(htmlCard.Document);
        Assert.Equal(WebBrowserContentKind.Html, htmlVm.ContentKind);
        Assert.True(htmlVm.SupportsCodeEditing);
        Assert.True(htmlVm.IsPreviewMode);
        Assert.True(htmlCard.IsBrowserDocument);

        var pdfCard = shell.Workspace.OpenOrFocusDocument(
            new FileTreeNode { Name = "spec.pdf", FullPath = pdfPath, RelativePath = "spec.pdf", Extension = ".pdf", IsDirectory = false, IsVirtual = false },
            string.Empty,
            projectId: "p1",
            projectName: "Proj");
        var pdfVm = Assert.IsType<WebBrowserTabViewModel>(pdfCard.Document);
        Assert.Equal(WebBrowserContentKind.Pdf, pdfVm.ContentKind);
        Assert.False(pdfVm.SupportsCodeEditing);

        var imgCard = shell.Workspace.OpenOrFocusDocument(
            new FileTreeNode { Name = "shot.png", FullPath = imgPath, RelativePath = "shot.png", Extension = ".png", IsDirectory = false, IsVirtual = false },
            string.Empty,
            projectId: "p1",
            projectName: "Proj");
        var imgVm = Assert.IsType<WebBrowserTabViewModel>(imgCard.Document);
        Assert.Equal(WebBrowserContentKind.Image, imgVm.ContentKind);
        Assert.False(imgVm.SupportsCodeEditing);
    }

    [Fact]
    public async Task Saving_edited_html_writes_disk_and_requests_preview_reload()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, "save-html")).FullName;
        var htmlPath = Path.Combine(dir, "page.html");
        await File.WriteAllTextAsync(htmlPath, "<h1>v1</h1>");

        var vm = new WebBrowserTabViewModel(
            "webfile:page.html",
            "page.html",
            htmlPath,
            ".html",
            WebBrowserContentKind.Html,
            "<h1>v1</h1>",
            isVirtual: false,
            fileSystem: new FileSystemService(),
            mappingRootPath: dir);

        var reloadCount = 0;
        string? savedPath = null;
        vm.ReloadRequested += (_, _) => reloadCount++;
        vm.FileSaved += (_, path) => savedPath = path;

        vm.SourceContent = "<h1>v2</h1>";
        Assert.True(vm.IsDirty);
        Assert.True(vm.CanSave);

        await vm.SaveAsync();

        Assert.False(vm.IsDirty);
        Assert.Equal(htmlPath, savedPath);
        Assert.Equal(1, reloadCount);
        Assert.Equal("<h1>v2</h1>", await File.ReadAllTextAsync(htmlPath));
    }

    [Fact]
    public void Clicking_web_link_asks_when_unset_and_remembers_internal_choice()
    {
        var storePath = Path.Combine(_root, "state-internal.json");
        var (shell, _, _) = CreateShell(storePath);

        Assert.Equal(MainShellViewModel.WebLinkOpenModeAsk, shell.WebLinkOpenMode);

        var askCount = 0;
        var externalOpened = new List<string>();
        shell.OpenExternalUrl = url => externalOpened.Add(url);
        shell.PickWebLinkOpenTarget = _ =>
        {
            askCount++;
            return new WebLinkOpenChoice(OpenInInternalBrowser: true, RememberChoice: false);
        };

        // First click: choose internal without remembering -> still "ask"
        Assert.True(shell.OpenClickedWebLink("http://localhost:5173"));
        Assert.Equal(1, askCount);
        Assert.Equal(MainShellViewModel.WebLinkOpenModeAsk, shell.WebLinkOpenMode);
        Assert.Empty(externalOpened);
        var card = Assert.IsType<DocumentWorkspaceTabViewModel>(shell.Workspace.ActiveTab);
        var browser = Assert.IsType<WebBrowserTabViewModel>(card.Document);
        Assert.Equal("http://localhost:5173/", browser.CurrentUrl);

        // Second click: choose internal WITH remember -> persists "internal"
        shell.PickWebLinkOpenTarget = _ =>
        {
            askCount++;
            return new WebLinkOpenChoice(OpenInInternalBrowser: true, RememberChoice: true);
        };

        Assert.True(shell.OpenClickedWebLink("http://localhost:3000/app"));
        Assert.Equal(2, askCount);
        Assert.Equal(MainShellViewModel.WebLinkOpenModeInternal, shell.WebLinkOpenMode);
        Assert.Equal("http://localhost:3000/app", browser.CurrentUrl);

        // Third click: no prompt because preference was saved
        Assert.True(shell.OpenClickedWebLink("https://example.com"));
        Assert.Equal(2, askCount);
        Assert.Equal("https://example.com/", browser.CurrentUrl);

        // Reload persisted state from disk
        var reloaded = new WorkspaceStateService(
            new FakeGitService(),
            seedData: null,
            new BotHarnessService(Path.Combine(_root, "bots-reload")),
            new JsonAppStateStore(storePath));
        Assert.Equal(MainShellViewModel.WebLinkOpenModeInternal, reloaded.InitialUiState?.WebLinkOpenMode);
    }

    [Fact]
    public void Clicking_web_link_remembers_external_choice_and_respects_cancel()
    {
        var storePath = Path.Combine(_root, "state-external.json");
        var (shell, _, _) = CreateShell(storePath);

        var externalOpened = new List<string>();
        shell.OpenExternalUrl = url => externalOpened.Add(url);

        // Cancelled picker does nothing
        shell.PickWebLinkOpenTarget = _ => null;
        Assert.False(shell.OpenClickedWebLink("https://example.com"));
        Assert.Empty(externalOpened);
        Assert.Empty(shell.Workspace.Tabs);
        Assert.Equal(MainShellViewModel.WebLinkOpenModeAsk, shell.WebLinkOpenMode);

        // Remember external browser
        var askCount = 0;
        shell.PickWebLinkOpenTarget = _ =>
        {
            askCount++;
            return new WebLinkOpenChoice(OpenInInternalBrowser: false, RememberChoice: true);
        };

        Assert.True(shell.OpenClickedWebLink("https://example.com/a"));
        Assert.Equal(1, askCount);
        Assert.Equal(MainShellViewModel.WebLinkOpenModeExternal, shell.WebLinkOpenMode);
        Assert.Single(externalOpened);

        // Next click goes straight to external browser without asking
        Assert.True(shell.OpenClickedWebLink("https://example.com/b"));
        Assert.Equal(1, askCount);
        Assert.Equal(2, externalOpened.Count);

        // Switching back in Settings works
        shell.SetWebLinkOpenMode(MainShellViewModel.WebLinkOpenModeInternal);
        Assert.Equal(MainShellViewModel.WebLinkOpenModeInternal, shell.WebLinkOpenMode);
        Assert.True(shell.OpenClickedWebLink("https://example.com/c"));
        Assert.Single(shell.Workspace.Tabs);
    }

    [Fact]
    public void Ctrl_click_invert_preference_opens_opposite_browser_without_changing_saved_mode()
    {
        var (shell, _, _) = CreateShell();
        var externalOpened = new List<string>();
        shell.OpenExternalUrl = url => externalOpened.Add(url);

        // Saved mode = internal -> invert opens external without altering saved mode
        shell.SetWebLinkOpenMode(MainShellViewModel.WebLinkOpenModeInternal);
        Assert.True(shell.OpenClickedWebLink("https://example.com/ext", invertPreference: true));
        Assert.Equal(["https://example.com/ext"], externalOpened);
        Assert.Empty(shell.Workspace.Tabs);
        Assert.Equal(MainShellViewModel.WebLinkOpenModeInternal, shell.WebLinkOpenMode);

        // Saved mode = external -> invert opens internal without altering saved mode
        shell.SetWebLinkOpenMode(MainShellViewModel.WebLinkOpenModeExternal);
        Assert.True(shell.OpenClickedWebLink("http://localhost:5173/dev", invertPreference: true));
        Assert.Single(shell.Workspace.Tabs);
        var card = Assert.IsType<DocumentWorkspaceTabViewModel>(shell.Workspace.ActiveTab);
        var browser = Assert.IsType<WebBrowserTabViewModel>(card.Document);
        Assert.Equal("http://localhost:5173/dev", browser.CurrentUrl);
        Assert.Equal(MainShellViewModel.WebLinkOpenModeExternal, shell.WebLinkOpenMode);

        // Saved mode = ask -> invert still prompts
        var asked = false;
        shell.SetWebLinkOpenMode(MainShellViewModel.WebLinkOpenModeAsk);
        shell.PickWebLinkOpenTarget = _ =>
        {
            asked = true;
            return new WebLinkOpenChoice(OpenInInternalBrowser: false, RememberChoice: false);
        };
        Assert.True(shell.OpenClickedWebLink("https://example.com/ask", invertPreference: true));
        Assert.True(asked);
        Assert.Equal(2, externalOpened.Count);
    }

    [Fact]
    public void OpenBrowserTileCommand_can_open_multiple_browser_tiles()
    {
        var (shell, _, _) = CreateShell();

        shell.OpenBrowserTileCommand.Execute(null);
        shell.OpenBrowserTileCommand.Execute(null);

        Assert.Equal(2, shell.Workspace.Tabs.Count);
        Assert.All(shell.Workspace.Tabs, tab =>
        {
            var doc = Assert.IsType<DocumentWorkspaceTabViewModel>(tab);
            Assert.IsType<WebBrowserTabViewModel>(doc.Document);
        });
    }

    [Theory]
    [InlineData("index.html", "text/html; charset=utf-8")]
    [InlineData("page.HTM", "text/html; charset=utf-8")]
    [InlineData("app.js", "text/javascript; charset=utf-8")]
    [InlineData("mod.mjs", "text/javascript; charset=utf-8")]
    [InlineData("style.css", "text/css; charset=utf-8")]
    [InlineData("logo.svg", "image/svg+xml; charset=utf-8")]
    [InlineData("data.json", "application/json; charset=utf-8")]
    [InlineData("doc.pdf", "application/pdf")]
    [InlineData("shot.png", "image/png")]
    public void Mime_types_include_explicit_utf8_charset_for_text_web_assets(string file, string expected)
    {
        Assert.Equal(expected, WebBrowserTabViewModel.GetMimeType(file));
    }

    [Fact]
    public void Virtual_host_resolver_supports_subfolder_root_relative_fallback_unicode_and_blocks_traversal()
    {
        var projectDir = Directory.CreateDirectory(Path.Combine(_root, "web-proj")).FullName;
        var distDir = Directory.CreateDirectory(Path.Combine(projectDir, "dist")).FullName;
        var assetsDir = Directory.CreateDirectory(Path.Combine(distDir, "assets")).FullName;
        var koreanDir = Directory.CreateDirectory(Path.Combine(projectDir, "리포트")).FullName;

        var indexPath = Path.Combine(distDir, "index.html");
        var assetPath = Path.Combine(assetsDir, "app.js");
        var koreanHtml = Path.Combine(koreanDir, "결과 #1.html");
        File.WriteAllText(indexPath, "<h1>dist</h1>");
        File.WriteAllText(assetPath, "console.log('ok');");
        File.WriteAllText(koreanHtml, "<h1>한글</h1>");

        // Primary mappedRoot lookup with percent-encoded Korean + '#'
        var resolvedKorean = WebBrowserTabViewModel.ResolveVirtualHostFilePath(
            projectDir,
            koreanDir,
            "/" + Uri.EscapeDataString("리포트") + "/" + Uri.EscapeDataString("결과 #1.html"));
        Assert.Equal(Path.GetFullPath(koreanHtml), resolvedKorean);

        // Root-relative '/assets/app.js' referenced from dist/index.html falls back to dist/assets/app.js
        var resolvedFallback = WebBrowserTabViewModel.ResolveVirtualHostFilePath(
            projectDir,
            distDir,
            "/assets/app.js");
        Assert.Equal(Path.GetFullPath(assetPath), resolvedFallback);

        // Directory request resolves index.html
        var resolvedDir = WebBrowserTabViewModel.ResolveVirtualHostFilePath(projectDir, distDir, "/dist/");
        Assert.Equal(Path.GetFullPath(indexPath), resolvedDir);

        // Path traversal is blocked
        Assert.Null(WebBrowserTabViewModel.ResolveVirtualHostFilePath(projectDir, distDir, "/../secret.txt"));
        Assert.Null(WebBrowserTabViewModel.ResolveVirtualHostFilePath(projectDir, distDir, "/%2e%2e/secret.txt"));
    }

    [Fact]
    public async Task Text_decoder_handles_utf8_utf16_and_cp949_korean_html_without_mojibake()
    {
        const string sampleHtml = "<!DOCTYPE html><html><head><meta charset=\"euc-kr\"></head><body>안녕하세요 테스트</body></html>";

        // UTF-8 without BOM
        var utf8NoBom = new System.Text.UTF8Encoding(false).GetBytes(sampleHtml);
        Assert.Equal(sampleHtml, WebBrowserTabViewModel.DecodeTextBytesToString(utf8NoBom, isHtmlHint: true));
        Assert.Equal(sampleHtml, System.Text.Encoding.UTF8.GetString(WebBrowserTabViewModel.NormalizeTextBytesToUtf8(utf8NoBom, isHtmlHint: true)));

        // UTF-8 with BOM -> BOM stripped cleanly
        var utf8WithBom = new System.Text.UTF8Encoding(true).GetPreamble().Concat(utf8NoBom).ToArray();
        Assert.Equal(sampleHtml, WebBrowserTabViewModel.DecodeTextBytesToString(utf8WithBom, isHtmlHint: true));

        // UTF-16 LE with BOM -> decoded cleanly and FileSystemService does not treat it as binary
        var utf16Le = new System.Text.UnicodeEncoding(bigEndian: false, byteOrderMark: true);
        var utf16Bytes = utf16Le.GetPreamble().Concat(utf16Le.GetBytes(sampleHtml)).ToArray();
        Assert.True(WebBrowserTabViewModel.HasUtf16OrUtf32Bom(utf16Bytes));
        Assert.Equal(sampleHtml, WebBrowserTabViewModel.DecodeTextBytesToString(utf16Bytes, isHtmlHint: true));

        var utf16Path = Path.Combine(_root, "utf16.html");
        await File.WriteAllBytesAsync(utf16Path, utf16Bytes);
        var fs = new FileSystemService();
        var utf16Read = await fs.ReadFileAsync(new FileTreeNode
        {
            Name = "utf16.html",
            FullPath = utf16Path,
            RelativePath = "utf16.html",
            Extension = ".html",
            IsDirectory = false,
            IsVirtual = false
        });
        Assert.False(utf16Read.IsReadOnly);
        Assert.Equal(sampleHtml, utf16Read.Content);

        // EUC-KR / CP949 bytes for "한글" (0xC7 0xD1 0xB1 0xDB) wrapped in HTML on Windows
        if (OperatingSystem.IsWindows())
        {
            var head = System.Text.Encoding.ASCII.GetBytes("<html><head><meta charset=\"euc-kr\"></head><body>");
            byte[] eucKrKorean = [0xC7, 0xD1, 0xB1, 0xDB]; // "한글" in CP949/EUC-KR
            var tail = System.Text.Encoding.ASCII.GetBytes("</body></html>");
            var eucKrBytes = head.Concat(eucKrKorean).Concat(tail).ToArray();

            var normalizedUtf8 = WebBrowserTabViewModel.NormalizeTextBytesToUtf8(eucKrBytes, isHtmlHint: true);
            Assert.Equal("<html><head><meta charset=\"euc-kr\"></head><body>한글</body></html>",
                System.Text.Encoding.UTF8.GetString(normalizedUtf8));
        }
    }

    [Fact]
    public async Task External_reload_suppresses_duplicate_source_preview_event_and_tracks_css_js_assets()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, "smart-reload")).FullName;
        var htmlPath = Path.Combine(dir, "index.html");
        var cssPath = Path.Combine(dir, "app.css");
        var txtPath = Path.Combine(dir, "notes.txt");
        await File.WriteAllTextAsync(htmlPath, "<h1>v1</h1>");
        await File.WriteAllTextAsync(cssPath, "h1 { color: red; }");
        await File.WriteAllTextAsync(txtPath, "ignore me");

        var vm = new WebBrowserTabViewModel(
            "webfile:index.html",
            "index.html",
            htmlPath,
            ".html",
            WebBrowserContentKind.Html,
            "<h1>v1</h1>",
            isVirtual: false,
            fileSystem: new FileSystemService(),
            mappingRootPath: dir);

        Assert.True(vm.SupportsAutoReload);
        Assert.True(vm.IsAutoReloadEnabled);

        var initialFp = vm.LastKnownAssetFingerprint;
        Assert.NotEqual(0L, initialFp);

        // Changing unrelated .txt file does not change asset fingerprint
        await File.WriteAllTextAsync(txtPath, "ignore me updated longer");
        Assert.Equal(initialFp, WebBrowserTabViewModel.CaptureAssetFingerprint(htmlPath, WebBrowserContentKind.Html));

        // Changing sibling .css file changes asset fingerprint
        await File.WriteAllTextAsync(cssPath, "h1 { color: blue; font-weight: 700; }");
        var updatedFp = WebBrowserTabViewModel.CaptureAssetFingerprint(htmlPath, WebBrowserContentKind.Html);
        Assert.NotEqual(initialFp, updatedFp);

        // Reloading from disk fires ReloadRequested once and does NOT fire SourcePreviewUpdated
        var reloadCount = 0;
        var sourcePreviewCount = 0;
        vm.ReloadRequested += (_, _) => reloadCount++;
        vm.SourcePreviewUpdated += (_, _) => sourcePreviewCount++;

        await File.WriteAllTextAsync(htmlPath, "<h1>v2</h1>");
        await vm.ApplyExternalAutoReloadAsync();

        Assert.Equal("<h1>v2</h1>", vm.SourceContent);
        Assert.Equal(1, reloadCount);
        Assert.Equal(0, sourcePreviewCount);
        Assert.Contains("자동 갱신", vm.SaveStatusMessage, StringComparison.Ordinal);
        Assert.True(vm.IsRecentlyAutoReloaded);
    }

    private (MainShellViewModel Shell, WorkspaceStateService State, FakePowerShellSessionFactory Sessions) CreateShell(string? storePath = null)
    {
        var git = new FakeGitService();
        var dispatcher = new ImmediateUiDispatcher();
        var api = new FakeLocalApiInfo();
        var state = new WorkspaceStateService(
            git,
            seedData: null,
            new BotHarnessService(Path.Combine(_root, "bots")),
            storePath is null ? null : new JsonAppStateStore(storePath));
        var sessions = new FakePowerShellSessionFactory();
        var shell = new MainShellViewModel(
            state,
            api,
            dispatcher,
            new LeftSidebarViewModel(state, new FakeFolderPickerService(), new BotHarnessService(Path.Combine(_root, "bots")), git),
            new WorkspaceTabsViewModel(sessions, dispatcher, new MarkdownRenderService(), api, new FileSystemService()),
            new RightInspectorViewModel(state, git, new FileSystemService(), new DiffService()),
            gitService: git);
        return (shell, state, sessions);
    }
}
