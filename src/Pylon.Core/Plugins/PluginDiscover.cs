using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Pylon.Core.Plugins;

/// <summary>One choice a plugin's discover script offers for a settings field (e.g. a repo the account can reach).</summary>
public sealed record PluginPickOption(string Value, string Label, string Group);

public sealed record PluginDiscoverResult(bool Succeeded, IReadOnlyList<PluginPickOption> Options, string Message)
{
    public static PluginDiscoverResult Fail(string message) => new(false, [], message);
}

public interface IPluginDiscoverRunner
{
    /// <summary>Runs the plugin's discover script once and returns its JSON output.</summary>
    PluginDiscoverResult Run(string nodePath, string scriptPath, string workingDirectory, IReadOnlyDictionary<string, string> env, TimeSpan timeout);
}

public static class PluginDiscoverParser
{
    public const int MaxOptions = 2000;
    public const int MaxOutputBytes = 2 * 1024 * 1024;

    /// <summary>{ "options": [{ "value", "label", "group" }], "warnings": [..], "error": ".." } -> result. Untrusted text: bad rows are skipped.</summary>
    public static PluginDiscoverResult Parse(string stdout)
    {
        try
        {
            using var doc = JsonDocument.Parse(stdout);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return PluginDiscoverResult.Fail("목록 형식이 올바르지 않습니다.");
            }

            if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(err.GetString()))
            {
                return PluginDiscoverResult.Fail(err.GetString()!);
            }

            var options = new List<PluginPickOption>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (root.TryGetProperty("options", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    if (el.ValueKind != JsonValueKind.Object || options.Count >= MaxOptions)
                    {
                        continue;
                    }

                    var value = Str(el, "value");
                    if (string.IsNullOrWhiteSpace(value) || value.Contains('\n') || value.Contains('\r') || !seen.Add(value))
                    {
                        continue;
                    }

                    var label = Str(el, "label");
                    options.Add(new PluginPickOption(value, string.IsNullOrWhiteSpace(label) ? value : label, Str(el, "group")));
                }
            }

            var warnings = new List<string>();
            if (root.TryGetProperty("warnings", out var w) && w.ValueKind == JsonValueKind.Array)
            {
                warnings.AddRange(w.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!));
            }

            return new PluginDiscoverResult(true, options, string.Join(" / ", warnings));
        }
        catch (JsonException)
        {
            return PluginDiscoverResult.Fail("목록을 읽지 못했습니다.");
        }
    }

    private static string Str(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;
}

/// <summary>Runs the discover script with node: no shell, no stdin, bounded time and output.</summary>
public sealed class NodePluginDiscoverRunner : IPluginDiscoverRunner
{
    public PluginDiscoverResult Run(string nodePath, string scriptPath, string workingDirectory, IReadOnlyDictionary<string, string> env, TimeSpan timeout)
    {
        var psi = new ProcessStartInfo(nodePath)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add(scriptPath);
        foreach (var (key, value) in env)
        {
            psi.Environment[key] = value;
        }

        try
        {
            using var process = Process.Start(psi);
            if (process is null)
            {
                return PluginDiscoverResult.Fail("목록 스크립트를 시작하지 못했습니다.");
            }

            process.StandardInput.Close();
            process.ErrorDataReceived += (_, _) => { };
            process.BeginErrorReadLine();
            var read = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(timeout))
            {
                try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
                return PluginDiscoverResult.Fail("목록을 가져오는 데 너무 오래 걸립니다.");
            }

            if (!read.Wait(TimeSpan.FromSeconds(5)))
            {
                return PluginDiscoverResult.Fail("목록을 읽지 못했습니다.");
            }

            var text = read.Result;
            return text.Length > PluginDiscoverParser.MaxOutputBytes
                ? PluginDiscoverResult.Fail("목록이 너무 큽니다.")
                : PluginDiscoverParser.Parse(text);
        }
        catch (Exception ex)
        {
            return PluginDiscoverResult.Fail($"목록 스크립트 실행 실패: {ex.Message}");
        }
    }
}
