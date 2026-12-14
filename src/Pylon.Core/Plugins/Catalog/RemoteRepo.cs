using System.Diagnostics;
using System.Text.Json;

namespace Pylon.Core.Plugins.Catalog;

public sealed record RemoteFile(string Path, long Size, string Sha);

/// <summary>Read-only view of one repository through its CLI (gh / glab), so private repos work with the user's own login.</summary>
public interface IRemoteRepo
{
    /// <summary>The branch to read: the location's ref, else the repository's default branch.</summary>
    string ResolveRef();

    /// <summary>Every file below <paramref name="directory"/> (recursive), paths relative to the repository root.</summary>
    IReadOnlyList<RemoteFile> ListFiles(string directory, string gitRef);

    byte[] ReadFile(string path, string gitRef);
}

public sealed record CliResult(int ExitCode, byte[] Output, string Error);

public interface ICliRunner
{
    CliResult Run(string executable, IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? env, TimeSpan timeout, int maxOutputBytes);
}

public sealed class ProcessCliRunner : ICliRunner
{
    public CliResult Run(string executable, IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? env, TimeSpan timeout, int maxOutputBytes)
    {
        var psi = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        psi.Environment["NO_COLOR"] = "1";
        psi.Environment["GH_PROMPT_DISABLED"] = "1";
        foreach (var (key, value) in env ?? new Dictionary<string, string>())
        {
            psi.Environment[key] = value;
        }

        try
        {
            using var process = Process.Start(psi);
            if (process is null)
            {
                return new CliResult(-1, [], $"{executable} 실행 실패");
            }

            process.StandardInput.Close();
            var output = new MemoryStream();
            var copy = Task.Run(() =>
            {
                var buffer = new byte[81920];
                int read;
                while ((read = process.StandardOutput.BaseStream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (output.Length + read > maxOutputBytes)
                    {
                        try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
                        return false;
                    }

                    output.Write(buffer, 0, read);
                }

                return true;
            });
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(timeout))
            {
                try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
                return new CliResult(-1, [], $"{executable} 응답이 {timeout.TotalSeconds:0}초 안에 오지 않았습니다.");
            }

            var complete = copy.Wait(TimeSpan.FromSeconds(10)) && copy.Result;
            var stderr = error.Wait(TimeSpan.FromSeconds(5)) ? error.Result : string.Empty;
            return complete
                ? new CliResult(process.ExitCode, output.ToArray(), stderr)
                : new CliResult(-1, [], "응답이 너무 큽니다.");
        }
        catch (Exception ex)
        {
            // Typically "executable not found": gh / glab is not installed.
            return new CliResult(-1, [], $"{executable}을(를) 실행할 수 없습니다. 설치되어 있는지 확인해 주세요. ({ex.Message})");
        }
    }
}

internal static class CliErrors
{
    /// <summary>The last meaningful stderr line, short enough to show in the UI.</summary>
    public static string Summarize(CliResult result, string tool)
    {
        var line = result.Error.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
        if (string.IsNullOrWhiteSpace(line))
        {
            return $"{tool} 종료 코드 {result.ExitCode}";
        }

        return line.Length > 240 ? line[..240] : line;
    }
}

