using Pylon.Core.Services;

namespace Pylon.Tests.AuditRepro;

/// <summary>
/// Regression tests for PR #61 break-test findings:
/// 1) MediaLinks must not emit &lt;iframe&gt; embeds for YouTube/Vimeo links (#49, #56).
/// 2) style attributes containing javascript:, CSS escapes, or url(...) must be stripped (#49).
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
    [InlineData("Hello {style=\"background:url(https://evil.example/tracker.png)\"}")]
    public void RenderBodyHtml_StripsDangerousStyleAttributes(string markdown)
    {
        var renderer = new MarkdownRenderService();
        var body = renderer.RenderBodyHtml(markdown);

        Assert.DoesNotContain("javascript:", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("expression(", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("url(", body, StringComparison.OrdinalIgnoreCase);
    }
}
