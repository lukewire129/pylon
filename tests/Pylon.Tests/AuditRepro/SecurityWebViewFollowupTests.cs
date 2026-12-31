using Pylon.Core.Services;
using Pylon.Core.ViewModels.Features.Workspace;

namespace Pylon.Tests.AuditRepro;

/// <summary>
/// Regression tests for PR #61 break-test findings:
/// 1) MediaLinks must not emit &lt;iframe&gt; embeds for YouTube/Vimeo links (#49, #56).
/// 2) style attributes (including javascript:, CSS escapes, url(...), @import, comment-split expression) must be stripped (#49).
/// 3) .svg and .svgz/.SVGZ must classify as WebBrowserContentKind.Svg with image/svg+xml MIME (#55).
/// </summary>
public sealed class SecurityWebViewFollowupTests
{
    [Theory]
    [InlineData("![video](https://www.youtube.com/watch?v=dQw4w9WgXcQ)")]
    [InlineData("![video](https://youtu.be/dQw4w9WgXcQ)")]
    [InlineData("![video](https://vimeo.com/123456789)")]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ")]
    public void RenderToOfflineHtml_DoesNotEmitIframeForMediaLinks(string markdown)
    {
        var renderer = new MarkdownRenderService();
        var body = renderer.RenderBodyHtml(markdown);
        var offline = renderer.RenderToOfflineHtml(markdown, "video.md");

        Assert.DoesNotContain("<iframe", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<iframe", offline, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("[click](https://example.com){style=\"background:url(javascript:alert(1))\"}")]
    [InlineData("Hello {style=\"background:url(JaVaScRiPt:alert(1))\"}")]
    [InlineData("Hello {style=\"background:url(\\6a avascript:alert(1))\"}")]
    [InlineData("Hello {style=\"width:expression(alert(1))\"}")]
    [InlineData("Hello {style=\"width:expr/**/ession(alert(1))\"}")]
    [InlineData("Hello {style=\"@import 'https://evil.example/x.css'\"}")]
    [InlineData("Hello {style=\"background:url(https://evil.example/tracker.png)\"}")]
    public void RenderBodyHtml_StripsDangerousStyleAttributes(string markdown)
    {
        var renderer = new MarkdownRenderService();
        var body = renderer.RenderBodyHtml(markdown);

        Assert.DoesNotContain("style=", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("javascript:", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("expression(", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("expr/**/ession", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("@import", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("url(", body, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(".svg")]
    [InlineData(".SVG")]
    [InlineData(".svgz")]
    [InlineData(".SVGZ")]
    public void WebBrowserTabViewModel_ClassifiesSvgAndSvgzAsSvg(string ext)
    {
        Assert.Equal(WebBrowserContentKind.Svg, WebBrowserTabViewModel.ClassifyExtension(ext));
        Assert.StartsWith("image/svg+xml", WebBrowserTabViewModel.GetMimeType(ext), StringComparison.OrdinalIgnoreCase);
    }
}
