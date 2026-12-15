using System.Text.RegularExpressions;

namespace Pylon.Core.Plugins.Catalog;

public enum RepoHostKind
{
    GitHub,
    GitLab
}

/// <summary>
/// Where a plugin source lives: a GitHub or GitLab repository, optionally a branch / tag, and optionally the
/// folder inside it that holds the <c>plugins</c> folder ("" = the repository root).
/// </summary>
public sealed partial record RepoLocation(RepoHostKind Kind, string Host, string Path, string? Ref, string Folder = "")
{
    public const string PluginsFolderName = "plugins";

    public string Display => Folder.Length == 0 ? $"{Host}/{Path}" : $"{Host}/{Path}/{Folder}";

    /// <summary>Stable key of a source; the same repo with another ref or folder is another source.</summary>
    public string Id => Ref is null ? Display.ToLowerInvariant() : $"{Display.ToLowerInvariant()}#{Ref}";

    /// <summary>The address <see cref="TryParse"/> reads back into this same location (it is what sources.json stores).</summary>
    public string Url => $"https://{Host}/{Path}"
        + (Folder.Length == 0 ? "" : $"?{FolderQueryKey}={Folder}")
        + (Ref is null ? "" : $"#{Ref}");

    /// <summary>The repository path of the folder whose sub-folders are the plugins.</summary>
    public string PluginsDirectory => Folder.Length == 0 ? PluginsFolderName : $"{Folder}/{PluginsFolderName}";

    private const string FolderQueryKey = "dir";

    [GeneratedRegex(@"^[A-Za-z0-9_.-]+(/[A-Za-z0-9_.-]+)+$")]
    private static partial Regex PathRegex();

    [GeneratedRegex(@"^[A-Za-z0-9_.-]+(/[A-Za-z0-9_.-]+)*$")]
    private static partial Regex PathSegmentsRegex();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9.-]*(:\d+)?$")]
    private static partial Regex HostRegex();

    [GeneratedRegex(@"^[A-Za-z0-9._/-]+$")]
    private static partial Regex RefRegex();

    /// <summary>
    /// Accepts https://github.com/owner/repo(.git)(#ref), github.com/owner/repo, or owner/repo (GitHub).
    /// Any other host is GitLab unless its name contains "github" (GitHub Enterprise).
    /// A "tree" link copied from the browser also works: …/tree/&lt;branch&gt;/&lt;folder&gt; (GitHub) or
    /// …/-/tree/&lt;branch&gt;/&lt;folder&gt; (GitLab) names the branch and the folder that holds <c>plugins</c>
    /// (a link to the <c>plugins</c> folder itself means its parent). A branch with "/" in its name cannot be
    /// told apart from a folder in such a link: give it as #branch, with ?dir=folder for the folder.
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
        string? treeRef = null;
        var folder = string.Empty;
        if (text.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            {
                error = "https 주소만 쓸 수 있습니다.";
                return false;
            }

            host = uri.Authority;
            path = Uri.UnescapeDataString(uri.AbsolutePath).Trim('/');
            foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=');
                if (eq > 0 && pair[..eq] == FolderQueryKey)
                {
                    folder = Uri.UnescapeDataString(pair[(eq + 1)..]);
                }
            }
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

        // "…/-/tree/main/sub" (GitLab): the part after "/-/" is not the project path.
        var dash = path.IndexOf("/-/", StringComparison.Ordinal);
        if (dash >= 0)
        {
            ReadTreeLink(path[(dash + 3)..].Split('/', StringSplitOptions.RemoveEmptyEntries), ref treeRef, ref folder);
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
            // github.com/owner/repo/tree/main/sub -> owner/repo, branch main, folder sub
            var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 2)
            {
                ReadTreeLink(parts[2..], ref treeRef, ref folder);
            }

            path = parts.Length >= 2 ? $"{parts[0]}/{parts[1]}" : path;
        }

        // An explicit #ref wins over the branch of a tree link.
        gitRef ??= treeRef;
        if (gitRef is not null && (gitRef.StartsWith('-') || gitRef.Contains("..") || !RefRegex().IsMatch(gitRef)))
        {
            error = "브랜치/태그 이름이 올바르지 않습니다.";
            return false;
        }

        // The plugins folder itself is not part of the location: it is always "<folder>/plugins".
        folder = folder.Replace('\\', '/').Trim('/');
        if (folder == PluginsFolderName)
        {
            folder = string.Empty;
        }
        else if (folder.EndsWith("/" + PluginsFolderName, StringComparison.Ordinal))
        {
            folder = folder[..^(PluginsFolderName.Length + 1)];
        }

        if (folder.Length > 0 &&
            (!PathSegmentsRegex().IsMatch(folder) || folder.Split('/').Any(p => p is "." or ".." || p.StartsWith('-'))))
        {
            error = "폴더 경로가 올바르지 않습니다.";
            return false;
        }

        if (!PathRegex().IsMatch(path) || path.Split('/').Any(p => p is "." or ".." || p.StartsWith('-')))
        {
            error = "owner/repo 형식의 저장소 경로가 필요합니다.";
            return false;
        }

        location = new RepoLocation(kind, host.ToLowerInvariant(), path, gitRef, folder);
        error = string.Empty;
        return true;
    }

    // ["tree", "<branch>", "<folder>", ...] as it appears in a browser link ("blob" links point at a file: ignored).
    private static void ReadTreeLink(string[] parts, ref string? treeRef, ref string folder)
    {
        if (parts.Length >= 2 && parts[0] == "tree")
        {
            treeRef = parts[1];
            if (parts.Length > 2 && folder.Length == 0)
            {
                folder = string.Join('/', parts[2..]);
            }
        }
    }
}
