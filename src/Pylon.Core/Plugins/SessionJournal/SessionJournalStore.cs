using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Pylon.Core.Domain;
using Pylon.Core.Services;

namespace Pylon.Core.Plugins.SessionJournal;

/// <summary>
/// Where the morning briefing lives. The activity log stays next to state.json and is never
/// copied into a plugin folder. The summary is validated, then written twice: once as the
/// authoritative copy the core reads when a card asks to open a session, and once into the
/// plugin's own data folder so the plugin can render it without reading anything else.
/// </summary>
public static class SessionJournalPaths
{
    public const string PluginId = "session-journal";
    public const string SummaryFileName = "summary.json";
    public const string ActivityFileName = "activity.json";

    public static string PylonRoot(string stateFilePath) =>
        Path.GetDirectoryName(Path.GetFullPath(stateFilePath))
        ?? throw new InvalidOperationException("State file path has no directory.");

    public static string JournalDirectory(string stateFilePath) => Path.Combine(PylonRoot(stateFilePath), "session-journal");

    public static string ActivityFile(string stateFilePath) => Path.Combine(JournalDirectory(stateFilePath), ActivityFileName);

    public static string AuthoritativeSummary(string stateFilePath) => Path.Combine(JournalDirectory(stateFilePath), SummaryFileName);

    public static string PluginSummary(string stateFilePath) =>
        Path.Combine(PylonRoot(stateFilePath), "plugin-data", PluginId, SummaryFileName);
}

/// <summary>
/// Set while drained hooks are applied. The daemon already journaled those events when they
/// happened; applying them again when the app opens must not stamp them with "now".
/// </summary>
public static class SessionJournalRecording
{
    private static readonly AsyncLocal<int> Depth = new();

    public static bool IsSuppressed => Depth.Value > 0;

    public static IDisposable Suppress()
    {
        Depth.Value++;
        return new Popper();
    }

    private sealed class Popper : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Depth.Value = Math.Max(0, Depth.Value - 1);
            }
        }
    }
}

public static class SessionJournalStore
{
    private const int RetentionDays = 21;
    private const int MaxRecords = 4000;

    private static readonly JsonSerializerOptions ActivityOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    /// <summary>State file the running app publishes quotas against. Null until the app sets it.</summary>
    public static string? ConfiguredStateFile { get; private set; }

    public static void UseStateFile(string? stateFilePath)
    {
        ConfiguredStateFile = string.IsNullOrWhiteSpace(stateFilePath) ? null : Path.GetFullPath(stateFilePath);
    }

    public static bool TryAppend(string stateFilePath, HookTrackingRecord record, DateTimeOffset? now = null, TimeZoneInfo? zone = null)
    {
        if (SessionJournalRecording.IsSuppressed || string.IsNullOrWhiteSpace(record.SessionKey))
        {
            return false;
        }

        var clock = now ?? DateTimeOffset.Now;
        var timeZone = zone ?? TimeZoneInfo.Local;
        return WithLock(stateFilePath, () =>
        {
            if (!TryLoad(stateFilePath, out var records))
            {
                return false;
            }

            records.Add(record);
            records = Prune(records, clock);
            if (!TrySave(stateFilePath, records))
            {
                return false;
            }

            return TryPublishUnlocked(stateFilePath, records, quotas: null, clock, timeZone);
        });
    }

    public static bool TryPublish(
        string stateFilePath,
        IReadOnlyList<SessionJournalQuota>? quotas,
        DateTimeOffset now,
        TimeZoneInfo zone)
    {
        return WithLock(stateFilePath, () =>
        {
            if (!TryLoad(stateFilePath, out var records))
            {
                return false;
            }

            return TryPublishUnlocked(stateFilePath, records, quotas, now, zone);
        });
    }

    /// <summary>
    /// A copy of the hook log. The attention queue reads it to tell a permission block from an input wait.
    /// The log itself is never copied into a plugin folder.
    /// </summary>
    public static bool TryCopyRecords(string stateFilePath, out List<HookTrackingRecord> records)
    {
        records = [];
        try
        {
            List<HookTrackingRecord>? loaded = null;
            var ok = WithLock(stateFilePath, () =>
            {
                if (!TryLoad(stateFilePath, out var list))
                {
                    return false;
                }

                loaded = list.ToList();
                return true;
            });
            if (ok && loaded is not null)
            {
                records = loaded;
            }

            return ok;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Refreshes the summary with the app's current quota snapshots. No-op until <see cref="UseStateFile"/>.</summary>
    public static void PublishCurrentQuotas(IReadOnlyList<AgentQuotaSnapshot> snapshots)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredStateFile))
        {
            return;
        }

