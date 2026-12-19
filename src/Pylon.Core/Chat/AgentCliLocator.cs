using Pylon.Core.Services;

namespace Pylon.Core.Chat;

/// <summary>
/// Optional roots used when looking up an agent CLI. Tests pass explicit folders so detection
/// does not depend on the machine PATH or the real user profile.
/// </summary>
public sealed record AgentCliSearch(
    string? PathEnv = null,
    string? UserProfile = null,
    string? LocalAppData = null,
    string? AppData = null)
{
    public static AgentCliSearch FromEnvironment() => new(
        PathEnv: EnvironmentPath.Refresh(),
        UserProfile: Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        LocalAppData: Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        AppData: Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
}

/// <summary>
/// Finds installed agent CLIs from real binaries: PATH entries (including Windows npm shims)
/// and each tool's default install folder. A leftover config directory such as ~/.claude is
/// not treated as an installation signal.
/// </summary>
public static class AgentCliLocator
{
    public static readonly string[] SupportedCommands = ["claude", "codex", "agy", "grok", "opencode"];

    private static readonly string[] WindowsShimExtensions = [".exe", ".cmd", ".bat", ".ps1", ""];

    public static string? FindAgy(AgentCliSearch? search = null) => Find("agy", search);

    public static string? FindGrok(AgentCliSearch? search = null) => Find("grok", search);

    /// <summary>True when a supported agent CLI binary is present on this PC.</summary>
    public static bool IsInstalled(string command, AgentCliSearch? search = null) =>
        Find(command, search) is not null;

    /// <summary>PATH-only lookup used by callers that already handle default install folders.</summary>
    public static bool IsOnPath(string command, string? pathEnv = null) =>
        FindOnPath(Normalize(command), pathEnv ?? EnvironmentPath.Refresh()) is not null;

    public static string? Find(string command, AgentCliSearch? search = null)
    {
        var name = Normalize(command);
        if (name.Length == 0)
        {
            return null;
        }

        var roots = search ?? AgentCliSearch.FromEnvironment();
        var pathEnv = roots.PathEnv ?? EnvironmentPath.Refresh();
        return FindOnPath(name, pathEnv) ?? FindInStandardLocations(name, roots);
    }

    public static IReadOnlyList<string> ListInstalled(
        IEnumerable<string>? commands = null,
        AgentCliSearch? search = null)
    {
        var roots = search ?? AgentCliSearch.FromEnvironment();
        return (commands ?? SupportedCommands)
            .Where(command => IsInstalled(command, roots))
            .Select(Normalize)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string? FindOnPath(string name, string pathVar)
    {
        if (string.IsNullOrWhiteSpace(pathVar))
        {
            return null;
        }

        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var found = FirstExistingInDirectory(dir.Trim().Trim('"'), name);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static string? FindInStandardLocations(string name, AgentCliSearch roots)
    {
        var candidates = new List<string>();
        var home = roots.UserProfile;
        var localAppData = roots.LocalAppData;
        var appData = roots.AppData;

        if (!string.IsNullOrWhiteSpace(home))
        {
            AddCandidates(candidates, Path.Combine(home, ".local", "bin"), name);
        }

        if (!string.IsNullOrWhiteSpace(appData))
        {
            AddCandidates(candidates, Path.Combine(appData, "npm"), name);
        }

        switch (name)
        {
            case "grok" when !string.IsNullOrWhiteSpace(home):
                AddCandidates(candidates, Path.Combine(home, ".grok", "bin"), name);
                break;
            case "agy" when !string.IsNullOrWhiteSpace(localAppData):
                AddCandidates(candidates, Path.Combine(localAppData, "agy", "bin"), name);
                break;
            case "opencode" when !string.IsNullOrWhiteSpace(home):
                AddCandidates(candidates, Path.Combine(home, ".opencode", "bin"), name);
                break;
        }

        return candidates.FirstOrDefault(File.Exists);
    }

    private static void AddCandidates(List<string> candidates, string directory, string name)
    {
        foreach (var fileName in CandidateFileNames(name))
        {
            candidates.Add(Path.Combine(directory, fileName));
        }
    }

    private static string? FirstExistingInDirectory(string directory, string name)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return null;
        }

        try
        {
            foreach (var fileName in CandidateFileNames(name))
            {
                var candidate = Path.Combine(directory, fileName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }
        catch (ArgumentException)
        {
            // Malformed PATH entry.
        }
        catch (IOException)
        {
            // Unreadable directory.
        }

        return null;
    }

    private static IEnumerable<string> CandidateFileNames(string name)
    {
        if (OperatingSystem.IsWindows())
        {
            foreach (var ext in WindowsShimExtensions)
            {
                yield return name + ext;
            }

            yield break;
        }

        yield return name;
    }

    private static string Normalize(string? command) =>
        (command ?? string.Empty).Trim().ToLowerInvariant();
}
