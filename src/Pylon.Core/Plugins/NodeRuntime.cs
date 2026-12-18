using System.Diagnostics;
using System.Text.RegularExpressions;
using Pylon.Core.Services;

namespace Pylon.Core.Plugins;

public sealed record NodeRuntimeInfo(bool IsAvailable, string? Path, Version? Version, string Message)
{
    public int Major => Version?.Major ?? 0;
    public bool Meets(int minMajor) => IsAvailable && Major >= minMajor;

    public static NodeRuntimeInfo Missing { get; } = new(false, null, null, "Node.js를 찾을 수 없습니다.");
}

public interface INodeRuntimeProbe
{
    /// <summary>Re-reads PATH from the registry and runs `node --version`.</summary>
    NodeRuntimeInfo Probe();
}

/// <summary>
/// Folders NodeRuntime searches. GUI apps do not run the user's shell profile, so version
/// managers such as fnm never get a chance to put node.exe on PATH.
/// </summary>
public sealed record NodeSearchEnvironment(
    string PathEnv,
    string ProgramFiles,
    string ProgramFilesX86,
    string LocalAppData,
    string AppData,
    string UserProfile,
    string ProgramData,
    string? FnmDir,
    string? NvmHome,
    string? NvmSymlink,
    string? VoltaHome)
{
    public static NodeSearchEnvironment Current()
    {
        return new NodeSearchEnvironment(
            Environment.GetEnvironmentVariable("PATH") ?? string.Empty,
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            FirstNonEmpty(Environment.GetEnvironmentVariable("FNM_DIR"), UserOrMachine("FNM_DIR")),
            FirstNonEmpty(Environment.GetEnvironmentVariable("NVM_HOME"), UserOrMachine("NVM_HOME")),
            FirstNonEmpty(Environment.GetEnvironmentVariable("NVM_SYMLINK"), UserOrMachine("NVM_SYMLINK")),
            FirstNonEmpty(Environment.GetEnvironmentVariable("VOLTA_HOME"), UserOrMachine("VOLTA_HOME")));
    }

    private static string? UserOrMachine(string name)
    {
        try
        {
            return FirstNonEmpty(
                Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User),
                Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.Machine));
        }
        catch
        {
            return null;
        }
    }

    private static string? FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
}

/// <summary>Finds node.exe on PATH and in the install locations common Windows Node setups use.</summary>
public static class NodeLocator
{
    public const string ExecutableName = "node.exe";

    public static string? FindExisting(NodeSearchEnvironment? environment = null)
        => EnumerateCandidates(environment).FirstOrDefault(File.Exists);

    public static IReadOnlyList<string> EnumerateCandidates(NodeSearchEnvironment? environment = null)
    {
        var env = environment ?? NodeSearchEnvironment.Current();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<string>();

        foreach (var dir in SplitPath(env.PathEnv))
        {
            Add(candidates, seen, Path.Combine(dir, ExecutableName));
        }

        foreach (var path in KnownInstallPaths(env))
        {
            Add(candidates, seen, path);
        }

        return candidates;
    }

    private static IEnumerable<string> KnownInstallPaths(NodeSearchEnvironment env)
    {
        // Current/default pointers first so a version manager wins over a leftover Program Files copy
        // when PATH itself has no node.exe.
        foreach (var dir in new[]
                 {
                     env.NvmSymlink,
                     Combine(env.VoltaHome, "bin"),
                     Combine(env.LocalAppData, "Volta", "bin"),
                     Combine(env.UserProfile, ".volta", "bin"),
                     Combine(FnmRoot(env), "aliases", "default"),
                     Combine(env.LocalAppData, "fnm", "aliases", "default"),
                     env.NvmHome
                 })
        {
            if (!string.IsNullOrWhiteSpace(dir))
            {
                yield return Path.Combine(dir, ExecutableName);
            }
        }

        foreach (var dir in new[]
                 {
                     Combine(env.ProgramFiles, "nodejs"),
                     Combine(env.ProgramFilesX86, "nodejs"),
                     Combine(env.LocalAppData, "Programs", "nodejs"),
                     Combine(env.UserProfile, "scoop", "apps", "nodejs", "current"),
                     Combine(env.UserProfile, "scoop", "apps", "nodejs-lts", "current"),
                     Combine(env.LocalAppData, "scoop", "apps", "nodejs", "current"),
                     Combine(env.LocalAppData, "scoop", "apps", "nodejs-lts", "current"),
                     Combine(env.ProgramData, "chocolatey", "bin"),
                     Combine(env.LocalAppData, "Microsoft", "WinGet", "Links")
                 })
        {
            if (!string.IsNullOrWhiteSpace(dir))
            {
                yield return Path.Combine(dir, ExecutableName);
            }
        }

        foreach (var path in VersionedInstalls(FnmRoot(env), Path.Combine("installation", ExecutableName)))
        {
            yield return path;
        }

        foreach (var path in VersionedInstalls(env.NvmHome ?? Combine(env.AppData, "nvm"), ExecutableName))
        {
            yield return path;
        }

        foreach (var path in VersionedInstalls(Combine(env.AppData, "nvm"), ExecutableName))
        {
            yield return path;
        }
    }

