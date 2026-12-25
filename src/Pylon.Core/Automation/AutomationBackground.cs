using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using Pylon.Core.Services;

namespace Pylon.Core.Automation;

/// <summary>What to do with a scheduled time that passed while the PC was off, asleep, or the core was down.</summary>
public enum AutomationMissedPolicy
{
    /// <summary>Run once after wake/boot, then continue from that run. Matches the original catch-up behaviour.</summary>
    CatchUp,
    /// <summary>Skip the missed occurrence and wait for the next scheduled time.</summary>
    Skip
}

/// <summary>User-facing background-core settings. Auto-start is off until the user turns it on.</summary>
public sealed record BackgroundCoreSettings(
    bool AutoStartOnLogin = false,
    int DailyRunCap = BackgroundCoreSettings.DefaultDailyRunCap,
    int DailyTokenCap = BackgroundCoreSettings.DefaultDailyTokenCap)
{
    public const int DefaultDailyRunCap = 24;
    public const int DefaultDailyTokenCap = 200_000;
}

/// <summary>One automation waiting for the user to switch it on or leave it off.</summary>
public sealed record AutomationApprovalRequest(
    string Key,
    string BotFolder,
    string BotName,
    string AutomationName,
    string Hash,
    string Message,
    DateTimeOffset QueuedAt);

/// <summary>A run the background core currently owns.</summary>
public sealed record AutomationActiveRun(
    string Key,
    string RunId,
    string BotFolder,
    string AutomationName,
    DateTimeOffset StartedAt,
    DateTimeOffset? DueAt);

/// <summary>Snapshot the GUI, TUI, and CLI read instead of running their own scheduler.</summary>
public sealed record AutomationRuntimeSnapshot(
    int OwnerPid,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<AutomationActiveRun> Running,
    IReadOnlyList<AutomationApprovalRequest> PendingApprovals,
    int DailyRunsUsed,
    int DailyTokensUsed,
    int DailyRunCap,
    int DailyTokenCap)
{
    public int RunningCount => Running.Count;
    public int PendingApprovalCount => PendingApprovals.Count;
}

/// <summary>Minimal TUI/header badges derived from the background core snapshot.</summary>
public static class AutomationAmbientStatus
{
    public static IReadOnlyList<(string Text, string Kind)> Badges(AutomationRuntimeSnapshot? snapshot)
    {
        if (snapshot is null)
        {
            return [];
        }

        var badges = new List<(string Text, string Kind)>(2);
        if (snapshot.RunningCount > 0)
        {
            badges.Add(("AUTO", "auto"));
        }

        if (snapshot.PendingApprovalCount > 0)
        {
            badges.Add(($"승인 {snapshot.PendingApprovalCount}", "approval"));
        }

        return badges;
    }
}

/// <summary>Reads and writes ~/.pylon/background.json.</summary>
public sealed class BackgroundCoreSettingsStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly object _sync = new();

    public string FilePath { get; }

    public BackgroundCoreSettingsStore(string? filePath = null)
    {
        FilePath = filePath ?? Path.Combine(PylonPaths.UserRootDirectory, "background.json");
    }

    public BackgroundCoreSettings Load()
    {
        lock (_sync)
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    var loaded = JsonSerializer.Deserialize<BackgroundCoreSettings>(File.ReadAllText(FilePath), Json);
                    if (loaded is not null)
                    {
                        return Normalize(loaded);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Unreadable settings fall back to the safe defaults: auto-start off, finite caps.
            }

            return new BackgroundCoreSettings();
        }
    }

    public BackgroundCoreSettings Save(BackgroundCoreSettings settings)
    {
        var normalized = Normalize(settings);
        lock (_sync)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(FilePath))!);
            AtomicFileWriter.WriteAllText(FilePath, JsonSerializer.Serialize(normalized, Json));
        }

        return normalized;
    }

    public static BackgroundCoreSettings Normalize(BackgroundCoreSettings settings) =>
        settings with
        {
            DailyRunCap = settings.DailyRunCap > 0 ? settings.DailyRunCap : BackgroundCoreSettings.DefaultDailyRunCap,
            DailyTokenCap = settings.DailyTokenCap > 0 ? settings.DailyTokenCap : BackgroundCoreSettings.DefaultDailyTokenCap
        };
}

