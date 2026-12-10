namespace Grove.Core.Core.Services;

/// <summary>
/// A process's PATH is a snapshot taken when it started. Grove is often launched by the installer
/// (whose environment predates the PATH it just registered) or stays open while the user installs
/// claude/codex/agy, so the snapshot goes stale. This rebuilds PATH from the registry
/// (Machine + User) and keeps any process-only entries, then writes it back to the process so that
/// CLI detection, Process.Start and the environment of newly spawned terminals all see it.
/// </summary>
public static class EnvironmentPath
{
    private static readonly object Sync = new();

    public static string Refresh()
    {
        lock (Sync)
        {
            var current = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            if (!OperatingSystem.IsWindows())
            {
                return current;
            }

            string? machine = null;
            string? user = null;
            try
            {
                machine = Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.Machine);
                user = Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.User);
            }
            catch
            {
                // Registry unavailable (restricted environment): keep the process snapshot.
            }

            if (string.IsNullOrWhiteSpace(machine) && string.IsNullOrWhiteSpace(user))
            {
                return current;
            }

            var merged = Merge(machine, user, current);
            if (!string.Equals(merged, current, StringComparison.Ordinal))
            {
                Environment.SetEnvironmentVariable("PATH", merged);
            }

            return merged;
        }
    }

    public static string Merge(params string?[] sources)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var source in sources)
        {
            if (string.IsNullOrWhiteSpace(source))
            {
                continue;
            }

            foreach (var raw in source.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var entry = Environment.ExpandEnvironmentVariables(raw.Trim());
                if (entry.Length == 0)
                {
                    continue;
                }

                var key = entry.Trim('"').TrimEnd('\\', '/');
                if (seen.Add(key))
                {
                    result.Add(entry);
                }
            }
        }

        return string.Join(Path.PathSeparator, result);
    }
}
