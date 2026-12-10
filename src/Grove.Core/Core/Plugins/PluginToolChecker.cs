using System.Diagnostics;
using Grove.Core.Core.Services;

namespace Grove.Core.Core.Plugins;

public sealed record PluginToolStatus(string Name, bool Installed, bool Authenticated, string Detail)
{
    public bool IsReady => Installed && Authenticated;
}

public interface IPluginToolChecker
{
    /// <summary>Checks that the tool is installed and logged in. <paramref name="host"/> narrows the login check (self-hosted GitLab).</summary>
    PluginToolStatus Check(string name, string? host);
}

/// <summary>
/// Read-only check of the CLI tools a plugin may depend on. Only allow-listed tools and a fixed
/// `auth status` command are ever run, so a plugin.json cannot make Grove execute anything else.
/// </summary>
public sealed class PluginToolChecker : IPluginToolChecker
{
    public static readonly IReadOnlySet<string> AllowedTools = new HashSet<string>(StringComparer.Ordinal) { "gh", "glab" };

    private const int TimeoutMs = 10_000;

    public PluginToolStatus Check(string name, string? host)
    {
        if (!AllowedTools.Contains(name))
        {
            return new PluginToolStatus(name, false, false, $"{name}은(는) 지원하지 않는 도구입니다.");
        }

        EnvironmentPath.Refresh();
        var exe = FindOnPath(name);
        if (exe is null)
        {
            return new PluginToolStatus(name, false, false, $"{name}이(가) 설치되어 있지 않습니다.");
        }

        try
        {
            var args = new List<string> { "auth", "status" };
            if (name == "glab" && IsPlainHost(host))
            {
                args.Add("--hostname");
                args.Add(host!);
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = exe,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var arg in args)
            {
                startInfo.ArgumentList.Add(arg);
            }

            using var process = Process.Start(startInfo);

            if (process is null)
            {
                return new PluginToolStatus(name, true, false, $"{name}을(를) 실행할 수 없습니다.");
            }

            // Drain both pipes so a chatty tool can never block on a full buffer.
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(TimeoutMs))
            {
                try { process.Kill(entireProcessTree: true); } catch { /* best effort */ }
                return new PluginToolStatus(name, true, false, $"{name} 로그인 확인이 시간 안에 끝나지 않았습니다.");
            }

            _ = stdout.Result;
            _ = stderr.Result;
            return process.ExitCode == 0
                ? new PluginToolStatus(name, true, true, $"{name} 설치됨 · 로그인됨")
                : new PluginToolStatus(name, true, false, $"{name}에 로그인되어 있지 않습니다. 터미널에서 `{name} auth login`을 실행해 주세요.");
        }
        catch (Exception ex)
        {
            return new PluginToolStatus(name, true, false, $"{name} 확인 실패: {ex.Message}");
        }
    }

    // A hostname goes onto a command line; accept only plain host names.
    private static bool IsPlainHost(string? host)
        => !string.IsNullOrWhiteSpace(host) && host.All(c => char.IsLetterOrDigit(c) || c is '.' or '-') && !host.StartsWith('-');

    private static string? FindOnPath(string tool)
    {
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim('"'), tool + ".exe");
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
}