        TryPublish(ConfiguredStateFile, snapshots.Select(ToQuota).ToList(), DateTimeOffset.Now, TimeZoneInfo.Local);
    }

    public static SessionJournalQuota ToQuota(AgentQuotaSnapshot snapshot)
    {
        return new SessionJournalQuota(
            snapshot.DisplayName,
            Percent(snapshot.FiveHour.UsedPercent),
            Percent(snapshot.SevenDay.UsedPercent),
            snapshot.FiveHour.ResetsAt,
            snapshot.SevenDay.ResetsAt,
            string.IsNullOrWhiteSpace(snapshot.PlanName) ? null : snapshot.PlanName.Trim());
    }

    private static bool TryPublishUnlocked(
        string stateFilePath,
        List<HookTrackingRecord> records,
        IReadOnlyList<SessionJournalQuota>? quotas,
        DateTimeOffset now,
        TimeZoneInfo zone)
    {
        var quotaList = quotas ?? ReadPreservedQuotas(stateFilePath);
        var summary = SessionJournalExtractor.Extract(records, now, zone, quotaList);
        var json = SessionJournalSchema.Serialize(summary);
        if (!SessionJournalSchema.TryValidate(json, out _))
        {
            return false;
        }

        try
        {
            WriteAtomic(SessionJournalPaths.AuthoritativeSummary(stateFilePath), json);
            WriteAtomic(SessionJournalPaths.PluginSummary(stateFilePath), json);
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

    private static IReadOnlyList<SessionJournalQuota> ReadPreservedQuotas(string stateFilePath)
    {
        try
        {
            var path = SessionJournalPaths.AuthoritativeSummary(stateFilePath);
            if (!File.Exists(path))
            {
                return [];
            }

            var json = File.ReadAllText(path);
            if (!SessionJournalSchema.TryValidate(json, out _))
            {
                return [];
            }

            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("quotas", out var quotas) || quotas.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var list = new List<SessionJournalQuota>();
            foreach (var quota in quotas.EnumerateArray())
            {
                var agent = quota.GetProperty("agent").GetString();
                if (string.IsNullOrWhiteSpace(agent))
                {
                    continue;
                }

                list.Add(new SessionJournalQuota(
                    agent,
                    PercentOrNull(quota, "fiveHourPercent"),
                    PercentOrNull(quota, "sevenDayPercent"),
                    TimeOrNull(quota, "fiveHourResetsAt"),
                    TimeOrNull(quota, "sevenDayResetsAt"),
                    quota.TryGetProperty("planName", out var plan) && plan.ValueKind == JsonValueKind.String ? plan.GetString() : null));
            }

            return list;
        }
        catch (JsonException)
        {
            return [];
        }
        catch (IOException)
        {
            return [];
        }
    }

    private static double? PercentOrNull(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var number))
        {
            return null;
        }

        return number;
    }

    private static DateTimeOffset? TimeOrNull(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed) ? parsed : null;
    }

    private static List<HookTrackingRecord> Prune(List<HookTrackingRecord> records, DateTimeOffset now)
    {
        var cutoff = now.AddDays(-RetentionDays);
        var kept = records.Where(r => r.At >= cutoff).OrderBy(r => r.At).ToList();
        if (kept.Count > MaxRecords)
        {
            kept = kept.Skip(kept.Count - MaxRecords).ToList();
        }

        return kept;
    }

    private static bool TryLoad(string stateFilePath, out List<HookTrackingRecord> records)
    {
        records = [];
        var path = SessionJournalPaths.ActivityFile(stateFilePath);
        if (!File.Exists(path))
        {
            return true;
        }

        try
        {
            var file = JsonSerializer.Deserialize<ActivityFile>(File.ReadAllText(path), ActivityOptions);
            if (file is null || file.Version != SessionJournalSchema.Version || file.Records is null)
            {
                return false;
            }

            records = file.Records;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static bool TrySave(string stateFilePath, List<HookTrackingRecord> records)
    {
        try
        {
            var json = JsonSerializer.Serialize(new ActivityFile(SessionJournalSchema.Version, records), ActivityOptions);
            WriteAtomic(SessionJournalPaths.ActivityFile(stateFilePath), json);
            return true;
        }
        catch (JsonException)
        {
            return false;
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

    private static void WriteAtomic(string path, string json)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(temp, path, overwrite: true);
    }

    private static bool WithLock(string stateFilePath, Func<bool> action)
    {
        var mutexName = MutexName(stateFilePath);
        using var mutex = new Mutex(initiallyOwned: false, mutexName);
        var acquired = false;
        try
        {
            try
            {
                acquired = mutex.WaitOne(TimeSpan.FromSeconds(3));
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }

            if (!acquired)
            {
                return false;
            }

            return action();
        }
        finally
        {
            if (acquired)
            {
                try { mutex.ReleaseMutex(); } catch (ApplicationException) { }
            }
        }
    }

    private static string MutexName(string stateFilePath)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(stateFilePath))))[..16];
        return $"Local\\PylonSessionJournal_{hash}";
    }

    private static double? Percent(double? value) =>
        value is null ? null : Math.Round(Math.Clamp(value.Value, 0, 100), 1);

    private sealed record ActivityFile(int Version, List<HookTrackingRecord> Records);
}
