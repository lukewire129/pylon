using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;
using Velopack;
using Velopack.Locators;
using Velopack.Logging;
using Velopack.Sources;

namespace Pylon.Core.Services;

public static class PylonUpdateChannels
{
    public const string App = "win-app";
    public const string Cli = "win-cli";
    public const string AppPackId = "Pylon";
    public const string CliPackId = "PylonCli";
}

public sealed record PylonUpdateCheckResult(
    bool IsSupported,
    bool IsUpdateAvailable,
    string CurrentVersion,
    string? TargetVersion,
    string? ErrorMessage = null,
    UpdateInfo? UpdateInfo = null);

public interface IPylonUpdateService
{
    string Channel { get; }
    string? RepoUrl { get; }
    bool IsInstalled { get; }
    string CurrentVersion { get; }

    Task<PylonUpdateCheckResult> CheckForUpdatesAsync(bool? includePrerelease = null, CancellationToken cancellationToken = default);
    Task DownloadUpdatesAsync(PylonUpdateCheckResult checkResult, Action<int>? progress = null, CancellationToken cancellationToken = default);
    Task PrepareForApplyAsync(string targetVersion, CancellationToken cancellationToken = default);
    void ApplyUpdatesAndRestart(PylonUpdateCheckResult checkResult, string[]? restartArgs = null);
    void ApplyUpdatesAndExit(PylonUpdateCheckResult checkResult);
}

public static class PylonUpdateConfig
{
    public const string RepoUrlEnvVar = "PYLON_UPDATE_REPO";
    public const string TokenEnvVar = "PYLON_UPDATE_TOKEN";
    public const string PrereleaseEnvVar = "PYLON_UPDATE_PRERELEASE";

    public static string? ResolveRepoUrl(Assembly? entryAssembly = null)
    {
        var env = Environment.GetEnvironmentVariable(RepoUrlEnvVar);
        if (!string.IsNullOrWhiteSpace(env))
        {
            return env.Trim().TrimEnd('/');
        }

        foreach (var asm in new[] { entryAssembly, Assembly.GetEntryAssembly(), typeof(PylonUpdateConfig).Assembly })
        {
            var meta = asm?.GetCustomAttributes<AssemblyMetadataAttribute>()
                .FirstOrDefault(a => string.Equals(a.Key, "PylonUpdateRepoUrl", StringComparison.OrdinalIgnoreCase))
                ?.Value;
            if (!string.IsNullOrWhiteSpace(meta))
            {
                return meta.Trim().TrimEnd('/');
            }
        }

        return null;
    }

    public static string? ResolveAccessToken()
    {
        var env = Environment.GetEnvironmentVariable(TokenEnvVar);
        return string.IsNullOrWhiteSpace(env) ? null : env.Trim();
    }

    public static bool ResolvePrerelease(string currentVersion, bool? explicitOverride = null)
    {
        if (explicitOverride.HasValue)
        {
            return explicitOverride.Value;
        }

        var env = Environment.GetEnvironmentVariable(PrereleaseEnvVar);
        if (!string.IsNullOrWhiteSpace(env))
        {
            return env.Trim() is "1" or "true" or "TRUE" or "yes" or "YES";
        }

        return currentVersion.Contains('-', StringComparison.Ordinal);
    }

    public static string GetAssemblyVersionString(Assembly? assembly = null)
    {
        var asm = assembly ?? Assembly.GetEntryAssembly() ?? typeof(PylonUpdateConfig).Assembly;
        var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var plusIdx = info.IndexOf('+');
            return plusIdx > 0 ? info[..plusIdx] : info;
        }

        return asm.GetName().Version?.ToString(3) ?? "0.0.0-dev";
    }

    public static string? FindInstalledAppExecutable()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            return null;
        }

        var velopackApp = Path.Combine(localAppData, PylonUpdateChannels.AppPackId, "current", "Pylon.exe");
        return File.Exists(velopackApp) ? velopackApp : null;
    }

    public static string? FindInstalledCliExecutable()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            return null;
        }

        var velopackCli = Path.Combine(localAppData, PylonUpdateChannels.CliPackId, "current", "pylon.exe");
        return File.Exists(velopackCli) ? velopackCli : null;
    }
}

