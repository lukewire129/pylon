using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Pylon.Core.Domain;

namespace Pylon.Core.Services;

public sealed record QuotaWindowSnapshot(
    double? UsedPercent,
    DateTimeOffset? ResetsAt,
    string? ResetLabelOverride = null)
{
    public bool HasValue => UsedPercent.HasValue;

    public double ClampedPercent => UsedPercent.HasValue
        ? Math.Clamp(UsedPercent.Value, 0.0, 100.0)
        : 0.0;

    public string Level => UsedPercent switch
    {
        null => "muted",
        >= 80.0 => "danger",
        >= 60.0 => "warning",
        _ => "normal"
    };

    public string PercentText => UsedPercent.HasValue
        ? $"{Math.Round(ClampedPercent):0}%"
        : "--";

    public string ResetCountdownText
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(ResetLabelOverride))
            {
                return ResetLabelOverride;
            }

            if (!ResetsAt.HasValue)
            {
                return string.Empty;
            }

            var remaining = ResetsAt.Value - DateTimeOffset.Now;
            if (remaining <= TimeSpan.Zero)
            {
                return "곧 리셋";
            }

            if (remaining.TotalDays >= 1)
            {
                return $"{(int)remaining.TotalDays}일 {remaining.Hours}시간 후 리셋";
            }

            if (remaining.TotalHours >= 1)
            {
                return $"{(int)remaining.TotalHours}시간 {remaining.Minutes}분 후 리셋";
            }

            return $"{Math.Max(1, remaining.Minutes)}분 후 리셋";
        }
    }
}

public sealed record QuotaGroupSnapshot(
    string GroupName,
    QuotaWindowSnapshot FiveHour,
    QuotaWindowSnapshot SevenDay)
{
    public bool HasGroupName => !string.IsNullOrWhiteSpace(GroupName);
    public double? MaxUsedPercent => (FiveHour.UsedPercent, SevenDay.UsedPercent) switch
    {
        (double a, double b) => Math.Max(a, b),
        (double a, null) => a,
        (null, double b) => b,
        _ => null
    };
}

public sealed record AgentQuotaSnapshot(
    AgentType AgentType,
    string DisplayName,
    string ShortName,
    bool IsCliInstalled,
    QuotaWindowSnapshot FiveHour,
    QuotaWindowSnapshot SevenDay,
    DateTimeOffset? UpdatedAt = null,
    string? PlanName = null,
    IReadOnlyList<QuotaGroupSnapshot>? Groups = null)
{
    public bool HasPlanName => !string.IsNullOrWhiteSpace(PlanName);
    public IReadOnlyList<QuotaGroupSnapshot> EffectiveGroups => Groups is { Count: > 0 }
        ? Groups
        : [new QuotaGroupSnapshot(string.Empty, FiveHour, SevenDay)];
    public double? HeadlinePercent => FiveHour.UsedPercent ?? SevenDay.UsedPercent;

    public string HeadlineLevel => HeadlinePercent switch
    {
        null => "muted",
        >= 80.0 => "danger",
        >= 60.0 => "warning",
        _ => "normal"
    };

    public string CompactChipText => HeadlinePercent.HasValue
        ? $"{ShortName} {Math.Round(Math.Clamp(HeadlinePercent.Value, 0, 100)):0}%"
        : $"{ShortName} --";

    public string CompactTooltip
    {
        get
        {
            var sb = new StringBuilder();
            sb.Append(DisplayName);
            if (HasPlanName)
            {
                sb.Append($" ({PlanName})");
            }
            sb.Append($" · 5시간 {FiveHour.PercentText}");
            if (!string.IsNullOrWhiteSpace(FiveHour.ResetCountdownText))
            {
                sb.Append($" ({FiveHour.ResetCountdownText})");
            }
            sb.Append($" · 7일 {SevenDay.PercentText}");
            if (!string.IsNullOrWhiteSpace(SevenDay.ResetCountdownText))
            {
                sb.Append($" ({SevenDay.ResetCountdownText})");
            }
            return sb.ToString();
        }
    }
}

public interface IAgentQuotaService
{
    event EventHandler? QuotasChanged;
    IReadOnlyList<AgentQuotaSnapshot> GetAllAgentQuotas();
    IReadOnlyList<AgentQuotaSnapshot> GetInstalledAgentQuotas();
    void SetEnabledAgents(IReadOnlyCollection<AgentType>? enabledAgents);
    Task RefreshClaudeAsync(CancellationToken cancellationToken = default);
    Task RefreshCodexAsync(CancellationToken cancellationToken = default);
    Task RefreshAgyAsync(CancellationToken cancellationToken = default);
    Task RefreshGrokAsync(CancellationToken cancellationToken = default);
    Task RefreshAllAsync(bool includeCliCommands, CancellationToken cancellationToken = default);
}