/// <summary>Pending enable/disable questions, kept outside bot folders so an agent cannot approve itself.</summary>
public sealed class AutomationApprovalQueue
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly object _sync = new();

    public string FilePath { get; }

    public AutomationApprovalQueue(string? filePath = null)
    {
        FilePath = filePath ?? Path.Combine(PylonPaths.UserRootDirectory, "automation-approvals.json");
    }

    public IReadOnlyList<AutomationApprovalRequest> List()
    {
        lock (_sync)
        {
            return Load().ToList();
        }
    }

    public void Enqueue(AutomationApprovalRequest request)
    {
        lock (_sync)
        {
            var items = Load();
            items.RemoveAll(item => string.Equals(item.Key, request.Key, StringComparison.Ordinal));
            items.Add(request);
            Save(items);
        }
    }

    public AutomationApprovalRequest? Take(string key)
    {
        lock (_sync)
        {
            var items = Load();
            var index = items.FindIndex(item => string.Equals(item.Key, key, StringComparison.Ordinal));
            if (index < 0)
            {
                return null;
            }

            var taken = items[index];
            items.RemoveAt(index);
            Save(items);
            return taken;
        }
    }

    public void Remove(string key)
    {
        lock (_sync)
        {
            var items = Load();
            if (items.RemoveAll(item => string.Equals(item.Key, key, StringComparison.Ordinal)) > 0)
            {
                Save(items);
            }
        }
    }

    private List<AutomationApprovalRequest> Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                return JsonSerializer.Deserialize<List<AutomationApprovalRequest>>(File.ReadAllText(FilePath), Json) ?? [];
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // A broken queue is treated as empty; the next tick re-queues anything still unapproved.
        }

        return [];
    }

    private void Save(List<AutomationApprovalRequest> items)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(FilePath))!);
        AtomicFileWriter.WriteAllText(FilePath, JsonSerializer.Serialize(items, Json));
    }
}

/// <summary>Live scheduler state written by the background core and read by GUI, TUI, and CLI.</summary>
public sealed class AutomationRuntimeStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly object _sync = new();

    public string FilePath { get; }

    public AutomationRuntimeStore(string? filePath = null)
    {
        FilePath = filePath ?? Path.Combine(PylonPaths.UserRootDirectory, "automation-runtime.json");
    }

    public AutomationRuntimeSnapshot Read()
    {
        lock (_sync)
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    var loaded = JsonSerializer.Deserialize<AutomationRuntimeSnapshot>(File.ReadAllText(FilePath), Json);
                    if (loaded is not null)
                    {
                        return loaded with
                        {
                            Running = loaded.Running ?? [],
                            PendingApprovals = loaded.PendingApprovals ?? []
                        };
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Readers treat a missing or torn snapshot as "nothing running".
            }

            return new AutomationRuntimeSnapshot(0, DateTimeOffset.MinValue, [], [], 0, 0,
                BackgroundCoreSettings.DefaultDailyRunCap, BackgroundCoreSettings.DefaultDailyTokenCap);
        }
    }

    public void Write(AutomationRuntimeSnapshot snapshot)
    {
        lock (_sync)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(FilePath))!);
            AtomicFileWriter.WriteAllText(FilePath, JsonSerializer.Serialize(snapshot, Json));
        }
    }
}