public sealed class PylonUpdateService : IPylonUpdateService
{
    private readonly string? _repoUrlOverride;
    private readonly string? _accessTokenOverride;
    private readonly string? _targetExecutablePathOverride;
    private UpdateManager? _cachedManager;
    private SiblingProcessImpl? _siblingProcess;

    public string Channel { get; }
    public string? RepoUrl => _repoUrlOverride ?? PylonUpdateConfig.ResolveRepoUrl();

    public PylonUpdateService(
        string channel,
        string? repoUrlOverride = null,
        string? accessTokenOverride = null,
        string? targetExecutablePathOverride = null)
    {
        Channel = channel;
        _repoUrlOverride = string.IsNullOrWhiteSpace(repoUrlOverride) ? null : repoUrlOverride.Trim().TrimEnd('/');
        _accessTokenOverride = string.IsNullOrWhiteSpace(accessTokenOverride) ? null : accessTokenOverride.Trim();
        _targetExecutablePathOverride = string.IsNullOrWhiteSpace(targetExecutablePathOverride) ? null : targetExecutablePathOverride.Trim();
    }

    /// <summary>
    /// Creates an updater targeting a sibling Velopack installation (e.g. Desktop updating installed CLI,
    /// or CLI updating installed Desktop) directly via its own Velopack locator. Returns null when the
    /// sibling executable is not installed on this machine.
    /// </summary>
    public static PylonUpdateService? TryCreateSibling(
        string siblingChannel,
        string? repoUrlOverride = null,
        string? accessTokenOverride = null)
    {
        var exe = string.Equals(siblingChannel, PylonUpdateChannels.App, StringComparison.OrdinalIgnoreCase)
            ? PylonUpdateConfig.FindInstalledAppExecutable()
            : string.Equals(siblingChannel, PylonUpdateChannels.Cli, StringComparison.OrdinalIgnoreCase)
                ? PylonUpdateConfig.FindInstalledCliExecutable()
                : null;

        if (string.IsNullOrWhiteSpace(exe))
        {
            return null;
        }

        return new PylonUpdateService(siblingChannel, repoUrlOverride, accessTokenOverride, targetExecutablePathOverride: exe);
    }

    public bool IsInstalled
    {
        get
        {
            var mgr = TryCreateManager(includePrerelease: false);
            return mgr?.IsInstalled ?? false;
        }
    }

    public string CurrentVersion
    {
        get
        {
            var mgr = TryCreateManager(includePrerelease: false);
            if (mgr?.CurrentVersion is { } v)
            {
                return v.ToNormalizedString();
            }

            return PylonUpdateConfig.GetAssemblyVersionString();
        }
    }

    public async Task<PylonUpdateCheckResult> CheckForUpdatesAsync(bool? includePrerelease = null, CancellationToken cancellationToken = default)
    {
        var current = CurrentVersion;
        var repoUrl = RepoUrl;
        if (string.IsNullOrWhiteSpace(repoUrl))
        {
            return new PylonUpdateCheckResult(
                IsSupported: false,
                IsUpdateAvailable: false,
                CurrentVersion: current,
                TargetVersion: null,
                ErrorMessage: "업데이트 서버(GitHub 레포지토리 URL)가 설정되지 않았습니다.");
        }

        var prerelease = PylonUpdateConfig.ResolvePrerelease(current, includePrerelease);
        var mgr = TryCreateManager(prerelease, forceRecreate: true);
        if (mgr is null)
        {
            return new PylonUpdateCheckResult(false, false, current, null, "UpdateManager를 초기화하지 못했습니다.");
        }

        if (!mgr.IsInstalled)
        {
            return new PylonUpdateCheckResult(
                IsSupported: false,
                IsUpdateAvailable: false,
                CurrentVersion: current,
                TargetVersion: null,
                ErrorMessage: "Velopack으로 설치된 빌드에서만 자동 업데이트를 사용할 수 있습니다.");
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var info = await mgr.CheckForUpdatesAsync().ConfigureAwait(false);
            if (info is null)
            {
                return new PylonUpdateCheckResult(
                    IsSupported: true,
                    IsUpdateAvailable: false,
                    CurrentVersion: mgr.CurrentVersion?.ToNormalizedString() ?? current,
                    TargetVersion: null);
            }

            return new PylonUpdateCheckResult(
                IsSupported: true,
                IsUpdateAvailable: true,
                CurrentVersion: mgr.CurrentVersion?.ToNormalizedString() ?? current,
                TargetVersion: info.TargetFullRelease.Version.ToNormalizedString(),
                UpdateInfo: info);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new PylonUpdateCheckResult(
                IsSupported: true,
                IsUpdateAvailable: false,
                CurrentVersion: current,
                TargetVersion: null,
                ErrorMessage: ex.Message);
        }
    }