/// <summary>
/// Fetches live 5-hour / 7-day usage quotas on demand (manual refresh, zero background polling)
/// using Orca-style provider channels:
/// - Claude Code: GET https://api.anthropic.com/api/oauth/usage using local ~/.claude/.credentials.json token
/// - Codex CLI: JSON-RPC `account/rateLimits/read` via `codex app-server`
/// - Antigravity (agy): `agy -p /usage --output-format json`
/// - Grok Build (grok): `grok usage --json`
/// </summary>
public sealed partial class AgentQuotaService : IAgentQuotaService
{
    private const string ClaudeOAuthUsageUrl = "https://api.anthropic.com/api/oauth/usage";
    private const string ClaudeOAuthBetaHeader = "oauth-2025-04-20";
    private const int CliTimeoutMs = 12000;
    private static readonly AgentType[] SupportedOrder = [AgentType.Claude, AgentType.Codex, AgentType.Agy, AgentType.Grok];

    private static readonly HttpClient SharedHttpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(10)
    };

    private readonly object _sync = new();
    private readonly string _claudeCredentialsPath;
    private readonly Func<string, bool> _cliInstalledDetector;
    private readonly Func<string, CancellationToken, Task<string?>> _claudeUsageFetcher;
    private readonly Func<CancellationToken, Task<string?>> _codexRpcRunner;
    private readonly Func<CancellationToken, Task<string?>> _agyUsageRunner;
    private readonly Func<CancellationToken, Task<string?>> _grokUsageRunner;
    private readonly Dictionary<AgentType, AgentQuotaSnapshot> _snapshots = new();
    private HashSet<AgentType>? _enabledAgents;

    public event EventHandler? QuotasChanged;

    public AgentQuotaService(
        string? claudeCredentialsPathOverride = null,
        Func<string, bool>? cliInstalledDetector = null,
        Func<string, CancellationToken, Task<string?>>? claudeUsageFetcher = null,
        Func<CancellationToken, Task<string?>>? codexRpcRunner = null,
        Func<CancellationToken, Task<string?>>? agyUsageRunner = null,
        Func<CancellationToken, Task<string?>>? grokUsageRunner = null)
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _claudeCredentialsPath = string.IsNullOrWhiteSpace(claudeCredentialsPathOverride)
            ? Path.Combine(userProfile, ".claude", ".credentials.json")
            : Path.GetFullPath(claudeCredentialsPathOverride.Trim());
        _cliInstalledDetector = cliInstalledDetector ?? DefaultCliInstalledDetector;
        _claudeUsageFetcher = claudeUsageFetcher ?? FetchClaudeOAuthUsageAsync;
        _codexRpcRunner = codexRpcRunner ?? RunCodexAppServerRateLimitsAsync;
        _agyUsageRunner = agyUsageRunner ?? RunAgyUsageJsonCliAsync;
        _grokUsageRunner = grokUsageRunner ?? RunGrokUsageJsonCliAsync;

        InitializeDefaults();
    }

    private static bool DefaultCliInstalledDetector(string command)
    {
        if (PylonPluginInstallerService.IsExecutableOnPath(command))
        {
            return true;
        }

        if (string.Equals(command, "grok", StringComparison.OrdinalIgnoreCase))
        {
            return ResolveLocalGrokExecutablePath() is not null;
        }

        return false;
    }

    private static string? ResolveLocalGrokExecutablePath()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(userProfile))
        {
            return null;
        }

        var exePath = Path.Combine(userProfile, ".grok", "bin", "grok.exe");
        if (File.Exists(exePath))
        {
            return exePath;
        }

        var unixPath = Path.Combine(userProfile, ".grok", "bin", "grok");
        return File.Exists(unixPath) ? unixPath : null;
    }

    private void InitializeDefaults()
    {
        lock (_sync)
        {
            _snapshots[AgentType.Claude] = new AgentQuotaSnapshot(
                AgentType.Claude, "Claude Code", "Claude",
                _cliInstalledDetector("claude"),
                new QuotaWindowSnapshot(null, null),
                new QuotaWindowSnapshot(null, null));

            _snapshots[AgentType.Codex] = new AgentQuotaSnapshot(
                AgentType.Codex, "Codex", "Codex",
                _cliInstalledDetector("codex"),
                new QuotaWindowSnapshot(null, null),
                new QuotaWindowSnapshot(null, null));

            _snapshots[AgentType.Agy] = new AgentQuotaSnapshot(
                AgentType.Agy, "Antigravity", "Agy",
                _cliInstalledDetector("agy"),
                new QuotaWindowSnapshot(null, null),
                new QuotaWindowSnapshot(null, null));

            _snapshots[AgentType.Grok] = new AgentQuotaSnapshot(
                AgentType.Grok, "Grok Build", "Grok",
                _cliInstalledDetector("grok"),
                new QuotaWindowSnapshot(null, null),
                new QuotaWindowSnapshot(null, null));
        }
    }

    public void SetEnabledAgents(IReadOnlyCollection<AgentType>? enabledAgents)
    {
        lock (_sync)
        {
            _enabledAgents = enabledAgents is null
                ? null
                : new HashSet<AgentType>(enabledAgents);
        }
    }

    private bool IsAgentEnabled(AgentType agentType)
    {
        lock (_sync)
        {
            return _enabledAgents is null || _enabledAgents.Contains(agentType);
        }
    }

    public IReadOnlyList<AgentQuotaSnapshot> GetAllAgentQuotas()
    {
        lock (_sync)
        {
            var result = new List<AgentQuotaSnapshot>();
            foreach (var agent in SupportedOrder)
            {
                if (_snapshots.TryGetValue(agent, out var snap))
                {
                    result.Add(snap);
                }
            }

            return result;
        }
    }

    public IReadOnlyList<AgentQuotaSnapshot> GetInstalledAgentQuotas()
    {
        lock (_sync)
        {
            var result = new List<AgentQuotaSnapshot>();
            foreach (var agent in SupportedOrder)
            {
                if (_snapshots.TryGetValue(agent, out var snap) &&
                    snap.IsCliInstalled &&
                    (_enabledAgents is null || _enabledAgents.Contains(agent)))
                {
                    result.Add(snap);
                }
            }

            return result;
        }
    }

    public async Task RefreshAllAsync(bool includeCliCommands, CancellationToken cancellationToken = default)
    {
        if (!includeCliCommands)
        {
            return;
        }

        var tasks = new List<Task>();
        if (IsAgentEnabled(AgentType.Claude)) tasks.Add(RefreshClaudeAsync(cancellationToken));
        if (IsAgentEnabled(AgentType.Codex)) tasks.Add(RefreshCodexAsync(cancellationToken));
        if (IsAgentEnabled(AgentType.Agy)) tasks.Add(RefreshAgyAsync(cancellationToken));
        if (IsAgentEnabled(AgentType.Grok)) tasks.Add(RefreshGrokAsync(cancellationToken));

        if (tasks.Count > 0)
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
    }

    public async Task RefreshClaudeAsync(CancellationToken cancellationToken = default)
    {
        if (!_cliInstalledDetector("claude"))
        {
            return;
        }

        var (accessToken, subscriptionPlan) = ReadClaudeLocalCredentials(_claudeCredentialsPath);
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            return;
        }

        string? json;
        try
        {
            json = await _claudeUsageFetcher(accessToken, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(json))
        {
            return;
        }

        var parsed = ParseClaudeOAuthUsageJson(json, subscriptionPlan);
        if (parsed is null)
        {
            return;
        }

        lock (_sync)
        {
            var current = _snapshots[AgentType.Claude];
            _snapshots[AgentType.Claude] = current with
            {
                IsCliInstalled = true,
                FiveHour = parsed.Value.FiveHour,
                SevenDay = parsed.Value.SevenDay,
                UpdatedAt = DateTimeOffset.Now,
                PlanName = !string.IsNullOrWhiteSpace(parsed.Value.PlanName) ? parsed.Value.PlanName : current.PlanName
            };
        }

        QuotasChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task RefreshCodexAsync(CancellationToken cancellationToken = default)
    {
        if (!_cliInstalledDetector("codex"))
        {
            return;
        }

        string? rpcJson;
        try
        {
            rpcJson = await _codexRpcRunner(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(rpcJson))
        {
            return;
        }

        var parsed = ParseCodexRateLimitsRpcJson(rpcJson);
        if (parsed is null)
        {
            return;
        }

        lock (_sync)
        {
            var current = _snapshots[AgentType.Codex];
            _snapshots[AgentType.Codex] = current with
            {
                IsCliInstalled = true,
                FiveHour = parsed.Value.FiveHour,
                SevenDay = parsed.Value.SevenDay,
                UpdatedAt = DateTimeOffset.Now,
                PlanName = !string.IsNullOrWhiteSpace(parsed.Value.PlanName) ? parsed.Value.PlanName : current.PlanName
            };
        }

        QuotasChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task RefreshAgyAsync(CancellationToken cancellationToken = default)
    {
        if (!_cliInstalledDetector("agy"))
        {
            return;
        }

        string? output;
        try
        {
            output = await _agyUsageRunner(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(output))
        {
            return;
        }

        var (fiveHour, sevenDay, planName, groups) = ParseAgyUsageOutputWithGroups(output);
        if (!fiveHour.HasValue && !sevenDay.HasValue && string.IsNullOrWhiteSpace(planName) && groups.Count == 0)
        {
            return;
        }

        lock (_sync)
        {
            var current = _snapshots[AgentType.Agy];
            _snapshots[AgentType.Agy] = current with
            {
                IsCliInstalled = true,
                FiveHour = fiveHour.HasValue ? fiveHour : current.FiveHour,
                SevenDay = sevenDay.HasValue ? sevenDay : current.SevenDay,
                UpdatedAt = DateTimeOffset.Now,
                PlanName = !string.IsNullOrWhiteSpace(planName) ? planName : current.PlanName,
                Groups = groups.Count > 0 ? groups : current.Groups
            };
        }

        QuotasChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task RefreshGrokAsync(CancellationToken cancellationToken = default)
    {
        if (!_cliInstalledDetector("grok"))
        {
            return;
        }

        string? output;
        try
        {
            output = await _grokUsageRunner(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(output))
        {
            return;
        }

        var parsed = ParseGrokUsageJson(output);
        if (parsed is null)
        {
            return;
        }

        lock (_sync)
        {
            var current = _snapshots[AgentType.Grok];
            _snapshots[AgentType.Grok] = current with
            {
                IsCliInstalled = true,
                FiveHour = parsed.Value.FiveHour.HasValue ? parsed.Value.FiveHour : current.FiveHour,
                SevenDay = parsed.Value.SevenDay.HasValue ? parsed.Value.SevenDay : current.SevenDay,
                UpdatedAt = DateTimeOffset.Now,
                PlanName = !string.IsNullOrWhiteSpace(parsed.Value.PlanName) ? parsed.Value.PlanName : current.PlanName
            };
        }

        QuotasChanged?.Invoke(this, EventArgs.Empty);
    }

    public static (QuotaWindowSnapshot FiveHour, QuotaWindowSnapshot SevenDay, string? PlanName)? ParseGrokUsageJson(string output)
    {
        var trimmed = output.Trim();
        var jsonStart = trimmed.IndexOf('{');
        var jsonEnd = trimmed.LastIndexOf('}');
        if (jsonStart >= 0 && jsonEnd > jsonStart)
        {
            var candidateJson = trimmed[jsonStart..(jsonEnd + 1)];
            try
            {
                using var doc = JsonDocument.Parse(candidateJson);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    var status = ReadString(root, "status");
                    if (!string.IsNullOrWhiteSpace(status) &&
                        !string.Equals(status, "ok", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(status, "success", StringComparison.OrdinalIgnoreCase))
                    {
                        return null;
                    }

                    var planRaw = ReadString(root, "plan") ?? ReadString(root, "planName") ?? ReadString(root, "tier");
                    var planName = !string.IsNullOrWhiteSpace(planRaw) ? NormalizePlanName(planRaw) : null;
                    var usedPercent = ReadDouble(root, "usedPercent")
                        ?? ReadDouble(root, "used_percent")
                        ?? ReadDouble(root, "usedPercentage")
                        ?? ReadDouble(root, "used_percentage");
                    var resetsAt = ReadTimestamp(root, "resetsAt") ?? ReadTimestamp(root, "resets_at");
                    var period = (ReadString(root, "period") ?? "weekly").ToLowerInvariant();

                    var fiveHour = TryReadQuotaWindow(root, "five_hour", "fiveHour") ?? new QuotaWindowSnapshot(null, null);
                    var sevenDay = TryReadQuotaWindow(root, "seven_day", "sevenDay", "weekly") ?? new QuotaWindowSnapshot(null, null);

                    if (usedPercent.HasValue)
                    {
                        var clamped = Math.Clamp(usedPercent.Value, 0.0, 100.0);
                        var windowSnap = new QuotaWindowSnapshot(clamped, resetsAt);
                        if (period is "5h" or "five_hour" or "fivehour" or "session")
                        {
                            fiveHour = windowSnap;
                        }
                        else
                        {
                            sevenDay = windowSnap;
                        }
                    }

                    if (!fiveHour.HasValue && !sevenDay.HasValue && string.IsNullOrWhiteSpace(planName))
                    {
                        return null;
                    }

                    return (fiveHour, sevenDay, planName);
                }
            }
            catch
            {
                // Fall through to plain text parsing
            }
        }

        var (pf, ps, pp) = ParseUsagePlainText(output);
        if (!pf.HasValue && !ps.HasValue && string.IsNullOrWhiteSpace(pp))
        {
            return null;
        }

        return (pf, ps, pp);
    }

    public static (string? AccessToken, string? SubscriptionPlan) ReadClaudeLocalCredentials(string credentialsPath)
    {
        if (string.IsNullOrWhiteSpace(credentialsPath) || !File.Exists(credentialsPath))
        {
            return (null, null);
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(credentialsPath, Encoding.UTF8));
            var root = doc.RootElement;
            if (root.TryGetProperty("claudeAiOauth", out var oauth) && oauth.ValueKind == JsonValueKind.Object)
            {
                var token = ReadString(oauth, "accessToken") ?? ReadString(oauth, "access_token");
                var plan = ReadString(oauth, "subscriptionType") ?? ReadString(oauth, "subscription_type") ?? ReadString(oauth, "rateLimitTier");
                return (token, plan is not null ? NormalizePlanName(plan) : null);
            }

            var topToken = ReadString(root, "accessToken") ?? ReadString(root, "access_token");
            var topPlan = ReadString(root, "subscriptionType") ?? ReadString(root, "subscription_type");
            return (topToken, topPlan is not null ? NormalizePlanName(topPlan) : null);
        }
        catch
        {
            return (null, null);
        }
    }

    public static (QuotaWindowSnapshot FiveHour, QuotaWindowSnapshot SevenDay, string? PlanName)? ParseClaudeOAuthUsageJson(
        string json,
        string? fallbackPlanName = null)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var fiveHour = TryReadQuotaWindow(root, "five_hour", "fiveHour") ?? new QuotaWindowSnapshot(null, null);
            var sevenDay = TryReadQuotaWindow(root, "seven_day", "sevenDay") ?? new QuotaWindowSnapshot(null, null);
            var plan = ReadString(root, "plan") ?? ReadString(root, "subscription_type") ?? fallbackPlanName;

            if (!fiveHour.HasValue && !sevenDay.HasValue && string.IsNullOrWhiteSpace(plan))
            {
                return null;
            }

            return (fiveHour, sevenDay, !string.IsNullOrWhiteSpace(plan) ? NormalizePlanName(plan) : null);
        }
        catch
        {
            return null;
        }
    }

    public static (QuotaWindowSnapshot FiveHour, QuotaWindowSnapshot SevenDay, string? PlanName)? ParseCodexRateLimitsRpcJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("error", out _))
            {
                return null;
            }

            JsonElement rl;
            if (root.TryGetProperty("result", out var resultObj) && resultObj.ValueKind == JsonValueKind.Object)
            {
                if (!TryFindRateLimitsElement(resultObj, out rl))
                {
                    rl = resultObj;
                }
            }
            else if (!TryFindRateLimitsElement(root, out rl))
            {
                rl = root;
            }

            if (rl.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var rawPlan = ReadString(rl, "planType") ?? ReadString(rl, "plan_type") ?? ReadString(rl, "plan");
            var planName = !string.IsNullOrWhiteSpace(rawPlan) ? NormalizePlanName(rawPlan) : "Free";
            var fiveHour = TryReadQuotaWindow(rl, "primary", "fiveHour", "five_hour") ?? new QuotaWindowSnapshot(null, null);
            var sevenDay = TryReadQuotaWindow(rl, "secondary", "sevenDay", "seven_day") ?? new QuotaWindowSnapshot(null, null);

            if (!fiveHour.HasValue && !sevenDay.HasValue && string.IsNullOrWhiteSpace(planName))
            {
                return null;
            }

            return (fiveHour, sevenDay, planName);
        }
        catch
        {
            return null;
        }
    }

    [GeneratedRegex(@"(\d+(?:\.\d+)?)\s*%", RegexOptions.Compiled)]
    private static partial Regex PercentRegex();

    public static (QuotaWindowSnapshot FiveHour, QuotaWindowSnapshot SevenDay, string? PlanName, IReadOnlyList<QuotaGroupSnapshot> Groups) ParseAgyUsageOutputWithGroups(string output)
    {
        // 1. Try structured JSON first (`agy -p /usage --output-format json`)
        var trimmed = output.Trim();
        var jsonStart = trimmed.IndexOf('{');
        var jsonEnd = trimmed.LastIndexOf('}');
        if (jsonStart >= 0 && jsonEnd > jsonStart)
        {
            var candidateJson = trimmed[jsonStart..(jsonEnd + 1)];
            try
            {
                using var doc = JsonDocument.Parse(candidateJson);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    // Official agy schema: command.data.groups[].buckets[] (remaining_fraction, window: "5h"/"weekly", reset_time)
                    if (root.TryGetProperty("command", out var cmdObj) &&
                        cmdObj.ValueKind == JsonValueKind.Object &&
                        cmdObj.TryGetProperty("data", out var dataObj) &&
                        dataObj.ValueKind == JsonValueKind.Object &&
                        dataObj.TryGetProperty("groups", out var groupsArr) &&
                        groupsArr.ValueKind == JsonValueKind.Array)
                    {
                        var parsedGroups = new List<QuotaGroupSnapshot>();
                        foreach (var groupElem in groupsArr.EnumerateArray())
                        {
                            if (groupElem.ValueKind != JsonValueKind.Object)
                            {
                                continue;
                            }

                            var groupName = ReadString(groupElem, "name") ?? string.Empty;
                            QuotaWindowSnapshot? gFive = null;
                            QuotaWindowSnapshot? gSeven = null;

                            if (groupElem.TryGetProperty("buckets", out var bucketsArr) && bucketsArr.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var bucket in bucketsArr.EnumerateArray())
                                {
                                    if (bucket.ValueKind != JsonValueKind.Object)
                                    {
                                        continue;
                                    }

                                    var window = (ReadString(bucket, "window") ?? string.Empty).ToLowerInvariant();
                                    var remFrac = ReadDouble(bucket, "remaining_fraction");
                                    if (!remFrac.HasValue)
                                    {
                                        continue;
                                    }

                                    var usedPct = Math.Clamp((1.0 - remFrac.Value) * 100.0, 0.0, 100.0);
                                    var resetTime = ReadTimestamp(bucket, "reset_time");
                                    // Ignore Unix epoch 0 placeholder (1970-01-01) used when a bucket is 100% unused
                                    if (resetTime.HasValue && resetTime.Value.Year <= 1971)
                                    {
                                        resetTime = null;
                                    }

                                    var snap = new QuotaWindowSnapshot(usedPct, resetTime);
                                    if (window is "5h" or "five_hour" or "session")
                                    {
                                        gFive = snap;
                                    }
                                    else if (window is "weekly" or "7d" or "seven_day")
                                    {
                                        gSeven = snap;
                                    }
                                }
                            }

                            if (gFive is not null || gSeven is not null)
                            {
                                parsedGroups.Add(new QuotaGroupSnapshot(
                                    groupName,
                                    gFive ?? new QuotaWindowSnapshot(null, null),
                                    gSeven ?? new QuotaWindowSnapshot(null, null)));
                            }
                        }

                        if (parsedGroups.Count > 0)
                        {
                            // Headline shows the highest-used group's 5h / 7d (e.g. Gemini Models if active)
                            var primaryGroup = parsedGroups
                                .OrderByDescending(g => g.MaxUsedPercent ?? -1)
                                .First();
                            var planFromData = ReadString(dataObj, "plan") ?? ReadString(dataObj, "tier");
                            return (
                                primaryGroup.FiveHour,
                                primaryGroup.SevenDay,
                                !string.IsNullOrWhiteSpace(planFromData) ? NormalizePlanName(planFromData) : null,
                                parsedGroups);
                        }
                    }

                    var fiveFromJson = TryReadQuotaWindow(root, "five_hour", "fiveHour", "primary", "session");
                    var sevenFromJson = TryReadQuotaWindow(root, "seven_day", "sevenDay", "secondary", "weekly");
                    var planFromJson = ReadString(root, "plan") ?? ReadString(root, "tier") ?? ReadString(root, "planName") ?? ReadString(root, "subscription");

                    if (fiveFromJson is not null || sevenFromJson is not null || !string.IsNullOrWhiteSpace(planFromJson))
                    {
                        return (
                            fiveFromJson ?? new QuotaWindowSnapshot(null, null),
                            sevenFromJson ?? new QuotaWindowSnapshot(null, null),
                            !string.IsNullOrWhiteSpace(planFromJson) ? NormalizePlanName(planFromJson) : null,
                            []);
                    }

                    var innerText = ReadString(root, "result") ?? ReadString(root, "response") ?? ReadString(root, "text");
                    if (!string.IsNullOrWhiteSpace(innerText))
                    {
                        var (f, s, p) = ParseUsagePlainText(innerText);
                        return (f, s, p, []);
                    }
                }
            }
            catch
            {
                // Fall through to plain text parsing
            }
        }

        var (pf, ps, pp) = ParseUsagePlainText(output);
        return (pf, ps, pp, []);
    }

    private static (QuotaWindowSnapshot FiveHour, QuotaWindowSnapshot SevenDay, string? PlanName) ParseUsagePlainText(string output)
    {
        QuotaWindowSnapshot? fiveHour = null;
        QuotaWindowSnapshot? sevenDay = null;
        string? planName = null;
        var allPercents = new List<double>();

        foreach (var rawLine in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (planName is null &&
                (line.StartsWith("Plan:", StringComparison.OrdinalIgnoreCase) ||
                 line.StartsWith("Tier:", StringComparison.OrdinalIgnoreCase) ||
                 line.StartsWith("Subscription:", StringComparison.OrdinalIgnoreCase)))
            {
                var colonIdx = line.IndexOf(':');
                if (colonIdx >= 0 && colonIdx + 1 < line.Length)
                {
                    planName = NormalizePlanName(line[(colonIdx + 1)..]);
                }
            }

            var match = PercentRegex().Match(line);
            if (!match.Success || !double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var pct))
            {
                continue;
            }

            var isRemaining = line.Contains("remaining", StringComparison.OrdinalIgnoreCase) ||
                              line.Contains("left", StringComparison.OrdinalIgnoreCase) ||
                              line.Contains("남음", StringComparison.OrdinalIgnoreCase);
            var usedPct = isRemaining ? Math.Clamp(100.0 - pct, 0.0, 100.0) : Math.Clamp(pct, 0.0, 100.0);
            allPercents.Add(usedPct);

            var lower = line.ToLowerInvariant();
            if (fiveHour is null && (lower.Contains("5h") || lower.Contains("5-hour") || lower.Contains("5 hour") || lower.Contains("session") || lower.Contains("5시간")))
            {
                fiveHour = new QuotaWindowSnapshot(usedPct, null);
            }
            else if (sevenDay is null && (lower.Contains("7d") || lower.Contains("7-day") || lower.Contains("week") || lower.Contains("주간") || lower.Contains("7일")))
            {
                sevenDay = new QuotaWindowSnapshot(usedPct, null);
            }
        }

        if (fiveHour is null && allPercents.Count >= 1)
        {
            fiveHour = new QuotaWindowSnapshot(allPercents[0], null);
        }

        if (sevenDay is null && allPercents.Count >= 2)
        {
            sevenDay = new QuotaWindowSnapshot(allPercents[1], null);
        }

        return (
            fiveHour ?? new QuotaWindowSnapshot(null, null),
            sevenDay ?? new QuotaWindowSnapshot(null, null),
            planName);
    }

    private static async Task<string?> FetchClaudeOAuthUsageAsync(string accessToken, CancellationToken cancellationToken)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, ClaudeOAuthUsageUrl);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.TryAddWithoutValidation("anthropic-beta", ClaudeOAuthBetaHeader);

        using var resp = await SharedHttpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return null;
        }

        return await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string?> RunCodexAppServerRateLimitsAsync(CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "codex",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = Encoding.UTF8,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("app-server");

        using var process = Process.Start(psi);
        if (process is null)
        {
            return null;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(CliTimeoutMs);

        try
        {
            await process.StandardInput.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"clientInfo\":{\"name\":\"pylon\",\"version\":\"1.0.0\"}}}").ConfigureAwait(false);
            await process.StandardInput.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}").ConfigureAwait(false);
            await process.StandardInput.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"account/rateLimits/read\",\"params\":{}}").ConfigureAwait(false);
            await process.StandardInput.FlushAsync(cts.Token).ConfigureAwait(false);

            while (!cts.IsCancellationRequested)
            {
                var line = await process.StandardOutput.ReadLineAsync(cts.Token).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                var trimmed = line.Trim();
                if (!trimmed.StartsWith('{'))
                {
                    continue;
                }

                try
                {
                    using var doc = JsonDocument.Parse(trimmed);
                    if (doc.RootElement.TryGetProperty("id", out var idProp) &&
                        idProp.ValueKind == JsonValueKind.Number &&
                        idProp.TryGetInt32(out var idVal) &&
                        idVal == 2)
                    {
                        return trimmed;
                    }
                }
                catch
                {
                    // Skip non-JSON lines
                }
            }
        }
        catch
        {
            // Timeout or cancellation
        }
        finally
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
        }

        return null;
    }

    private static async Task<string?> RunAgyUsageJsonCliAsync(CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "agy",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("-p");
        psi.ArgumentList.Add("/usage");
        psi.ArgumentList.Add("--output-format");
        psi.ArgumentList.Add("json");

        using var process = Process.Start(psi);
        if (process is null)
        {
            return null;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(CliTimeoutMs);
        try
        {
            var stdoutTask = process.StandardOutput.ReadToEndAsync(cts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(cts.Token);
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(stdout) ? stderr : stdout;
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            return null;
        }
    }

    private static async Task<string?> RunGrokUsageJsonCliAsync(CancellationToken cancellationToken)
    {
        var fileName = PylonPluginInstallerService.IsExecutableOnPath("grok")
            ? "grok"
            : ResolveLocalGrokExecutablePath() ?? "grok";

        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("usage");
        psi.ArgumentList.Add("--json");

        using var process = Process.Start(psi);
        if (process is null)
        {
            return null;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(CliTimeoutMs);
        try
        {
            var stdoutTask = process.StandardOutput.ReadToEndAsync(cts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(cts.Token);
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(stdout) ? stderr : stdout;
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            return null;
        }
    }

    private static QuotaWindowSnapshot? TryReadQuotaWindow(JsonElement parent, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (parent.TryGetProperty(key, out var obj) && obj.ValueKind == JsonValueKind.Object)
            {
                var pct = ReadDouble(obj, "utilization")
                    ?? ReadDouble(obj, "used_percentage")
                    ?? ReadDouble(obj, "usedPercentage")
                    ?? ReadDouble(obj, "used_percent")
                    ?? ReadDouble(obj, "usedPercent");
                var reset = ReadTimestamp(obj, "resets_at") ?? ReadTimestamp(obj, "resetsAt");
                if (pct.HasValue)
                {
                    return new QuotaWindowSnapshot(pct.Value, reset);
                }
            }
        }

        return null;
    }

    private static bool TryFindRateLimitsElement(JsonElement root, out JsonElement rateLimits)
    {
        if (root.ValueKind == JsonValueKind.Object)
        {
            if ((root.TryGetProperty("rateLimits", out rateLimits) || root.TryGetProperty("rate_limits", out rateLimits)) &&
                rateLimits.ValueKind == JsonValueKind.Object)
            {
                return true;
            }

            foreach (var prop in root.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Object &&
                    TryFindRateLimitsElement(prop.Value, out rateLimits))
                {
                    return true;
                }
            }
        }

        rateLimits = default;
        return false;
    }

    private static string NormalizePlanName(string raw)
    {
        var trimmed = raw.Trim();
        var lower = trimmed.ToLowerInvariant();
        if (lower.Contains("max")) return "Max";
        if (lower.Contains("ultra")) return "Ultra";
        if (lower.Contains("super")) return "Super";
        if (lower.Contains("premium")) return "Premium";
        if (lower.Contains("enterprise")) return "Enterprise";
        if (lower.Contains("team")) return "Team";
        if (lower.Contains("plus")) return "Plus";
        if (lower.Contains("pro")) return "Pro";
        if (lower.Contains("free")) return "Free";
        return trimmed;
    }

    private static double? ReadDouble(JsonElement obj, string name)
    {
        if (obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out var val))
        {
            return val;
        }

        return null;
    }

    private static string? ReadString(JsonElement obj, string name)
    {
        if (obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString()?.Trim();
        }

        return null;
    }

    private static DateTimeOffset? ReadTimestamp(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var prop))
        {
            return null;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var secs) && secs > 0)
        {
            return DateTimeOffset.FromUnixTimeSeconds(secs).ToLocalTime();
        }

        if (prop.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(prop.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
        {
            return parsed.ToLocalTime();
        }

        return null;
    }
}
