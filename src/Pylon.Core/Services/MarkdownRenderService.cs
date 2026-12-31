using System.Net;
using System.Text.RegularExpressions;
using Pylon.Core.Domain;
using Markdig;
using Markdig.Extensions.MediaLinks;
using Markdig.Renderers.Html;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Pylon.Core.Services;

public interface IMarkdownRenderService
{
    string RenderToOfflineHtml(string markdownContent, string title, AppThemeMode theme = AppThemeMode.Dark);
    string RenderBodyHtml(string markdownContent);
}

public sealed class MarkdownRenderService : IMarkdownRenderService
{
    private static readonly MarkdownPipeline Pipeline = CreatePipeline();
    private static readonly Regex CssEscapePattern = new(@"\\[0-9a-fA-F]{1,6}\s?|\\.", RegexOptions.Compiled);

    private static MarkdownPipeline CreatePipeline()
    {
        var builder = new MarkdownPipelineBuilder()
            .UseAdvancedExtensions();
        // MediaLinks turns YouTube/Vimeo URLs into external <iframe> embeds; disable it so offline
        // markdown previews never embed external origins or active frames.
        builder.Extensions.RemoveAll(ext => ext is MediaLinkExtension);
        return builder.Build();
    }

    public string RenderBodyHtml(string markdownContent)
    {
        var document = Markdown.Parse(markdownContent ?? string.Empty, Pipeline);
        SanitizeDocument(document);
        return document.ToHtml(Pipeline);
    }

    private static void SanitizeDocument(MarkdownDocument document)
    {
        var blocksToRemove = new List<Block>();
        var inlinesToRemove = new List<Inline>();

        foreach (var node in document.Descendants())
        {
            switch (node)
            {
                case HtmlBlock htmlBlock:
                    blocksToRemove.Add(htmlBlock);
                    continue;

                case HtmlInline htmlInline:
                    inlinesToRemove.Add(htmlInline);
                    continue;

                case LinkInline link:
                    if (!IsSafeMarkdownUrl(link.Url))
                    {
                        link.Url = string.Empty;
                        link.GetDynamicUrl = null;
                    }
                    break;

                case AutolinkInline autolink:
                    if (!autolink.IsEmail && !IsSafeMarkdownUrl(autolink.Url))
                    {
                        inlinesToRemove.Add(autolink);
                        continue;
                    }
                    break;
            }

            if (node.TryGetAttributes() is { Properties: { Count: > 0 } properties })
            {
                properties.RemoveAll(prop =>
                    prop.Key.StartsWith("on", StringComparison.OrdinalIgnoreCase) ||
                    prop.Key.Equals("style", StringComparison.OrdinalIgnoreCase) ||
                    (prop.Value is not null && !IsSafeAttributeValue(prop.Key, prop.Value)));
            }
        }

        foreach (var inline in inlinesToRemove)
        {
            inline.Remove();
        }

        foreach (var block in blocksToRemove)
        {
            block.Parent?.Remove(block);
        }
    }