    private static IEnumerable<string> VersionedInstalls(string? root, string relativeExe)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
        {
            yield break;
        }

        IEnumerable<string> dirs;
        try
        {
            dirs = Directory.EnumerateDirectories(root);
        }
        catch
        {
            yield break;
        }

        foreach (var dir in dirs
                     .Select(path => (Path: path, Version: ParseVersionFolder(Path.GetFileName(path))))
                     .Where(x => x.Version is not null)
                     .OrderByDescending(x => x.Version)
                     .Select(x => x.Path))
        {
            yield return Path.Combine(dir, relativeExe);
        }

        // fnm stores installs under node-versions\vX.Y.Z\installation.
        var nested = Path.Combine(root, "node-versions");
        if (!string.Equals(Path.GetFullPath(root), Path.GetFullPath(nested), StringComparison.OrdinalIgnoreCase)
            && Directory.Exists(nested))
        {
            foreach (var path in VersionedInstalls(nested, relativeExe))
            {
                yield return path;
            }
        }
    }

    private static Version? ParseVersionFolder(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var text = name.StartsWith('v') || name.StartsWith('V') ? name[1..] : name;
        return Version.TryParse(text, out var version) ? version : null;
    }

    private static string? FnmRoot(NodeSearchEnvironment env)
        => FirstExistingDirectory(env.FnmDir, Combine(env.AppData, "fnm"), Combine(env.LocalAppData, "fnm"));

    private static string? FirstExistingDirectory(params string?[] paths)
    {
        foreach (var path in paths)
        {
            if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
            {
                return path;
            }
        }

        return paths.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p));
    }

    private static IEnumerable<string> SplitPath(string pathEnv)
    {
        foreach (var raw in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string dir;
            try
            {
                dir = raw.Trim('"');
            }
            catch
            {
                continue;
            }

            if (dir.Length > 0)
            {
                yield return dir;
            }
        }
    }

    private static void Add(List<string> candidates, HashSet<string> seen, string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            if (seen.Add(full))
            {
                candidates.Add(full);
            }
        }
        catch
        {
            // Malformed PATH or install path.
        }
    }

    private static string? Combine(string? root, params string[] parts)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return null;
        }

        return Path.Combine([root, .. parts]);
    }
}

public sealed partial class NodeRuntimeProbe : INodeRuntimeProbe
{
    [GeneratedRegex(@"v?(\d+)\.(\d+)\.(\d+)", RegexOptions.Compiled)]
    private static partial Regex VersionRegex();

    private readonly string? _explicitNodePath;
    private readonly Func<NodeSearchEnvironment>? _searchEnvironment;

    public NodeRuntimeProbe(string? explicitNodePath = null, Func<NodeSearchEnvironment>? searchEnvironment = null)
    {
        _explicitNodePath = string.IsNullOrWhiteSpace(explicitNodePath) ? null : explicitNodePath.Trim();
        _searchEnvironment = searchEnvironment;
    }

    public NodeRuntimeInfo Probe()
    {
        // GUI apps launched by an installer often hold a stale PATH; pick up a freshly installed Node.
        EnvironmentPath.Refresh();

        if (_explicitNodePath is not null)
        {
            return TryProbe(_explicitNodePath) ?? NodeRuntimeInfo.Missing;
        }

        var search = _searchEnvironment?.Invoke() ?? NodeSearchEnvironment.Current();
        NodeRuntimeInfo? lastFailure = null;
        foreach (var candidate in NodeLocator.EnumerateCandidates(search))
        {
            if (!File.Exists(candidate))
            {
                continue;
            }

            var result = TryProbe(candidate);
            if (result is { IsAvailable: true })
            {
                return result;
            }

            lastFailure = result ?? lastFailure;
        }

        return lastFailure ?? NodeRuntimeInfo.Missing;
    }

    private static NodeRuntimeInfo? TryProbe(string path)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = path,
                ArgumentList = { "--version" },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });

            if (process is null)
            {
                return NodeRuntimeInfo.Missing;
            }

            var output = process.StandardOutput.ReadToEnd();
            if (!process.WaitForExit(5000))
            {
                try { process.Kill(); } catch { /* best effort */ }
                return new NodeRuntimeInfo(false, path, null, "node --version 응답이 없습니다.");
            }

            var match = VersionRegex().Match(output);
            if (process.ExitCode != 0 || !match.Success)
            {
                return new NodeRuntimeInfo(false, path, null, "node 버전을 확인할 수 없습니다.");
            }

            var version = new Version(
                int.Parse(match.Groups[1].Value),
                int.Parse(match.Groups[2].Value),
                int.Parse(match.Groups[3].Value));
            return new NodeRuntimeInfo(true, path, version, $"Node.js {version}");
        }
        catch (Exception ex)
        {
            return new NodeRuntimeInfo(false, path, null, $"node 실행 실패: {ex.Message}");
        }
    }
}
