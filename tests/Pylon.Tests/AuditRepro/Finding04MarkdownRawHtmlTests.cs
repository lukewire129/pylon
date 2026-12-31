using Pylon.Core.Services;

namespace Pylon.Tests.AuditRepro;

/// <summary>
/// Finding 4: Markdown preview renders raw HTML/scripts and NavigateToString feeds them to WebView2.
/// Expected if fixed: script tags, event-handler attributes, and javascript: URLs from markdown
/// source do not appear as executable HTML in the preview document.
/// </summary>
public sealed class Finding04MarkdownRawHtmlTests
{
    [Fact]
    public void RenderToOfflineHtml_DoesNotEmitRawScriptFromMarkdown()
    {
        var renderer = new MarkdownRenderService();
        const string payload = "<script>window.__pylonXss=1</script>";
        var html = renderer.RenderToOfflineHtml("Hello\n\n" + payload, "note.md");
        Assert.DoesNotContain(payload, html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<script>window.__pylonXss=1</script>", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RenderBodyHtml_DoesNotEmitEventHandlerAttributesFromMarkdown()
    {
        var renderer = new MarkdownRenderService();
        const string payload = "<img src=x onerror=\"window.__pylonXss=1\">";
        var body = renderer.RenderBodyHtml(payload);
        Assert.DoesNotContain("onerror", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(payload, body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RenderBodyHtml_DoesNotEmitJavascriptHrefFromMarkdown()
    {
        var renderer = new MarkdownRenderService();
        var body = renderer.RenderBodyHtml("[click](javascript:alert(1))");
        Assert.DoesNotContain("javascript:", body, StringComparison.OrdinalIgnoreCase);
    }
}
