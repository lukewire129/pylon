using System.Diagnostics;
using Pylon.Core.Domain;
using Pylon.Core.Services;

namespace Pylon.Tests.AuditRepro;

/// <summary>
/// Finding 11: Codex SessionExists enumerates every *.jsonl under ~/.codex/sessions with a
/// suffix glob ("*" + id + ".jsonl"), so lookup cost grows with the whole history and a short id
/// can match another session's filename suffix.
/// Expected if fixed: lookup is bounded (does not scan unrelated years of files for a miss) and
/// an id matches only that session, not a longer filename that merely ends with the id.
/// </summary>
public sealed class Finding11CodexSessionScanTests
{
    [Fact]
    public void SessionExists_DoesNotMatchCodexId_ThatIsOnlyAFilenameSuffix()
    {
        var home = Path.Combine(Path.GetTempPath(), "pylon-audit-f11-" + Guid.NewGuid().ToString("N"));
        var nested = Path.Combine(home, ".codex", "sessions", "2026", "12", "31");
        Directory.CreateDirectory(nested);
        File.WriteAllText(Path.Combine(nested, "rollout-2026-12-31T00-00-00-zzzzabc123.jsonl"), "{}");
        try
        {
            Assert.True(AgentSessionLocator.SessionExists(AgentType.Codex, "zzzzabc123", home));
            Assert.False(
                AgentSessionLocator.SessionExists(AgentType.Codex, "abc123", home),
                "Finding 11: Codex lookup treated suffix 'abc123' as session id because of the '*id.jsonl' glob.");
        }
        finally
        {
            try { Directory.Delete(home, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SessionExists_MissOnLargeCodexStore_CompletesWithoutScanningUnboundedHistory()
    {
        var home = Path.Combine(Path.GetTempPath(), "pylon-audit-f11scan-" + Guid.NewGuid().ToString("N"));
        var root = Path.Combine(home, ".codex", "sessions");
        try
        {
            for (var year = 2020; year <= 2026; year++)
            {
                for (var month = 1; month <= 12; month++)
                {
                    var dir = Path.Combine(root, year.ToString(), month.ToString("00"), "01");
                    Directory.CreateDirectory(dir);
                    for (var i = 0; i < 40; i++)
                    {
                        File.WriteAllText(Path.Combine(dir, $"rollout-{year}-{month:00}-01T00-00-00-sess{year}{month:00}{i:00}.jsonl"), "{}");
                    }
                }
            }

            var sw = Stopwatch.StartNew();
            var exists = AgentSessionLocator.SessionExists(AgentType.Codex, "definitely-missing-session-id", home);
            sw.Stop();

            Assert.False(exists);
            Assert.True(
                sw.ElapsedMilliseconds < 250,
                $"Finding 11: Codex miss scanned the whole sessions tree in {sw.ElapsedMilliseconds} ms.");
        }
        finally
        {
            try { Directory.Delete(home, recursive: true); } catch { }
        }
    }
}
