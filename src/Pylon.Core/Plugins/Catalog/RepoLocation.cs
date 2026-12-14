using System.Text.RegularExpressions;

namespace Pylon.Core.Plugins.Catalog;

public enum RepoHostKind
{
    GitHub,
    GitLab
}

/// <summary>Where a plugin source lives: a GitHub or GitLab repository (and optionally a branch / tag).</summary>
public sealed partial record RepoLocation(RepoHostKind Kind, string Host, string Path, string? Ref)
{
    public string Display => $"{Host}/{Path}";

    /// <summary>Stable key of a source; the same repo with another ref is another source.</summary>
    public string Id => Ref is null ? Display.ToLowerInvariant() : $"{Display.ToLowerInvariant()}#{Ref}";

    public string Url => $"https://{Host}/{Path}" + (Ref is null ? "" : $"#{Ref}");

    [GeneratedRegex(@"^[A-Za-z0-9_.-]+(/[A-Za-z0-9_.-]+)+$")]
    private static partial Regex PathRegex();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9.-]*(:\d+)?$")]
    private static partial Regex HostRegex();

    [GeneratedRegex(@"^[A-Za-z0-9._/-]+$")]
    private static partial Regex RefRegex();

    /// <summary>
    /// Accepts https://github.com/owner/repo(.git)(#ref), github.com/owner/repo, or owner/repo (GitHub).
    /// Any other host is GitLab unless its name contains "github" (GitHub Enterprise).
    /// </summary>
    public static bool TryParse(string? input, out RepoLocation? location, out string error)
    {
        location = null;
        var text = (input ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            error = "저장소 주소를 입력해 주세요.";
            return false;
        }

        string? gitRef = null;
        var hash = text.IndexOf('#');
        if (hash >= 0)
        {
            gitRef = text[(hash + 1)..].Trim();
            text = text[..hash];
            if (gitRef.Length == 0 || gitRef.StartsWith('-') || gitRef.Contains("..") || !RefRegex().IsMatch(gitRef))
            {
                error = "브랜치/태그 이름이 올바르지 않습니다.";
                return false;
            }
        }

        string host;
        string path;
        if (text.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            {
                error = "https 주소만 쓸 수 있습니다.";
                return false;
            }

            host = uri.Authority;
            path = uri.AbsolutePath.Trim('/');
        }
        else
        {
            var slash = text.IndexOf('/');
            var first = slash < 0 ? text : text[..slash];
            if (first.Contains('.'))
            {
                host = first;
                path = slash < 0 ? string.Empty : text[(slash + 1)..].Trim('/');
            }
            else
            {
                host = "github.com";
                path = text.Trim('/');
            }
        }

        // "…/-/tree/main" style suffixes and ".git" are not part of the project path.
        var dash = path.IndexOf("/-/", StringComparison.Ordinal);
        if (dash >= 0)
        {
            path = path[..dash];
        }

        if (path.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            path = path[..^4];
        }

        if (!HostRegex().IsMatch(host) || host.StartsWith('-'))
        {
            error = "서버 주소가 올바르지 않습니다.";
            return false;
        }

        var kind = host.Contains("github", StringComparison.OrdinalIgnoreCase) ? RepoHostKind.GitHub : RepoHostKind.GitLab;
        if (kind == RepoHostKind.GitHub)
        {
            // github.com/owner/repo/tree/main/... -> owner/repo
            var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            path = parts.Length >= 2 ? $"{parts[0]}/{parts[1]}" : path;
        }

        if (!PathRegex().IsMatch(path) || path.Split('/').Any(p => p is "." or ".." || p.StartsWith('-')))
        {
            error = "owner/repo 형식의 저장소 경로가 필요합니다.";
            return false;
        }

        location = new RepoLocation(kind, host.ToLowerInvariant(), path, gitRef);
        error = string.Empty;
        return true;
    }
}
