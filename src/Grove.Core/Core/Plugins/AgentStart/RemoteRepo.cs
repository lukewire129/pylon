using System.Text.RegularExpressions;

namespace Grove.Core.Core.Plugins.AgentStart;

/// <summary>Reads git remote URLs (https, ssh://, scp-style) and compares them with an "owner/repo" taken from a card.</summary>
public static partial class RemoteRepo
{
    [GeneratedRegex(@"^(?:[\w.\-]+@)?(?<host>[\w.\-]+):(?!//)(?<path>.+)$", RegexOptions.Compiled)]
    private static partial Regex ScpLikeRegex();

    public static bool TryParse(string? remoteUrl, out string host, out string path)
    {
        host = path = string.Empty;
        var url = remoteUrl?.Trim();
        if (string.IsNullOrEmpty(url))
        {
            return false;
        }

        string rawPath;
        if (url.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
            {
                return false;
            }

            host = uri.Host;
            rawPath = Uri.UnescapeDataString(uri.AbsolutePath);
        }
        else if (ScpLikeRegex().Match(url) is { Success: true } m)
        {
            host = m.Groups["host"].Value;
            rawPath = m.Groups["path"].Value;
        }
        else
        {
            return false;
        }

        path = rawPath.Trim('/');
        if (path.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            path = path[..^4];
        }

        path = path.Trim('/');
        return path.Length > 0;
    }

    /// <summary>True when the remote points at <paramref name="repoPath"/> ("owner/repo" or "group/sub/project") on <paramref name="hostName"/>.</summary>
    public static bool Matches(string? remoteUrl, string hostName, string repoPath)
        => TryParse(remoteUrl, out var host, out var path)
            && string.Equals(host, hostName?.Trim(), StringComparison.OrdinalIgnoreCase)
            && string.Equals(path, repoPath?.Trim().Trim('/'), StringComparison.OrdinalIgnoreCase);
}
