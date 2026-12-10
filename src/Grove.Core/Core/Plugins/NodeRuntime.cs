using System.Diagnostics;
using System.Text.RegularExpressions;
using Grove.Core.Core.Services;

namespace Grove.Core.Core.Plugins;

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

public sealed partial class NodeRuntimeProbe : INodeRuntimeProbe
{
    [GeneratedRegex(@"v?(\d+)\.(\d+)\.(\d+)", RegexOptions.Compiled)]
    private static partial Regex VersionRegex();

    private readonly string? _explicitNodePath;

    public NodeRuntimeProbe(string? explicitNodePath = null)
    {
        _explicitNodePath = string.IsNullOrWhiteSpace(explicitNodePath) ? null : explicitNodePath.Trim();
    }

    public NodeRuntimeInfo Probe()
    {
        // GUI apps launched by an installer often hold a stale PATH; pick up a freshly installed Node.
        EnvironmentPath.Refresh();

        var path = _explicitNodePath ?? FindOnPath() ?? FindInProgramFiles();
        if (path is null)
        {
            return NodeRuntimeInfo.Missing;
        }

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

    private static string? FindOnPath()
    {
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathVar.Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var candidate = System.IO.Path.Combine(dir.Trim('"'), "node.exe");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch
            {
                // Malformed PATH entry.
            }
        }

        return null;
    }

    private static string? FindInProgramFiles()
    {
        foreach (var folder in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
        {
            var root = Environment.GetFolderPath(folder);
            if (string.IsNullOrEmpty(root))
            {
                continue;
            }

            var candidate = System.IO.Path.Combine(root, "nodejs", "node.exe");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }
}