/// <summary>Daily run and token counters so background agents cannot spend without a bound.</summary>
public sealed class AutomationUsageLedger
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly object _sync = new();
    private readonly Func<DateTimeOffset> _now;

    public string FilePath { get; }

    public AutomationUsageLedger(string? filePath = null, Func<DateTimeOffset>? now = null)
    {
        FilePath = filePath ?? Path.Combine(PylonPaths.UserRootDirectory, "automation-usage.json");
        _now = now ?? (() => DateTimeOffset.Now);
    }

    public (int Runs, int Tokens) Today()
    {
        lock (_sync)
        {
            var day = Load();
            return (day.Runs, day.Tokens);
        }
    }

    public bool WouldExceed(BackgroundCoreSettings settings, int extraRuns, int extraTokens)
    {
        var (runs, tokens) = Today();
        return runs + extraRuns > settings.DailyRunCap || tokens + extraTokens > settings.DailyTokenCap;
    }

    public void Record(int runs, int tokens)
    {
        lock (_sync)
        {
            var day = Load();
            day = day with { Runs = day.Runs + Math.Max(0, runs), Tokens = day.Tokens + Math.Max(0, tokens) };
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(FilePath))!);
            AtomicFileWriter.WriteAllText(FilePath, JsonSerializer.Serialize(day, Json));
        }
    }

    public static int EstimateTokens(string? prompt, string? output) =>
        Math.Max(1, ((prompt?.Length ?? 0) + (output?.Length ?? 0) + 3) / 4);

    private UsageDay Load()
    {
        var today = DateOnly.FromDateTime(_now().ToLocalTime().Date);
        try
        {
            if (File.Exists(FilePath))
            {
                var loaded = JsonSerializer.Deserialize<UsageDay>(File.ReadAllText(FilePath), Json);
                if (loaded is not null && loaded.Date == today)
                {
                    return loaded;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Start a fresh day rather than blocking every automation on a corrupt ledger.
        }

        return new UsageDay(today, 0, 0);
    }

    private sealed record UsageDay(DateOnly Date, int Runs, int Tokens);
}

/// <summary>Per-automation run lock so a restart, wake, or overlapping tick cannot start the same run twice.</summary>
public sealed class AutomationRunLock
{
    private readonly string _folder;

    public AutomationRunLock(string? folder = null)
    {
        _folder = folder ?? Path.Combine(PylonPaths.UserRootDirectory, "automation-locks");
    }

    public string Folder => _folder;

    public bool TryAcquire(string key, string runId, DateTimeOffset startedAt)
    {
        Directory.CreateDirectory(_folder);
        var path = PathFor(key);
        try
        {
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var payload = JsonSerializer.Serialize(new LockFile(runId, startedAt, Environment.ProcessId));
            var bytes = Encoding.UTF8.GetBytes(payload);
            stream.Write(bytes, 0, bytes.Length);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    public IReadOnlyList<(string Key, string RunId, DateTimeOffset StartedAt, int Pid)> List()
    {
        if (!Directory.Exists(_folder))
        {
            return [];
        }

        var result = new List<(string, string, DateTimeOffset, int)>();
        foreach (var file in Directory.EnumerateFiles(_folder, "*.lock"))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<LockFile>(File.ReadAllText(file));
                if (parsed is not null)
                {
                    result.Add((Path.GetFileNameWithoutExtension(file), parsed.RunId, parsed.StartedAt, parsed.Pid));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                result.Add((Path.GetFileNameWithoutExtension(file), string.Empty, DateTimeOffset.MinValue, 0));
            }
        }

        return result;
    }

    public void Release(string key)
    {
        try
        {
            var path = PathFor(key);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The next recover pass treats a leftover lock as an interrupted run.
        }
    }

    public bool IsHeld(string key) => File.Exists(PathFor(key));

    /// <summary>Lock file names are hashes: automation keys contain characters that are not valid in a file name.</summary>
    public string PathFor(string key)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
        return Path.Combine(_folder, hash + ".lock");
    }

    private sealed record LockFile(string RunId, DateTimeOffset StartedAt, int Pid);
}

/// <summary>Exclusive owner of scheduled ticks. GUI and TUI never take this lease.</summary>
public sealed class AutomationSchedulerLease : IDisposable
{
    private readonly string _lockPath;
    private FileStream? _stream;

    public AutomationSchedulerLease(string storeFilePath)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(storeFilePath)) ?? PylonPaths.UserRootDirectory;
        _lockPath = Path.Combine(directory, "automation-scheduler.lock");
    }

    public bool TryAcquire()
    {
        if (_stream is not null)
        {
            return true;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_lockPath)!);
            _stream = new FileStream(_lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch (IOException)
        {
            _stream = null;
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            _stream = null;
            return false;
        }
    }

    public void Dispose()
    {
        _stream?.Dispose();
        _stream = null;
    }
}

/// <summary>Windows login auto-start for the background core. Off unless the user opts in.</summary>
public static class WindowsLoginAutoStart
{
    public const string RunValueName = "PylonBackgroundCore";
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static bool IsEnabled()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(RunValueName) is string value && value.Length > 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    public static void SetEnabled(bool enabled, string? command = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true)
            ?? throw new InvalidOperationException("Windows 시작 프로그램 키를 열 수 없습니다.");
        if (!enabled)
        {
            key.DeleteValue(RunValueName, throwOnMissingValue: false);
            return;
        }

        var value = command ?? BuildDefaultCommand();
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException("백그라운드 코어 실행 파일을 찾지 못했습니다.");
        }

        key.SetValue(RunValueName, value);
    }

    public static string? BuildDefaultCommand()
    {
        var process = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(process) || !File.Exists(process))
        {
            return null;
        }

        var dir = Path.GetDirectoryName(process);
        var desktop = dir is null ? null : Path.Combine(dir, "Pylon.exe");
        if (desktop is not null && File.Exists(desktop))
        {
            return $"\"{desktop}\" --background";
        }

        var cli = dir is null ? null : Path.Combine(dir, "pylon.exe");
        if (cli is not null && File.Exists(cli))
        {
            return $"\"{cli}\" --daemon --keep-alive";
        }

        var name = Path.GetFileName(process);
        if (string.Equals(name, "Pylon.exe", StringComparison.OrdinalIgnoreCase))
        {
            return $"\"{process}\" --background";
        }

        return $"\"{process}\" --daemon --keep-alive";
    }
}

