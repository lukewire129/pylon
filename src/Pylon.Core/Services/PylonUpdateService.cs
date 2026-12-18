using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;
using Velopack;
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
    private UpdateManager? _cachedManager;

    public string Channel { get; }
    public string? RepoUrl => _repoUrlOverride ?? PylonUpdateConfig.ResolveRepoUrl();

    public PylonUpdateService(string channel, string? repoUrlOverride = null, string? accessTokenOverride = null)
    {
        Channel = channel;
        _repoUrlOverride = string.IsNullOrWhiteSpace(repoUrlOverride) ? null : repoUrlOverride.Trim().TrimEnd('/');
        _accessTokenOverride = string.IsNullOrWhiteSpace(accessTokenOverride) ? null : accessTokenOverride.Trim();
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

        try
        {
            await PylonTerminalDaemonClient.StopDaemonAsync(timeoutMs: 1500, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            // Non-fatal: daemon may not be running.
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
            _cachedManager = new UpdateManager(source, options);
            return _cachedManager;
        }
        catch
        {
            return null;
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
