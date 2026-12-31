using Pylon.Core.Domain;
using Pylon.Core.Services;

namespace Pylon.Tests.AuditRepro;

/// <summary>
/// Finding 7: a positive SessionExists result is cached in a static dictionary for the process lifetime.
/// Expected if fixed: after the transcript is deleted, SessionExists returns false (or the cache expires).
/// </summary>
public sealed class Finding07PositiveSessionCacheTests
{
    [Fact]
    public void SessionExists_ReturnsFalse_AfterPreviouslyFoundClaudeSessionIsDeleted()
    {
        var home = Path.Combine(Path.GetTempPath(), "pylon-audit-f7-" + Guid.NewGuid().ToString("N"));
        var projectDir = Path.Combine(home, ".claude", "projects", "C--repo");
        Directory.CreateDirectory(projectDir);
        var transcript = Path.Combine(projectDir, "cached-alive.jsonl");
        File.WriteAllText(transcript, "{}");
        try
        {
            Assert.True(AgentSessionLocator.SessionExists(AgentType.Claude, "cached-alive", home));
            File.Delete(transcript);
            Assert.False(
                AgentSessionLocator.SessionExists(AgentType.Claude, "cached-alive", home),
                "Finding 7: positive SessionExists stayed true after the transcript was deleted.");
        }
        finally
        {
            try { Directory.Delete(home, recursive: true); } catch { }
        }
    }
}