/// <summary>Runs an optional deterministic check in the bot folder before waking an agent.</summary>
public static class AutomationCheckRunner
{
    public static string? ResolveCheckPath(string botFolder, string? checkPath)
    {
        if (string.IsNullOrWhiteSpace(checkPath))
        {
            return null;
        }

        var trimmed = checkPath.Trim().Replace('/', Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(trimmed) || trimmed.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Contains(".."))
        {
            return null;
        }

        var full = Path.GetFullPath(Path.Combine(botFolder, trimmed));
        var root = Path.GetFullPath(botFolder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    public static async Task<(bool WakeAgent, string Detail)> RunAsync(
        string botFolder,
        string checkPath,
        CancellationToken cancellationToken,
        TimeSpan? timeout = null)
    {
        if (ResolveCheckPath(botFolder, checkPath) is not { } full || !File.Exists(full))
        {
            return (false, $"체크 스크립트를 찾을 수 없습니다: {checkPath}");
        }

        var startInfo = new System.Diagnostics.ProcessStartInfo
        {
            FileName = "powershell.exe",
            WorkingDirectory = botFolder,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-ExecutionPolicy");
        startInfo.ArgumentList.Add("Bypass");
        startInfo.ArgumentList.Add("-File");
        startInfo.ArgumentList.Add(full);

        try
        {
            using var process = System.Diagnostics.Process.Start(startInfo);
            if (process is null)
            {
                return (false, "체크 스크립트를 시작하지 못했습니다.");
            }

            var effectiveTimeout = timeout is { } t && t > TimeSpan.Zero ? t : DefaultTimeout;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(effectiveTimeout);

            var stdout = process.StandardOutput.ReadToEndAsync(limit.Token);
            var stderr = process.StandardError.ReadToEndAsync(limit.Token);
            try
            {
                await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
                try { await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
                if (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }

                return (false, "체크 스크립트가 시간 초과로 중단되었습니다.");
            }

            var output = ((await stdout.ConfigureAwait(false)) + "\n" + (await stderr.ConfigureAwait(false))).Trim();
            return process.ExitCode == 0
                ? (true, output.Length > 0 ? output : "체크 통과")
                : (false, output.Length > 0 ? output : $"체크가 에이전트를 깨우지 않았습니다 (종료 코드 {process.ExitCode}).");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, $"체크 스크립트 실행 실패: {ex.Message}");
        }
    }
}

/// <summary>Sidecar paths that live next to automations.json so isolated tests stay isolated.</summary>
public static class AutomationSidecarPaths
{
    public static string DirectoryOf(string storeFile) =>
        Path.GetDirectoryName(Path.GetFullPath(storeFile)) ?? PylonPaths.UserRootDirectory;

    public static string Runtime(string storeFile) => Path.Combine(DirectoryOf(storeFile), "automation-runtime.json");
    public static string Approvals(string storeFile) => Path.Combine(DirectoryOf(storeFile), "automation-approvals.json");
    public static string Usage(string storeFile) => Path.Combine(DirectoryOf(storeFile), "automation-usage.json");
    public static string Locks(string storeFile) => Path.Combine(DirectoryOf(storeFile), "automation-locks");
    public static string Settings(string storeFile) => Path.Combine(DirectoryOf(storeFile), "background.json");
    public static string AutomationsFolder(string storeFile) => Path.Combine(DirectoryOf(storeFile), AutomationFiles.FolderName);
    public static string DailyMemoryCleanup(string storeFile) => Path.Combine(DirectoryOf(storeFile), "daily-memory-cleanup.json");
}

/// <summary>Formats a missed-policy header value.</summary>
public static class AutomationMissedPolicyText
{
    public static bool TryParse(string? text, out AutomationMissedPolicy policy, out string error)
    {
        policy = AutomationMissedPolicy.CatchUp;
        error = string.Empty;
        var value = (text ?? string.Empty).Trim().ToLowerInvariant();
        switch (value)
        {
            case "":
            case "catch-up":
            case "catchup":
            case "catch_up":
                policy = AutomationMissedPolicy.CatchUp;
                return true;
            case "skip":
                policy = AutomationMissedPolicy.Skip;
                return true;
            default:
                error = "missed는 skip 또는 catch-up 입니다.";
                return false;
        }
    }

    public static string ToText(AutomationMissedPolicy policy) =>
        policy == AutomationMissedPolicy.Skip ? "skip" : "catch-up";

    public static string Describe(AutomationMissedPolicy policy) =>
        policy == AutomationMissedPolicy.Skip ? "놓친 일정은 건너뛰기" : "놓친 일정은 한 번 따라잡기";
}
