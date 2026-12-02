using System.Net;
using Markdig;

namespace AgentIde.Core.Core.Services;

public interface IMarkdownRenderService
{
    string RenderToOfflineHtml(string markdownContent, string title);
}

public sealed class MarkdownRenderService : IMarkdownRenderService
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        .Build();

    public string RenderToOfflineHtml(string markdownContent, string title)
    {
        var safeTitle = WebUtility.HtmlEncode(title);
        var bodyHtml = Markdown.ToHtml(markdownContent ?? string.Empty, Pipeline);

        return $$"""
        <!DOCTYPE html>
        <html lang="ko">
        <head>
            <meta charset="utf-8" />
            <meta name="viewport" content="width=device-width, initial-scale=1" />
            <title>{{safeTitle}}</title>
            <style>
                :root {
                    color-scheme: dark;
                    --bg: #14171D;
                    --surface: #1B2028;
                    --border: #2B3240;
                    --text: #E6EDF3;
                    --muted: #9AA4B2;
                    --accent: #38BDF8;
                    --code-bg: #0F1217;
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
                    padding: 28px 32px 48px;
                }
                h1, h2, h3, h4 {
                    color: #F3F6FA;
                    font-weight: 600;
                    line-height: 1.3;
                    margin-top: 24px;
                    margin-bottom: 12px;
                }
                h1 {
                    font-size: 24px;
                    padding-bottom: 10px;
                    border-bottom: 1px solid var(--border);
                    margin-top: 0;
                }
                h2 { font-size: 18px; }
                h3 { font-size: 15px; }
                p, ul, ol { margin: 0 0 14px; }
                li { margin-bottom: 4px; }
                a { color: var(--accent); text-decoration: none; }
                a:hover { text-decoration: underline; }
                blockquote {
                    margin: 14px 0;
                    padding: 10px 16px;
                    background: var(--surface);
                    border-left: 3px solid var(--accent);
                    border-radius: 0 6px 6px 0;
                    color: #CBD5E1;
                }
                code {
                    font-family: "Cascadia Mono", "Consolas", monospace;
                    font-size: 13px;
                    background: var(--code-bg);
                    border: 1px solid var(--border);
                    border-radius: 4px;
                    padding: 1px 5px;
                    color: #E2E8F0;
                }
                pre {
                    background: var(--code-bg);
                    border: 1px solid var(--border);
                    border-radius: 8px;
                    padding: 14px 16px;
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
                    background: #222834;
                    font-weight: 600;
                    color: #F1F5F9;
                }
                hr {
                    border: none;
                    border-top: 1px solid var(--border);
                    margin: 24px 0;
                }
                ::-webkit-scrollbar { width: 8px; height: 8px; }
                ::-webkit-scrollbar-track { background: transparent; }
                ::-webkit-scrollbar-thumb { background: #333C4D; border-radius: 4px; }
            </style>
        </head>
        <body>
            <main>{{bodyHtml}}</main>
        </body>
        </html>
        """;
    }
}
