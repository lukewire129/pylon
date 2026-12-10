using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Grove.Core.Core.Domain;

namespace Grove.Core.Core.Services;

public enum DoctorLevel
{
    Ok,
    Warn,
    Error
}

public sealed record DoctorFinding(DoctorLevel Level, string Title, string Detail, string? Fix = null);

public sealed record GroveProcessInfo(int Pid, string? ExePath, string? Version, bool IsDaemon);

/// <summary>Everything <see cref="GroveDoctor.Check"/> looks at, gathered up front so the checks stay testable.</summary>
public sealed record GroveDoctorInput(
    string StateFilePath,
    string SelfExePath,
    string SelfVersion,
    IReadOnlyList<GroveProcessInfo> OtherGroveProcesses,
    bool HookScriptExists,
    bool HookScriptCurrent,
    bool AnyAgentHookInstalled,
    IReadOnlyList<string> GroveExecutablesOnPath);

/// <summary>
/// Checks a Grove install for things that break silently: a state file this build can't read or must
/// not write, other Grove builds still running (they rewrite state.json in their own format), stale
/// hooks, and which grove.exe the terminal actually runs.
/// </summary>
public static class GroveDoctor
{
    public static async Task<GroveDoctorInput> GatherAsync(CancellationToken cancellationToken = default)
    {
        var selfPath = Environment.ProcessPath ?? string.Empty;
        var installer = new GrovePluginInstallerService();
        var daemon = await GroveTerminalDaemonClient.PingAsync(cancellationToken: cancellationToken).ConfigureAwait(false);

        return new GroveDoctorInput(
            GrovePaths.DefaultStateFilePath,
            selfPath,
            CurrentVersion(),
            FindOtherGroveProcesses(daemon?.Pid),
            File.Exists(installer.HookScriptPath),
            installer.IsHookScriptCurrent(),
            installer.GetStatus().Any(s => s.IsInstalled),
            FindOnPath("grove.exe", EnvironmentPath.Refresh()));
    }

    public static IReadOnlyList<DoctorFinding> Check(GroveDoctorInput input)
    {
        var findings = new List<DoctorFinding> { CheckStateFile(input.StateFilePath) };
        findings.AddRange(CheckProcesses(input));
        findings.Add(CheckHooks(input));
        findings.Add(CheckPath(input));
        return findings;
    }

    /// <summary>0 = all fine, 1 = warnings only, 2 = at least one problem.</summary>
    public static int ExitCode(IReadOnlyList<DoctorFinding> findings) =>
        findings.Any(f => f.Level == DoctorLevel.Error) ? 2
        : findings.Any(f => f.Level == DoctorLevel.Warn) ? 1
        : 0;

    private static DoctorFinding CheckStateFile(string path)
    {
        const string title = "저장 파일";
        if (!File.Exists(path))
        {
            return new(DoctorLevel.Ok, title, $"아직 없음 (처음 실행할 때 만들어짐): {path}");
        }

        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            root = doc.RootElement.Clone();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new(DoctorLevel.Error, title, $"읽을 수 없음: {path} ({ex.Message})",
                "같은 폴더의 state.json.bak-* 백업으로 되돌리세요.");
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            return new(DoctorLevel.Error, title, $"형식이 올바르지 않음: {path}",
                "같은 폴더의 state.json.bak-* 백업으로 되돌리세요.");
        }

        if (HasProperty(root, "tickets") && !HasProperty(root, "works"))
        {
            return new(DoctorLevel.Error, title,
                $"작업 이름 변경 전 형식(tickets)이라 이 버전은 작업 목록을 읽지 못합니다: {path}",
                "이 파일을 지우거나 덮어쓰지 말고 개발자에게 알려 주세요.");
        }

        var version = JsonAppStateStore.ReadSchemaVersion(path);
        var current = AppPersistedState.CurrentSchemaVersion;
        if (version > current)
        {
            return new(DoctorLevel.Error, title,
                $"더 새 Grove가 쓴 형식(v{version})이라 이 버전(v{current})은 저장하지 않습니다: {path}",
                "Grove를 최신 버전으로 설치하세요.");
        }

