using Pylon.Core.Services;

namespace Pylon.Core.Chat;

/// <summary>
/// agy / grok 실행 파일을 찾는다. GUI 앱의 오래된 PATH를 피하려고 레지스트리 PATH를 먼저 합치고,
/// PATH 에 없으면 각 CLI 가 기본으로 설치되는 자리를 본다 (grok: ~/.grok/bin, agy: %LOCALAPPDATA%\agy\bin).
/// </summary>
public static class AgentCliLocator
{
    public static string? FindAgy() =>
        FindOnPath("agy") ?? FirstExisting(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy", "bin", "agy.exe"));

    public static string? FindGrok()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return FindOnPath("grok") ?? FirstExisting(
            Path.Combine(home, ".grok", "bin", "grok.exe"),
            Path.Combine(home, ".grok", "bin", "grok"));
    }

    /// <summary>Chat 모드에서 고를 수 있게 설치 여부를 확인한다. grok 은 PATH 밖의 기본 설치 자리도 인정한다.</summary>
    public static bool IsInstalled(string command)
    {
        if (PylonPluginInstallerService.IsExecutableOnPath(command))
        {
            return true;
        }

        return command.Trim().ToLowerInvariant() switch
        {
            "grok" => FindGrok() is not null,
            "agy" => FindAgy() is not null,
            _ => false
        };
    }

    private static string? FindOnPath(string name)
    {
        var pathVar = EnvironmentPath.Refresh();
        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var candidateName in new[] { name + ".exe", name + ".cmd" })
            {
                try
                {
                    var candidate = Path.Combine(dir.Trim().Trim('"'), candidateName);
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
                catch (ArgumentException)
                {
                    // 잘못된 PATH 항목.
                }
            }
        }

        return null;
    }

    private static string? FirstExisting(params string[] paths) => paths.FirstOrDefault(File.Exists);
}