    private static bool IsSafeMarkdownUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return true;
        }

        var trimmed = url.Trim();
        var normalized = new string(trimmed.Where(ch => !char.IsControl(ch) && !char.IsWhiteSpace(ch)).ToArray());
        if (normalized.Length == 0 ||
            normalized.StartsWith('#') ||
            normalized.StartsWith('/') ||
            normalized.StartsWith("./", StringComparison.Ordinal) ||
            normalized.StartsWith("../", StringComparison.Ordinal))
        {
            return true;
        }

        var colonIndex = normalized.IndexOf(':');
        if (colonIndex < 0)
        {
            return true;
        }

        var pathOrQueryIndex = normalized.IndexOfAny(['/', '?', '#']);
        if (pathOrQueryIndex >= 0 && pathOrQueryIndex < colonIndex)
        {
            return true;
        }

        var scheme = normalized[..colonIndex];
        return scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
               scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ||
               scheme.Equals("mailto", StringComparison.OrdinalIgnoreCase);
    }

    private static readonly Regex CssCommentPattern = new(@"/\*.*?\*/", RegexOptions.Singleline | RegexOptions.Compiled);

    private static bool IsSafeAttributeValue(string attributeName, string value)
    {
        var decoded = WebUtility.HtmlDecode(value);
        if (attributeName.Equals("style", StringComparison.OrdinalIgnoreCase))
        {
            decoded = CssCommentPattern.Replace(DecodeCssEscapes(decoded), string.Empty);
        }

        var normalized = new string(decoded.Where(ch => !char.IsControl(ch) && !char.IsWhiteSpace(ch)).ToArray());
        if (normalized.Contains("javascript:", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("vbscript:", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("data:", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("expression(", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (attributeName.Equals("style", StringComparison.OrdinalIgnoreCase) &&
            (normalized.Contains("url(", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("@import", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        return true;
    }

    private static string DecodeCssEscapes(string input) =>
        CssEscapePattern.Replace(input, match =>
        {
            var raw = match.Value[1..].Trim();
            if (raw.Length > 0 && int.TryParse(raw, System.Globalization.NumberStyles.HexNumber, null, out var codePoint))
            {
                return codePoint is > 0 and <= 0x10FFFF ? char.ConvertFromUtf32(codePoint) : string.Empty;
            }

            return raw;
        });

    public string RenderToOfflineHtml(string markdownContent, string title, AppThemeMode theme = AppThemeMode.Dark)
    {
        var safeTitle = WebUtility.HtmlEncode(title);
        var bodyHtml = RenderBodyHtml(markdownContent);
        var themeName = theme == AppThemeMode.Light ? "light" : "dark";

        return $$"""
        <!DOCTYPE html>
        <html lang="ko" data-theme="{{themeName}}">
        <head>
            <meta charset="utf-8" />
            <meta name="viewport" content="width=device-width, initial-scale=1" />
            <title>{{safeTitle}}</title>
            <style>
                :root,
                :root[data-theme="dark"] {
                    color-scheme: dark;
                    --bg: #11141A;
                    --surface: #161A22;
                    --surface-strong: #1E2430;
                    --border: #272F3D;
                    --text: #E6EDF3;
                    --heading: #F3F6FA;
                    --muted: #94A3B8;
                    --quote-text: #CBD5E1;
                    --accent: #38BDF8;
                    --code-bg: #0D1117;
                    --code-text: #E2E8F0;
                    --scroll-thumb: #344054;
                }
                :root[data-theme="light"] {
                    color-scheme: light;
                    --bg: #F8FAFC;
                    --surface: #FFFFFF;
                    --surface-strong: #EEF2F6;
                    --border: #D0D7DE;
                    --text: #1E293B;
                    --heading: #0F172A;
                    --muted: #475569;
                    --quote-text: #334155;
                    --accent: #0284C7;
                    --code-bg: #F1F5F9;
                    --code-text: #0F172A;
                    --scroll-thumb: #CBD5E1;
                }
                * { box-sizing: border-box; }
                html, body {
                    margin: 0;
                    padding: 0;
                    background: var(--bg);
                    color: var(--text);
                    font-family: "Segoe UI Variable", "Segoe UI", -apple-system, sans-serif;
                    font-size: 14px;
                    line-height: 1.65;
                }
                main {
                    max-width: 860px;
                    margin: 0 auto;
                    padding: 24px 32px 48px;
                }
                h1, h2, h3, h4 {
                    color: var(--heading);
                    font-weight: 600;
                    line-height: 1.35;
                    margin-top: 24px;
                    margin-bottom: 12px;
                }
                h1 {
                    font-size: 24px;
                    padding-bottom: 8px;
                    border-bottom: 1px solid var(--border);
                    margin-top: 0;
                }
                h2 { font-size: 18px; }
                h3 { font-size: 15px; }
                p, ul, ol { margin: 0 0 12px; }
                li { margin-bottom: 4px; }
                a { color: var(--accent); text-decoration: none; }
                a:hover { text-decoration: underline; }
                blockquote {
                    margin: 16px 0;
                    padding: 12px 16px;
                    background: var(--surface);
                    border-left: 3px solid var(--accent);
                    border-radius: 0 6px 6px 0;
                    color: var(--quote-text);
                }
                code {
                    font-family: "Cascadia Mono", "Consolas", monospace;
                    font-size: 13px;
                    background: var(--code-bg);
                    border: 1px solid var(--border);
                    border-radius: 4px;
                    padding: 1px 6px;
                    color: var(--code-text);
                }
                pre {
                    background: var(--code-bg);
                    border: 1px solid var(--border);
                    border-radius: 8px;
                    padding: 12px 16px;
                    overflow-x: auto;
                }
                pre code {
                    background: transparent;
                    border: none;
                    padding: 0;
                }
                table {
                    width: 100%;
                    border-collapse: collapse;
                    margin: 16px 0;
                    background: var(--surface);
                    border-radius: 6px;
                    overflow: hidden;
                }
                th, td {
                    border: 1px solid var(--border);
                    padding: 8px 12px;
                    text-align: left;
                }
                th {
                    background: var(--surface-strong);
                    font-weight: 600;
                    color: var(--heading);
                }
                hr {
                    border: none;
                    border-top: 1px solid var(--border);
                    margin: 24px 0;
                }
                ::-webkit-scrollbar { width: 8px; height: 8px; }
                ::-webkit-scrollbar-track { background: transparent; }
                ::-webkit-scrollbar-thumb { background: var(--scroll-thumb); border-radius: 4px; }
            </style>
        </head>
        <body>
            <main id="md-content">{{bodyHtml}}</main>
            <script>
                window.PylonMarkdown = {
                    setTheme(theme) {
                        document.documentElement.setAttribute('data-theme', theme === 'light' ? 'light' : 'dark');
                    },
                    setBodyHtml(html) {
                        const root = document.getElementById('md-content');
                        if (root) {
                            const scrollX = window.scrollX;
                            const scrollY = window.scrollY;
                            root.innerHTML = html || '';
                            window.scrollTo(scrollX, scrollY);
                        }
                    }
                };
            </script>
        </body>
        </html>
        """;
    }
}