    public async Task DownloadUpdatesAsync(
        PylonUpdateCheckResult checkResult,
        Action<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (checkResult.UpdateInfo is null)
        {
            throw new InvalidOperationException("다운로드할 업데이트 정보가 없습니다.");
        }

        var mgr = _cachedManager ?? TryCreateManager(includePrerelease: false)
            ?? throw new InvalidOperationException("UpdateManager가 초기화되지 않았습니다.");

        await mgr.DownloadUpdatesAsync(checkResult.UpdateInfo, progress, cancellationToken).ConfigureAwait(false);
    }

    public async Task PrepareForApplyAsync(string targetVersion, CancellationToken cancellationToken = default)
    {
        PylonStateBackupHelper.BackupStateJson(CurrentVersion, targetVersion);
        await StopDaemonAndWaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Stops the background terminal daemon and waits until its process actually exits so that
    /// Velopack can replace <c>pylon.exe</c> cleanly without manual <c>pylon --daemon stop</c>.
    /// </summary>
    public static async Task StopDaemonAndWaitAsync(CancellationToken cancellationToken = default)
    {
        int daemonPid = 0;
        try
        {
            var ping = await PylonTerminalDaemonClient.PingAsync(timeoutMs: 400, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (ping is null)
            {
                return;
            }

            daemonPid = ping.Pid;
            await PylonTerminalDaemonClient.StopDaemonAsync(timeoutMs: 1500, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            // Non-fatal: daemon may have already exited.
        }

        var deadline = Environment.TickCount64 + 3000;
        while (Environment.TickCount64 < deadline && !cancellationToken.IsCancellationRequested)
        {
            var pidAlive = daemonPid > 0 && IsPylonProcessAlive(daemonPid);
            if (!pidAlive)
            {
                var stillResponding = await PylonTerminalDaemonClient.PingAsync(timeoutMs: 200, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                if (stillResponding is null)
                {
                    return;
                }

                daemonPid = stillResponding.Pid;
            }

            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }

        if (daemonPid > 0 && daemonPid != Environment.ProcessId && IsPylonProcessAlive(daemonPid))
        {
            TryTerminatePylonProcess(daemonPid);
        }
    }

    /// <summary>
    /// Gracefully closes any running Desktop Pylon.exe process located at <paramref name="appExePath"/>
    /// so its Velopack folder can be replaced. Returns true if at least one desktop window was running
    /// (so the caller can restart it after the update finishes).
    /// </summary>
    public static async Task<bool> StopRunningDesktopAppAsync(string appExePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(appExePath))
        {
            return false;
        }

        var normalizedExe = Path.GetFullPath(appExePath);
        var targets = new List<Process>();
        try
        {
            foreach (var proc in Process.GetProcessesByName("Pylon"))
            {
                if (proc.Id == Environment.ProcessId)
                {
                    proc.Dispose();
                    continue;
                }

                var matches = false;
                try
                {
                    var path = proc.MainModule?.FileName;
                    matches = !string.IsNullOrWhiteSpace(path) &&
                              string.Equals(Path.GetFullPath(path), normalizedExe, StringComparison.OrdinalIgnoreCase);
                }
                catch
                {
                    matches = proc.MainWindowHandle != IntPtr.Zero;
                }

                if (matches)
                {
                    targets.Add(proc);
                }
                else
                {
                    proc.Dispose();
                }
            }
        }
        catch
        {
            // Best-effort process enumeration.
        }

        if (targets.Count == 0)
        {
            return false;
        }

        try
        {
            foreach (var proc in targets)
            {
                try
                {
                    proc.CloseMainWindow();
                }
                catch
                {
                    // Ignore if already exiting.
                }
            }

            var deadline = Environment.TickCount64 + 4000;
            while (Environment.TickCount64 < deadline && !cancellationToken.IsCancellationRequested)
            {
                if (targets.All(HasProcessExitedSafe))
                {
                    return true;
                }

                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }

            foreach (var proc in targets)
            {
                if (!HasProcessExitedSafe(proc))
                {
                    try
                    {
                        proc.Kill(entireProcessTree: false);
                        proc.WaitForExit(1500);
                    }
                    catch
                    {
                        // Ignore race on exit.
                    }
                }
            }

            return true;
        }
        finally
        {
            foreach (var proc in targets)
            {
                proc.Dispose();
            }
        }
    }

    /// <summary>
    /// Applies a downloaded update to a sibling Velopack installation (created via <see cref="TryCreateSibling"/>)
    /// immediately and waits for its <c>Update.exe</c> process to complete.
    /// </summary>
    public async Task ApplySiblingUpdatesAsync(
        PylonUpdateCheckResult checkResult,
        bool restart,
        CancellationToken cancellationToken = default)
    {
        if (checkResult.UpdateInfo is null)
        {
            throw new InvalidOperationException("적용할 업데이트 정보가 없습니다.");
        }

        if (_siblingProcess is null)
        {
            throw new InvalidOperationException("형제 앱 업데이터에서만 ApplySiblingUpdatesAsync를 호출할 수 있습니다.");
        }

        var mgr = _cachedManager ?? TryCreateManager(includePrerelease: false)
            ?? throw new InvalidOperationException("UpdateManager가 초기화되지 않았습니다.");

        _siblingProcess.ResetCapturedLaunch();
        mgr.WaitExitThenApplyUpdates(checkResult.UpdateInfo.TargetFullRelease, silent: true, restart: restart);

        var launch = _siblingProcess.CapturedLaunch
            ?? throw new InvalidOperationException("Velopack Update.exe 실행 명령을 생성하지 못했습니다.");

        var effectiveArgs = StripWaitPidArgs(launch.Args);
        var psi = new ProcessStartInfo
        {
            FileName = launch.ExePath,
            WorkingDirectory = string.IsNullOrWhiteSpace(launch.WorkDir)
                ? Path.GetDirectoryName(launch.ExePath) ?? Environment.CurrentDirectory
                : launch.WorkDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        foreach (var arg in effectiveArgs)
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Velopack Update.exe 프로세스를 시작하지 못했습니다.");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(60));
        await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);

        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"Update.exe 종료 코드 {proc.ExitCode}");
        }
    }

    /// <summary>
    /// Removes <c>--waitPid &lt;pid&gt;</c> from Velopack's <c>Update.exe</c> arguments so a sibling
    /// update applies immediately instead of waiting on the calling process.
    /// </summary>
    public static IReadOnlyList<string> StripWaitPidArgs(IEnumerable<string> args)
    {
        var result = new List<string>();
        using var enumerator = args.GetEnumerator();
        while (enumerator.MoveNext())
        {
            var current = enumerator.Current;
            if (string.Equals(current, "--waitPid", StringComparison.OrdinalIgnoreCase))
            {
                _ = enumerator.MoveNext(); // skip pid value
                continue;
            }

            if (current.StartsWith("--waitPid=", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            result.Add(current);
        }

        return result;
    }

    private static bool IsPylonProcessAlive(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited &&
                   string.Equals(proc.ProcessName, "pylon", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static void TryTerminatePylonProcess(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            if (!proc.HasExited && string.Equals(proc.ProcessName, "pylon", StringComparison.OrdinalIgnoreCase))
            {
                proc.Kill(entireProcessTree: false);
                proc.WaitForExit(1000);
            }
        }
        catch
        {
            // Ignore exit races.
        }
    }

    private static bool HasProcessExitedSafe(Process proc)
    {
        try
        {
            return proc.HasExited;
        }
        catch
        {
            return true;
        }
    }

    public void ApplyUpdatesAndRestart(PylonUpdateCheckResult checkResult, string[]? restartArgs = null)
    {
        if (checkResult.UpdateInfo is null)
        {
            throw new InvalidOperationException("적용할 업데이트 정보가 없습니다.");
        }

        var mgr = _cachedManager ?? TryCreateManager(includePrerelease: false)
            ?? throw new InvalidOperationException("UpdateManager가 초기화되지 않았습니다.");

        mgr.ApplyUpdatesAndRestart(checkResult.UpdateInfo, restartArgs ?? Array.Empty<string>());
    }

    public void ApplyUpdatesAndExit(PylonUpdateCheckResult checkResult)
    {
        if (checkResult.UpdateInfo is null)
        {
            throw new InvalidOperationException("적용할 업데이트 정보가 없습니다.");
        }

        var mgr = _cachedManager ?? TryCreateManager(includePrerelease: false)
            ?? throw new InvalidOperationException("UpdateManager가 초기화되지 않았습니다.");

        mgr.ApplyUpdatesAndExit(checkResult.UpdateInfo);
    }

    private UpdateManager? TryCreateManager(bool includePrerelease, bool forceRecreate = false)
    {
        if (!forceRecreate && _cachedManager is not null)
        {
            return _cachedManager;
        }

        var repoUrl = RepoUrl;
        if (string.IsNullOrWhiteSpace(repoUrl))
        {
            return null;
        }

        try
        {
            var token = _accessTokenOverride ?? PylonUpdateConfig.ResolveAccessToken();
            var source = new GithubSource(repoUrl, token, includePrerelease);
            var options = new UpdateOptions { ExplicitChannel = Channel };

            if (!string.IsNullOrWhiteSpace(_targetExecutablePathOverride) && OperatingSystem.IsWindows())
            {
                _siblingProcess = new SiblingProcessImpl(_targetExecutablePathOverride);
                var locator = CreateWindowsSiblingLocator(_siblingProcess);
                _cachedManager = new UpdateManager(source, options, locator);
                return _cachedManager;
            }

            _siblingProcess = null;
            _cachedManager = new UpdateManager(source, options);
            return _cachedManager;
        }
        catch
        {
            return null;
        }
    }

    [SupportedOSPlatform("windows")]
    private static IVelopackLocator CreateWindowsSiblingLocator(IProcessImpl processImpl) =>
        new WindowsVelopackLocator(processImpl, NullVelopackLogger.Instance);

    private sealed record CapturedProcessLaunch(string ExePath, IReadOnlyList<string> Args, string WorkDir);

    private sealed class SiblingProcessImpl(string targetExecutablePath) : IProcessImpl
    {
        public CapturedProcessLaunch? CapturedLaunch { get; private set; }

        public void ResetCapturedLaunch() => CapturedLaunch = null;

        public string GetCurrentProcessPath() => targetExecutablePath;

        public uint GetCurrentProcessId() => (uint)Environment.ProcessId;

        public void StartProcess(string exePath, IEnumerable<string> args, string workDir, bool showWindow) =>
            CapturedLaunch = new CapturedProcessLaunch(exePath, args.ToList(), workDir);

        public void Exit(int code)
        {
            // Never terminate the caller process when driving a sibling installation.
        }
    }
}

public static class PylonStateBackupHelper
{
    private const int MaxBackupsToKeep = 5;

    public static string? BackupStateJson(string fromVersion, string toVersion, string? pylonHomeOverride = null)
    {
        try
        {
            var home = string.IsNullOrWhiteSpace(pylonHomeOverride)
                ? PylonPaths.UserRootDirectory
                : pylonHomeOverride;
            var source = Path.Combine(home, "state.json");
            if (!File.Exists(source))
            {
                return null;
            }

            var safeFrom = SanitizeVersionSegment(fromVersion);
            var safeTo = SanitizeVersionSegment(toVersion);
            var target = Path.Combine(home, $"state.json.bak-{safeFrom}-to-{safeTo}");
            File.Copy(source, target, overwrite: true);
            PruneOldBackups(home);
            return target;
        }
        catch
        {
            return null;
        }
    }

    private static void PruneOldBackups(string home)
    {
        var files = new DirectoryInfo(home)
            .GetFiles("state.json.bak-*-to-*")
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .ToList();

        for (var i = MaxBackupsToKeep; i < files.Count; i++)
        {
            try
            {
                files[i].Delete();
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    private static string SanitizeVersionSegment(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "unknown";
        }

        var chars = raw.Trim()
            .Select(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_')
            .ToArray();
        return new string(chars);
    }
}

public static class PylonPathEnvironmentHelper
{
    private const string EnvironmentSubKey = "Environment";

    public static bool AddDirectoryToUserPath(string directory)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(directory))
        {
            return false;
        }

        return ModifyUserPathWindows(directory, add: true);
    }

    public static bool RemoveDirectoryFromUserPath(string directory)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(directory))
        {
            return false;
        }

        return ModifyUserPathWindows(directory, add: false);
    }

    public static bool AddCurrentAppDirectoryToUserPath()
    {
        var dir = Path.GetDirectoryName(Environment.ProcessPath);
        return !string.IsNullOrWhiteSpace(dir) && AddDirectoryToUserPath(dir);
    }

    public static bool RemoveCurrentAppDirectoryFromUserPath()
    {
        var dir = Path.GetDirectoryName(Environment.ProcessPath);
        return !string.IsNullOrWhiteSpace(dir) && RemoveDirectoryFromUserPath(dir);
    }

    /// <summary>The installed CLI's folder (%LOCALAPPDATA%\PylonCli\current).</summary>
    public static string InstalledCliDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PylonCli", "current");

    /// <summary>
    /// Puts the installed CLI on the user PATH if it is not there. The install hook does this too, but it can fail:
    /// it runs pylon.exe right after the setup installed the .NET prerequisites, and when one was missing the hook
    /// died before reaching this code (0x80008096) and the CLI stayed off the PATH for good. Called on every start
    /// of an installed app or CLI, it repairs that; it only reads the registry when nothing is missing.
    /// Development builds (no Velopack sq.version next to them) leave the PATH alone.
    /// </summary>
    public static bool EnsureInstalledCliOnUserPath()
    {
        try
        {
            var selfDir = Path.GetDirectoryName(Environment.ProcessPath);
            if (string.IsNullOrWhiteSpace(selfDir) || !File.Exists(Path.Combine(selfDir, "sq.version")))
            {
                return false;
            }

            var cliDir = InstalledCliDirectory;
            return File.Exists(Path.Combine(cliDir, "pylon.exe")) && AddDirectoryToUserPath(cliDir);
        }
        catch
        {
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool ModifyUserPathWindows(string targetDir, bool add)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(EnvironmentSubKey, writable: true);
            if (key is null)
            {
                return false;
            }

            var current = key.GetValue("Path", string.Empty, RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? string.Empty;
            var updated = ComputeUpdatedPath(current, targetDir, add, out var changed);
            if (!changed)
            {
                return false;
            }

            key.SetValue("Path", updated, RegistryValueKind.ExpandString);
            BroadcastEnvironmentChange();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static string ComputeUpdatedPath(string currentPath, string targetDir, bool add, out bool changed)
    {
        var normalizedTarget = NormalizeDir(targetDir);
        var entries = currentPath
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        var existingIndex = entries.FindIndex(e => string.Equals(NormalizeDir(e), normalizedTarget, StringComparison.OrdinalIgnoreCase));

        if (add)
        {
            if (existingIndex >= 0)
            {
                changed = false;
                return currentPath;
            }

            entries.Add(targetDir.Trim().TrimEnd('\\'));
            changed = true;
            return string.Join(';', entries);
        }

        if (existingIndex < 0)
        {
            changed = false;
            return currentPath;
        }

        entries.RemoveAll(e => string.Equals(NormalizeDir(e), normalizedTarget, StringComparison.OrdinalIgnoreCase));
        changed = true;
        return string.Join(';', entries);
    }

    private static string NormalizeDir(string dir) =>
        dir.Trim().TrimEnd('\\', '/').ToLowerInvariant();

    [SupportedOSPlatform("windows")]
    private static void BroadcastEnvironmentChange()
    {
        const nint HWND_BROADCAST = 0xFFFF;
        const uint WM_SETTINGCHANGE = 0x001A;
        const uint SMTO_ABORTIFHUNG = 0x0002;
        _ = SendMessageTimeout(HWND_BROADCAST, WM_SETTINGCHANGE, 0, "Environment", SMTO_ABORTIFHUNG, 2000, out _);
    }

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern nint SendMessageTimeout(
        nint hWnd,
        uint msg,
        nuint wParam,
        string lParam,
        uint flags,
        uint timeout,
        out nuint lpdwResult);
}
