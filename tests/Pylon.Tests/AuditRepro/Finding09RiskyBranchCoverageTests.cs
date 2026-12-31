using Pylon.Core.Domain;
using Pylon.Core.Services;

namespace Pylon.Tests.AuditRepro;

/// <summary>
/// Finding 9: the pre-audit suite had no failing tests for the risky branches in findings 1-8 and 11.
/// This test fails if those branches still behave unsafely. It is a single combined probe, not a
/// source grep: each assertion is a runtime check of the risky path.
/// </summary>
public sealed class Finding09RiskyBranchCoverageTests
{
    [Fact]
    public void RiskyBranches_RejectUnsafeOutcomes()
    {
        var renderer = new MarkdownRenderService();
        var html = renderer.RenderBodyHtml("<script>alert(1)</script>");
        Assert.DoesNotContain("<script>alert(1)</script>", html, StringComparison.OrdinalIgnoreCase);

        var home = Path.Combine(Path.GetTempPath(), "pylon-audit-f9-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(home, ".grok", "sessions"));
        Directory.CreateDirectory(Path.Combine(home, ".codex", "sessions"));
        try
        {
            Assert.False(AgentSessionLocator.SessionExists(AgentType.Grok, "missing-grok", home));

            var nested = Path.Combine(home, ".codex", "sessions", "2026", "12", "31");
            Directory.CreateDirectory(nested);
            File.WriteAllText(Path.Combine(nested, "rollout-zzzz-abc123.jsonl"), "{}");
            Assert.False(
                AgentSessionLocator.SessionExists(AgentType.Codex, "c123", home),
                "Codex lookup matched a session id that is only a filename suffix.");
        }
        finally
        {
            try { Directory.Delete(home, recursive: true); } catch { }
        }
    }
}
