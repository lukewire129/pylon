using System.Diagnostics;

namespace Pylon.Core.Plugins;

/// <summary>
/// Builds the environment for plugin processes. Parent variables are not inherited:
/// only OS/runtime values, proxy and CA settings, and gh/glab login settings are copied,
/// then the PYLON_PLUGIN_* values for this launch are added.
/// </summary>
public static class PluginProcessEnvironment
{
    private static readonly HashSet<string> AllowedParentVariables = new(StringComparer.OrdinalIgnoreCase)
    {
        "PATH", "PATHEXT", "SYSTEMROOT", "WINDIR", "COMSPEC",
        "TEMP", "TMP",
        "USERPROFILE", "USERNAME", "USERDOMAIN", "HOMEDRIVE", "HOMEPATH", "HOME",
        "APPDATA", "LOCALAPPDATA",
        "PROGRAMDATA", "PROGRAMFILES", "PROGRAMFILES(X86)", "PROGRAMW6432",
        "COMMONPROGRAMFILES", "COMMONPROGRAMFILES(X86)", "COMMONPROGRAMW6432",
        "ALLUSERSPROFILE", "PUBLIC", "COMPUTERNAME", "OS",
        "NUMBER_OF_PROCESSORS", "PROCESSOR_ARCHITECTURE", "PROCESSOR_IDENTIFIER",
        "HTTP_PROXY", "HTTPS_PROXY", "NO_PROXY", "ALL_PROXY",
        "SSL_CERT_FILE", "SSL_CERT_DIR", "NODE_EXTRA_CA_CERTS", "REQUESTS_CA_BUNDLE", "CURL_CA_BUNDLE",
        "GH_TOKEN", "GITHUB_TOKEN", "GH_ENTERPRISE_TOKEN", "GH_HOST", "GH_CONFIG_DIR",
        "GITLAB_TOKEN", "GITLAB_HOST", "GLAB_CONFIG_DIR"
    };

    public static Dictionary<string, string> Create(
        IReadOnlyDictionary<string, string> pluginVariables,
        string? nodeExecutablePath = null)
    {
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            var key = entry.Key?.ToString();
            var value = entry.Value?.ToString();
            if (string.IsNullOrEmpty(key) || value is null || !AllowedParentVariables.Contains(key))
            {
                continue;
            }

            environment[key] = value;
        }

        foreach (var (key, value) in pluginVariables)
        {
            environment[key] = value;
        }

        PrependNodeDirectory(environment, nodeExecutablePath);
        return environment;
    }

    /// <summary>
    /// Puts the directory that contains the chosen node.exe first on PATH so plugin child
    /// processes find the same Node even when a version manager never updated the GUI PATH.
    /// </summary>
    public static void PrependNodeDirectory(IDictionary<string, string> environment, string? nodeExecutablePath)
    {
        if (string.IsNullOrWhiteSpace(nodeExecutablePath))
        {
            return;
        }

        string? directory;
        try
        {
            directory = Path.GetDirectoryName(Path.GetFullPath(nodeExecutablePath.Trim()));
        }
        catch
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(directory))
        {
            return;
        }

        environment.TryGetValue("PATH", out var pathEnv);
        var entries = (pathEnv ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(entry => !string.Equals(entry.Trim('"').TrimEnd('\\', '/'), directory.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase));
        environment["PATH"] = string.Join(Path.PathSeparator, new[] { directory }.Concat(entries));
    }

    /// <summary>Replaces the inherited process environment with <paramref name="environment"/>.</summary>
    public static void Apply(ProcessStartInfo startInfo, IReadOnlyDictionary<string, string> environment)
    {
        startInfo.Environment.Clear();
        foreach (var (key, value) in environment)
        {
            startInfo.Environment[key] = value;
        }
    }
}