public sealed class GitHubRemoteRepo(ICliRunner runner, RepoLocation location) : IRemoteRepo
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);
    private const int MaxJsonBytes = 8 * 1024 * 1024;
    private const int MaxFileBytes = 6 * 1024 * 1024;

    private IReadOnlyDictionary<string, string>? Env
        => string.Equals(location.Host, "github.com", StringComparison.OrdinalIgnoreCase)
            ? null
            : new Dictionary<string, string> { ["GH_HOST"] = location.Host };

    private string Api(string endpoint, int maxBytes, params string[] extra)
    {
        var args = new List<string> { "api", endpoint };
        args.AddRange(extra);
        var result = runner.Run("gh", args, Env, Timeout, maxBytes);
        return result.ExitCode == 0
            ? System.Text.Encoding.UTF8.GetString(result.Output)
            : throw new InvalidOperationException(CliErrors.Summarize(result, "gh"));
    }

    public string ResolveRef()
    {
        if (location.Ref is not null)
        {
            return location.Ref;
        }

        using var doc = JsonDocument.Parse(Api($"repos/{location.Path}", MaxJsonBytes));
        return doc.RootElement.TryGetProperty("default_branch", out var b) && b.ValueKind == JsonValueKind.String
            ? b.GetString()!
            : throw new InvalidOperationException("기본 브랜치를 알 수 없습니다.");
    }

    public IReadOnlyList<RemoteFile> ListFiles(string directory, string gitRef)
    {
        using var doc = JsonDocument.Parse(Api($"repos/{location.Path}/git/trees/{Uri.EscapeDataString(gitRef)}?recursive=1", MaxJsonBytes));
        var root = doc.RootElement;
        if (root.TryGetProperty("truncated", out var truncated) && truncated.ValueKind == JsonValueKind.True)
        {
            throw new InvalidOperationException("저장소가 너무 커서 파일 목록을 다 가져올 수 없습니다.");
        }

        var prefix = directory.Trim('/') + "/";
        var files = new List<RemoteFile>();
        if (root.TryGetProperty("tree", out var tree) && tree.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in tree.EnumerateArray())
            {
                var path = e.TryGetProperty("path", out var p) ? p.GetString() : null;
                if (path is null || !path.StartsWith(prefix, StringComparison.Ordinal)
                    || !e.TryGetProperty("type", out var t) || t.GetString() != "blob")
                {
                    continue;
                }

                files.Add(new RemoteFile(
                    path,
                    e.TryGetProperty("size", out var s) && s.TryGetInt64(out var size) ? size : 0,
                    e.TryGetProperty("sha", out var sha) ? sha.GetString() ?? "" : ""));
            }
        }

        return files;
    }

    public byte[] ReadFile(string path, string gitRef)
    {
        var escaped = string.Join('/', path.Split('/').Select(Uri.EscapeDataString));
        var result = runner.Run(
            "gh",
            ["api", $"repos/{location.Path}/contents/{escaped}?ref={Uri.EscapeDataString(gitRef)}", "-H", "Accept: application/vnd.github.raw"],
            Env,
            Timeout,
            MaxFileBytes);
        return result.ExitCode == 0 ? result.Output : throw new InvalidOperationException(CliErrors.Summarize(result, "gh"));
    }
}

public sealed class GitLabRemoteRepo(ICliRunner runner, RepoLocation location) : IRemoteRepo
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);
    private const int MaxJsonBytes = 8 * 1024 * 1024;
    private const int MaxFileBytes = 6 * 1024 * 1024;
    private const int MaxPages = 20;

    private string Project => Uri.EscapeDataString(location.Path);

    private IReadOnlyDictionary<string, string>? Env
        => string.Equals(location.Host, "gitlab.com", StringComparison.OrdinalIgnoreCase)
            ? null
            : new Dictionary<string, string> { ["GITLAB_HOST"] = location.Host };

    private byte[] Api(string endpoint, int maxBytes)
    {
        var result = runner.Run("glab", ["api", endpoint], Env, Timeout, maxBytes);
        return result.ExitCode == 0 ? result.Output : throw new InvalidOperationException(CliErrors.Summarize(result, "glab"));
    }

    public string ResolveRef()
    {
        if (location.Ref is not null)
        {
            return location.Ref;
        }

        using var doc = JsonDocument.Parse(Api($"projects/{Project}", MaxJsonBytes));
        return doc.RootElement.TryGetProperty("default_branch", out var b) && b.ValueKind == JsonValueKind.String
            ? b.GetString()!
            : throw new InvalidOperationException("기본 브랜치를 알 수 없습니다.");
    }

    public IReadOnlyList<RemoteFile> ListFiles(string directory, string gitRef)
    {
        var files = new List<RemoteFile>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var json = Api(
                $"projects/{Project}/repository/tree?path={Uri.EscapeDataString(directory.Trim('/'))}&recursive=true&per_page=100&page={page}&ref={Uri.EscapeDataString(gitRef)}",
                MaxJsonBytes);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                break;
            }

            var count = 0;
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                count++;
                if (e.TryGetProperty("type", out var t) && t.GetString() == "blob" && e.TryGetProperty("path", out var p) && p.GetString() is { } path)
                {
                    files.Add(new RemoteFile(path, 0, e.TryGetProperty("id", out var id) ? id.GetString() ?? "" : ""));
                }
            }

            if (count < 100)
            {
                break;
            }
        }

        return files;
    }

    public byte[] ReadFile(string path, string gitRef)
        => Api($"projects/{Project}/repository/files/{Uri.EscapeDataString(path)}/raw?ref={Uri.EscapeDataString(gitRef)}", MaxFileBytes);
}

public static class RemoteRepoFactory
{
    public static IRemoteRepo Create(ICliRunner runner, RepoLocation location)
        => location.Kind == RepoHostKind.GitHub ? new GitHubRemoteRepo(runner, location) : new GitLabRemoteRepo(runner, location);
}