        return version < current
            ? new(DoctorLevel.Ok, title, $"v{version} → 다음 실행 때 v{current}로 저장됨: {path}")
            : new(DoctorLevel.Ok, title, $"v{current}: {path}");
    }

    private static IEnumerable<DoctorFinding> CheckProcesses(GroveDoctorInput input)
    {
        const string title = "실행 중인 Grove";
        var others = input.OtherGroveProcesses
            .Where(p => !string.Equals(p.Version, input.SelfVersion, StringComparison.Ordinal))
            .ToList();
        if (others.Count == 0)
        {
            yield return new(DoctorLevel.Ok, title, input.OtherGroveProcesses.Count == 0
                ? "없음"
                : $"{input.OtherGroveProcesses.Count}개, 모두 이 버전과 같음");
            yield break;
        }

        foreach (var p in others)
        {
            var role = p.IsDaemon ? "데몬" : "프로세스";
            yield return new(DoctorLevel.Warn, title,
                $"다른 버전의 {role} pid {p.Pid}: {p.ExePath ?? "(경로 확인 불가)"} ({p.Version ?? "버전 확인 불가"})",
                p.IsDaemon
                    ? "grove --daemon stop 으로 멈춘 뒤 다시 실행하세요. 옛 데몬은 state.json을 자기 형식으로 덮어씁니다."
                    : "종료한 뒤 다시 실행하세요. 옛 빌드는 state.json을 자기 형식으로 덮어씁니다.");
        }
    }

    private static DoctorFinding CheckHooks(GroveDoctorInput input)
    {
        const string title = "에이전트 훅";
        if (!input.HookScriptExists || !input.AnyAgentHookInstalled)
        {
            return new(DoctorLevel.Warn, title, "설치되지 않음 (resume·실행 상태 표시가 동작하지 않음)", "grove install");
        }

        return input.HookScriptCurrent
            ? new(DoctorLevel.Ok, title, "설치됨, 이 버전과 같음")
            : new(DoctorLevel.Warn, title, "훅 스크립트가 이 버전과 다름", "grove install (Grove 앱을 실행해도 갱신됨)");
    }

    private static DoctorFinding CheckPath(GroveDoctorInput input)
    {
        const string title = "PATH의 grove";
        var onPath = input.GroveExecutablesOnPath;
        if (onPath.Count == 0)
        {
            return new(DoctorLevel.Warn, title, "PATH에 grove.exe가 없음", "설치 때 'PATH 등록'을 선택하거나 직접 추가하세요.");
        }

        if (!SamePath(onPath[0], input.SelfExePath))
        {
            return new(DoctorLevel.Warn, title,
                $"터미널에서 grove를 치면 이 실행 파일이 아니라 {onPath[0]} 가 실행됩니다.",
                onPath.Count > 1 ? $"PATH에 {onPath.Count}개가 있습니다: {string.Join(", ", onPath)}" : null);
        }

        return onPath.Count > 1
            ? new(DoctorLevel.Warn, title, $"PATH에 {onPath.Count}개가 있음 (첫 번째를 씀): {string.Join(", ", onPath)}")
            : new(DoctorLevel.Ok, title, onPath[0]);
    }

    public static IReadOnlyList<string> FindOnPath(string fileName, string? pathEnv)
    {
        var found = new List<string>();
        foreach (var dir in (pathEnv ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir.Trim().Trim('"'), fileName);
            if (File.Exists(candidate) && !found.Any(f => SamePath(f, candidate)))
            {
                found.Add(Path.GetFullPath(candidate));
            }
        }

        return found;
    }

    private static IReadOnlyList<GroveProcessInfo> FindOtherGroveProcesses(int? daemonPid)
    {
        var self = Environment.ProcessId;
        var result = new List<GroveProcessInfo>();
        foreach (var p in Process.GetProcessesByName("grove"))
        {
            using (p)
            {
                if (p.Id == self)
                {
                    continue;
                }

                string? exe = null;
                try
                {
                    exe = p.MainModule?.FileName;
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    // Another user's or an elevated process: path is not visible, the pid still is.
                }

                result.Add(new GroveProcessInfo(p.Id, exe, exe is null ? null : FileVersion(exe), p.Id == daemonPid));
            }
        }

        return result;
    }

    private static string CurrentVersion() =>
        Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? FileVersion(Environment.ProcessPath ?? string.Empty)
        ?? "unknown";

    // The apphost (.exe) carries the managed assembly's version resource; fall back to the .dll beside it.
    private static string? FileVersion(string exePath)
    {
        foreach (var candidate in new[] { exePath, Path.ChangeExtension(exePath, ".dll") })
        {
            if (File.Exists(candidate) && FileVersionInfo.GetVersionInfo(candidate).ProductVersion is { Length: > 0 } v)
            {
                return v;
            }
        }

        return null;
    }

    private static bool HasProperty(JsonElement obj, string name) =>
        obj.EnumerateObject().Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
}
