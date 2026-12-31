using Pylon.Core.Domain;
using Pylon.Core.Services;

namespace Pylon.Tests.AuditRepro;

/// <summary>
/// Regression tests for PR #62 break-test findings:
/// 1) Real Grok Build layout: ~/.grok/sessions/&lt;encoded-cwd&gt;/&lt;session-id&gt;/updates.jsonl
/// 2) Top-level ~/.grok/sessions/&lt;encoded-cwd&gt; directory must NOT be mistaken for a session
/// 3) Non-rollout Codex files like notes-&lt;id&gt;.jsonl must NOT match
/// 4) Compressed Codex transcripts (.jsonl.zst) must be found
/// 5) Newly created sessions must be found immediately (no 30s stale negative cache)
/// 6) Broken symlinks must be treated as missing
/// 7) GROK_HOME and CODEX_HOME environment variables are honored when no explicit home is passed
/// </summary>
[Collection("AgentSessionLocator")]
public sealed class SessionLocatorFollowupTests
{
    [Fact]
    public void Grok_FindsRealEncodedCwdLayout_AndIgnoresProjectDirectoryAsSession()
    {
        var home = Path.Combine(Path.GetTempPath(), "pylon-pr62-grok-" + Guid.NewGuid().ToString("N"));
        var projectDir = Path.Combine(home, ".grok", "sessions", "not-a-session-folder");
        var sessionDir = Path.Combine(projectDir, "real-grok-sess-1");
        Directory.CreateDirectory(sessionDir);
        File.WriteAllText(Path.Combine(sessionDir, "updates.jsonl"), "{}");

        var prevOverride = AgentSessionLocator.UserProfileOverride;
        AgentSessionLocator.UserProfileOverride = home;
        try
        {
            Assert.True(AgentSessionLocator.SessionExists(AgentType.Grok, "real-grok-sess-1", home));
            Assert.Equal(
                "grok --resume real-grok-sess-1",
                AgentTypeMetadata.GetDefaultLaunchCommand(AgentType.Grok, "bot", "real-grok-sess-1", resumeOnReopen: true));

            Assert.False(AgentSessionLocator.SessionExists(AgentType.Grok, "not-a-session-folder", home));
            Assert.Equal(
                "grok",
                AgentTypeMetadata.GetDefaultLaunchCommand(AgentType.Grok, "bot", "not-a-session-folder", resumeOnReopen: true));
        }
        finally
        {
            AgentSessionLocator.UserProfileOverride = prevOverride;
            try { Directory.Delete(home, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Codex_RejectsNonRolloutDashFilename_AndFindsJsonlZst()
    {
        var home = Path.Combine(Path.GetTempPath(), "pylon-pr62-codex-" + Guid.NewGuid().ToString("N"));
        var dayDir = Path.Combine(home, ".codex", "sessions", "2026", "12", "31");
        Directory.CreateDirectory(dayDir);
        File.WriteAllText(Path.Combine(dayDir, "notes-orphan-id-0302.jsonl"), "{}");
        File.WriteAllText(Path.Combine(dayDir, "rollout-2026-12-31T01-02-03-compressed-01.jsonl.zst"), "zst");
        File.WriteAllText(Path.Combine(dayDir, "rollout-1738000000-legacy-unix-01.jsonl"), "{}");
        File.WriteAllText(Path.Combine(dayDir, "rollout-1738000000-legacy-unix-zst-02.jsonl.zst"), "zst");
        var prevOverride = AgentSessionLocator.UserProfileOverride;
        AgentSessionLocator.UserProfileOverride = home;
        try
        {
            Assert.False(AgentSessionLocator.SessionExists(AgentType.Codex, "orphan-id-0302", home));
            Assert.True(AgentSessionLocator.SessionExists(AgentType.Codex, "compressed-01", home));
            Assert.False(AgentSessionLocator.SessionExists(AgentType.Codex, "essed-01", home));
            Assert.True(AgentSessionLocator.SessionExists(AgentType.Codex, "legacy-unix-01", home));
            Assert.True(AgentSessionLocator.SessionExists(AgentType.Codex, "legacy-unix-zst-02", home));
            Assert.False(AgentSessionLocator.SessionExists(AgentType.Codex, "unix-01", home));
            Assert.Equal(
                "codex resume legacy-unix-01",
                AgentTypeMetadata.GetDefaultLaunchCommand(AgentType.Codex, "bot", "legacy-unix-01", resumeOnReopen: true));
        }
        finally
        {
            AgentSessionLocator.UserProfileOverride = prevOverride;
            try { Directory.Delete(home, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SessionExists_DoesNotStickFalseFor30Seconds_AfterSessionIsCreated()
    {
        var home = Path.Combine(Path.GetTempPath(), "pylon-pr62-negcache-" + Guid.NewGuid().ToString("N"));
        var projectDir = Path.Combine(home, ".claude", "projects", "proj");
        Directory.CreateDirectory(projectDir);
        try
        {
            Assert.False(AgentSessionLocator.SessionExists(AgentType.Claude, "fresh-sess", home));

            File.WriteAllText(Path.Combine(projectDir, "fresh-sess.jsonl"), "{}");

            Assert.True(AgentSessionLocator.SessionExists(AgentType.Claude, "fresh-sess", home));
        }
        finally
        {
            try { Directory.Delete(home, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SessionExists_ReturnsFalse_ForBrokenSymlink()
    {
        var home = Path.Combine(Path.GetTempPath(), "pylon-pr62-symlink-" + Guid.NewGuid().ToString("N"));
        var projectDir = Path.Combine(home, ".claude", "projects", "proj");
        Directory.CreateDirectory(projectDir);
        var realTarget = Path.Combine(home, "real-transcript.jsonl");
        var linkPath = Path.Combine(projectDir, "symlink-sess.jsonl");
        File.WriteAllText(realTarget, "{}");
        try
        {
            try
            {
                File.CreateSymbolicLink(linkPath, realTarget);
            }
            catch (IOException)
            {
                // Non-elevated Windows without Developer Mode cannot create file symlinks; skip cleanly.
                return;
            }
            catch (UnauthorizedAccessException)
            {
                return;
            }

            Assert.True(AgentSessionLocator.SessionExists(AgentType.Claude, "symlink-sess", home));

            File.Delete(realTarget);

            Assert.False(AgentSessionLocator.SessionExists(AgentType.Claude, "symlink-sess", home));
        }
        finally
        {
            try { Directory.Delete(home, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SessionExists_HonorsGrokHomeAndCodexHomeEnvironmentVariables()
    {
        var root = Path.Combine(Path.GetTempPath(), "pylon-pr62-env-" + Guid.NewGuid().ToString("N"));
        var grokHome = Path.Combine(root, "custom-grok");
        var codexHome = Path.Combine(root, "custom-codex");
        var grokSessDir = Path.Combine(grokHome, "sessions", "enc-cwd", "env-grok-1");
        var codexDayDir = Path.Combine(codexHome, "sessions", "2026", "12", "31");
        Directory.CreateDirectory(grokSessDir);
        Directory.CreateDirectory(codexDayDir);
        File.WriteAllText(Path.Combine(grokSessDir, "updates.jsonl"), "{}");
        File.WriteAllText(Path.Combine(codexDayDir, "rollout-2026-12-31T00-00-00-env-codex-1.jsonl"), "{}");

        var prevGrok = Environment.GetEnvironmentVariable("GROK_HOME");
        var prevCodex = Environment.GetEnvironmentVariable("CODEX_HOME");
        try
        {
            Environment.SetEnvironmentVariable("GROK_HOME", grokHome);
            Environment.SetEnvironmentVariable("CODEX_HOME", codexHome);

            Assert.True(AgentSessionLocator.SessionExists(AgentType.Grok, "env-grok-1"));
            Assert.False(AgentSessionLocator.SessionExists(AgentType.Grok, "env-grok-missing"));
            Assert.True(AgentSessionLocator.SessionExists(AgentType.Codex, "env-codex-1"));
            Assert.False(AgentSessionLocator.SessionExists(AgentType.Codex, "env-codex-missing"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("GROK_HOME", prevGrok);
            Environment.SetEnvironmentVariable("CODEX_HOME", prevCodex);
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
