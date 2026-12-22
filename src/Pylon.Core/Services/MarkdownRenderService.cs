using System.Net;
using Pylon.Core.Domain;
using Markdig;

namespace Pylon.Core.Services;

public interface IMarkdownRenderService
{
    string RenderToOfflineHtml(string markdownContent, string title, AppThemeMode theme = AppThemeMode.Dark);
    string RenderBodyHtml(string markdownContent);
}

public sealed class MarkdownRenderService : IMarkdownRenderService
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        .Build();

    public string RenderBodyHtml(string markdownContent)
    {
        return Markdown.ToHtml(markdownContent ?? string.Empty, Pipeline);
    }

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
