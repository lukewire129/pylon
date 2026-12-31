using Pylon.Core.Domain;
using Pylon.Core.Services;

namespace Pylon.Tests.AuditRepro;

/// <summary>
/// Finding 5: AgentSessionLocator.Probe returns true for every non-Claude/Codex/Agy agent,
/// so a deleted Grok session still produces `grok --resume &lt;id&gt;`.
/// Expected if fixed: when a Grok session store exists and the id is absent, SessionExists is false
/// and GetDefaultLaunchCommand does not emit --resume.
/// </summary>
[Collection("AgentSessionLocator")]
public sealed class Finding05GrokSessionExistsTests
{
    [Fact]
    public void SessionExists_ReturnsFalse_WhenGrokSessionIsMissingFromStore()
    {
        var home = Path.Combine(Path.GetTempPath(), "pylon-audit-f5-" + Guid.NewGuid().ToString("N"));
        var sessions = Path.Combine(home, ".grok", "sessions");
        Directory.CreateDirectory(sessions);
        File.WriteAllText(Path.Combine(sessions, "alive-grok.jsonl"), "{}");
        try
        {
            Assert.True(AgentSessionLocator.SessionExists(AgentType.Grok, "alive-grok", home));
            Assert.False(AgentSessionLocator.SessionExists(AgentType.Grok, "deleted-grok", home));
        }
        finally
        {
            try { Directory.Delete(home, recursive: true); } catch { }
        }
    }

    [Fact]
    public void GetDefaultLaunchCommand_DoesNotResumeDeletedGrokSession()
    {
        var previous = AgentSessionLocator.UserProfileOverride;
        var home = Path.Combine(Path.GetTempPath(), "pylon-audit-f5b-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(home, ".grok", "sessions"));
        AgentSessionLocator.UserProfileOverride = home;
        try
        {
            var command = AgentTypeMetadata.GetDefaultLaunchCommand(
                AgentType.Grok,
                "bot",
                resumeSessionId: "deleted-grok",
                resumeOnReopen: true);
            Assert.Equal("grok", command);
        }
        finally
        {
            AgentSessionLocator.UserProfileOverride = previous;
            try { Directory.Delete(home, recursive: true); } catch { }
        }
    }
}
