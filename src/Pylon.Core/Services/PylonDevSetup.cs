namespace Pylon.Core.Services;

/// <summary>
/// For Debug builds: a build run from the source tree has no setup program behind it, so the first run puts the
/// agent hooks and the pylon-agents skill in place itself (what `pylon install all` does). Callers wrap it in
/// <c>#if DEBUG</c>; a release build never changes the agents' settings on its own.
/// </summary>
public static class PylonDevSetup
{
    /// <summary>Installs whatever is missing or stale; touches nothing that is already current. Never throws.</summary>
    public static IReadOnlyList<string> EnsureAgentIntegration()
    {
        var done = new List<string>();
        try
        {
            var hooks = new PylonPluginInstallerService();
            var missingHooks = hooks.GetStatus().Any(s => s.IsCliInstalled && !s.IsInstalled);
            if (missingHooks || !hooks.IsHookScriptCurrent())
            {
                foreach (var r in hooks.Install("all").Where(r => r.Succeeded))
                {
                    done.Add($"hook {r.Target}");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Non-fatal: the person can still run `pylon install all`.
        }

        try
        {
            var skills = new PylonSkillInstallerService();
            if (skills.GetStatus().Any(s => s.AgentPresent && !s.IsCurrent))
            {
                foreach (var r in skills.Install()
                             .Where(r => r.Outcome is PylonSkillOutcome.Installed or PylonSkillOutcome.Updated))
                {
                    done.Add($"skill {r.Agent}");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
        }

        return done;
    }
}
