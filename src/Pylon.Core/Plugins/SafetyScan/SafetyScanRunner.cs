namespace Pylon.Core.Plugins.SafetyScan;

public sealed record SafetyScanInput(
    string? UserProfile,
    string? HooksDirectory,
    string? ProjectRoot,
    string? ProjectName);

/// <param name="SectionsOnly">
/// True for <c>~/.claude.json</c>: it has its own size cap and only its <c>mcpServers</c> and
/// <c>hooks</c> sections are inspected. See <see cref="SafetyScanSections"/>.
/// </param>
public sealed record SafetyScanTarget(
    string Scope,
    string ScopeName,
    string Label,
    string Path,
    bool IsDirectory,
    string Boundary,
    bool SectionsOnly = false);

/// <summary>
/// Walks only the allow-listed skill, MCP, and hook paths. It never starts a process,
/// never follows a link that leaves the directory being scanned, and never reads past the size cap.
/// </summary>
public static class SafetyScanRunner
{
    private const int MaxHitsPerFile = 30;

    public static SafetyScanSummary Scan(SafetyScanInput input, DateTimeOffset now)
    {
        var projectIncluded = !string.IsNullOrWhiteSpace(input.ProjectRoot) && Directory.Exists(input.ProjectRoot);
        var findings = new List<SafetyScanDraft>();
        var seenFiles = new HashSet<string>(SafetyScanFiles.PathComparer);
        var seenDirs = new HashSet<string>(SafetyScanFiles.PathComparer);
        var fileCount = 0;
        var truncated = false;

        foreach (var target in ListTargets(input))
        {
            if (fileCount >= SafetyScanFiles.MaxFiles)
            {
                truncated = true;
                break;
            }

            KeepMostSevere(findings, ref truncated);

            if (target.IsDirectory)
            {
                ScanDirectory(target, findings, seenFiles, seenDirs, ref fileCount, ref truncated);
            }
            else
            {
                ConsiderFile(target.Boundary, target.Path, "", target, findings, seenFiles, ref fileCount, ref truncated);
            }
        }

        return SafetyScanSchema.Build(
            findings,
            fileCount,
            truncated,
            projectIncluded,
            projectIncluded ? input.ProjectName : null,
            now);
    }

    public static IReadOnlyList<SafetyScanTarget> ListTargets(SafetyScanInput input)
    {
        var list = new List<SafetyScanTarget>();
        var seen = new HashSet<string>(SafetyScanFiles.PathComparer);

        if (!string.IsNullOrWhiteSpace(input.ProjectRoot) && Directory.Exists(input.ProjectRoot))
        {
            var root = input.ProjectRoot;
            var name = SafetyScanSchema.DisplayName(input.ProjectName);
            AddFile(list, seen, root, ".mcp.json", SafetyScanRules.ScopeProject, name, ".mcp.json");
            AddFile(list, seen, root, Path.Combine(".cursor", "mcp.json"), SafetyScanRules.ScopeProject, name, ".cursor/mcp.json");
            AddFile(list, seen, root, Path.Combine(".claude", "settings.json"), SafetyScanRules.ScopeProject, name, ".claude/settings.json");
            AddFile(list, seen, root, Path.Combine(".claude", "settings.local.json"), SafetyScanRules.ScopeProject, name, ".claude/settings.local.json");
            AddDirectory(list, seen, root, Path.Combine(".agents", "skills"), SafetyScanRules.ScopeProject, name, ".agents/skills");
            AddDirectory(list, seen, root, Path.Combine(".claude", "skills"), SafetyScanRules.ScopeProject, name, ".claude/skills");
            AddDirectory(list, seen, root, Path.Combine(".cursor", "skills"), SafetyScanRules.ScopeProject, name, ".cursor/skills");
            AddDirectory(list, seen, root, Path.Combine(".codex", "skills"), SafetyScanRules.ScopeProject, name, ".codex/skills");
        }

        if (!string.IsNullOrWhiteSpace(input.UserProfile) && Directory.Exists(input.UserProfile))
        {
            var profile = input.UserProfile;
            AddDirectory(list, seen, profile, Path.Combine(".agents", "skills"), SafetyScanRules.ScopeSkill, "공용", "shared/skills");
            AddDirectory(list, seen, profile, Path.Combine(".claude", "skills"), SafetyScanRules.ScopeSkill, "Claude", "claude/skills");
            AddDirectory(list, seen, profile, Path.Combine(".codex", "skills"), SafetyScanRules.ScopeSkill, "Codex", "codex/skills");
            AddDirectory(list, seen, profile, Path.Combine(".cursor", "skills"), SafetyScanRules.ScopeSkill, "Cursor", "cursor/skills");
            AddDirectory(list, seen, profile, Path.Combine(".gemini", "antigravity", "skills"), SafetyScanRules.ScopeSkill, "Antigravity", "agy/skills");
            AddDirectory(list, seen, profile, Path.Combine(".gemini", "antigravity-cli", "skills"), SafetyScanRules.ScopeSkill, "Antigravity", "agy-cli/skills");
            AddDirectory(list, seen, profile, Path.Combine(".config", "opencode", "skills"), SafetyScanRules.ScopeSkill, "OpenCode", "opencode/skills");

            AddFile(list, seen, profile, ".claude.json", SafetyScanRules.ScopeMcp, "Claude", "claude.json", sectionsOnly: true);
            AddFile(list, seen, profile, Path.Combine(".claude", "settings.json"), SafetyScanRules.ScopeHook, "Claude", "claude/settings.json");
            AddFile(list, seen, profile, Path.Combine(".claude", "settings.local.json"), SafetyScanRules.ScopeHook, "Claude", "claude/settings.local.json");
            AddFile(list, seen, profile, Path.Combine(".codex", "config.toml"), SafetyScanRules.ScopeHook, "Codex", "codex/config.toml");
            AddFile(list, seen, profile, Path.Combine(".cursor", "mcp.json"), SafetyScanRules.ScopeMcp, "Cursor", "cursor/mcp.json");
            AddFile(list, seen, profile, Path.Combine(".gemini", "antigravity", "mcp_config.json"), SafetyScanRules.ScopeMcp, "Antigravity", "agy/mcp_config.json");
            AddFile(list, seen, profile, Path.Combine(".gemini", "settings.json"), SafetyScanRules.ScopeMcp, "Antigravity", "agy/settings.json");
            AddFile(list, seen, profile, Path.Combine(".gemini", "config", "hooks.json"), SafetyScanRules.ScopeHook, "Antigravity", "agy/hooks.json");
            AddFile(list, seen, profile, Path.Combine(".gemini", "antigravity-cli", "hooks", "pylon.json"), SafetyScanRules.ScopeHook, "Antigravity", "agy/pylon.json");
            AddFile(list, seen, profile, Path.Combine(".config", "opencode", "opencode.json"), SafetyScanRules.ScopeMcp, "OpenCode", "opencode/opencode.json");
        }

        if (!string.IsNullOrWhiteSpace(input.HooksDirectory) && Directory.Exists(input.HooksDirectory))
        {
            var script = Path.GetFullPath(Path.Combine(input.HooksDirectory, "pylon-hook.ps1"));
            if (SafetyScanFiles.IsContained(input.HooksDirectory, script) && (File.Exists(script) || SafetyScanFiles.IsLink(script)))
            {
                AddReady(list, seen, script, isDirectory: false, SafetyScanRules.ScopeHook, "Pylon", "pylon/hooks/pylon-hook.ps1", input.HooksDirectory);
            }
        }

        return list;
    }

    private static void ScanDirectory(
        SafetyScanTarget target,
        List<SafetyScanDraft> findings,
        HashSet<string> seenFiles,
        HashSet<string> seenDirs,
        ref int fileCount,
        ref bool truncated)
    {
        var lexical = Path.GetFullPath(target.Path);
        var boundary = lexical;
        if (SafetyScanFiles.IsLink(lexical))
        {
            var parent = Path.GetDirectoryName(lexical);
            var destination = parent is null ? null : SafetyScanFiles.LinkDestination(parent, lexical);
            if (destination is null || parent is null || !SafetyScanFiles.IsContained(parent, destination))
            {
                Add(findings, lexical, "escape", SafetyScanRules.SymlinkEscape, SafetyScanRules.Medium, 1, target, "");
                return;
            }

            boundary = destination;
        }
        else if (!Directory.Exists(lexical))
        {
            return;
        }

        Walk(boundary, boundary, "", 0, target, findings, seenFiles, seenDirs, ref fileCount, ref truncated);
    }

    private static void Walk(
        string boundary,
        string directory,
        string relative,
        int depth,
        SafetyScanTarget target,
        List<SafetyScanDraft> findings,
        HashSet<string> seenFiles,
        HashSet<string> seenDirs,
        ref int fileCount,
        ref bool truncated)
    {
        if (!seenDirs.Add(SafetyScanFiles.Normalize(directory)))
        {
            return;
        }

        if (depth > SafetyScanFiles.MaxDepth)
        {
            truncated = true;
            return;
        }

        IReadOnlyList<string> children;
        try
        {
            children = Directory.EnumerateFileSystemEntries(directory)
                .OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        foreach (var child in children)
        {
            if (fileCount >= SafetyScanFiles.MaxFiles)
            {
                truncated = true;
                return;
            }

            KeepMostSevere(findings, ref truncated);

            var name = Path.GetFileName(child);
            if (name is "." or "..")
            {
                continue;
            }

            var rel = string.IsNullOrEmpty(relative) ? name : relative + "/" + name;
            if (SafetyScanFiles.IsLink(child))
            {
                var destination = SafetyScanFiles.LinkDestination(boundary, child);
                if (destination is null || !SafetyScanFiles.IsContained(boundary, destination))
                {
                    Add(findings, child, "escape", SafetyScanRules.SymlinkEscape, SafetyScanRules.Medium, 1, target, rel);
                    continue;
                }

                if (IsDirectory(destination))
                {
                    if (SafetyScanFiles.IsSkippedDirectory(name))
                    {
                        continue;
                    }

                    if (depth + 1 > SafetyScanFiles.MaxDepth)
                    {
                        truncated = true;
                        continue;
                    }

                    Walk(boundary, destination, rel, depth + 1, target, findings, seenFiles, seenDirs, ref fileCount, ref truncated);
                    continue;
                }

                ConsiderFile(boundary, child, rel, target, findings, seenFiles, ref fileCount, ref truncated);
                continue;
            }

            if (IsDirectory(child))
            {
                if (SafetyScanFiles.IsSkippedDirectory(name))
                {
                    continue;
                }

                if (depth + 1 > SafetyScanFiles.MaxDepth)
                {
                    truncated = true;
                    continue;
                }

                Walk(boundary, child, rel, depth + 1, target, findings, seenFiles, seenDirs, ref fileCount, ref truncated);
                continue;
            }

            ConsiderFile(boundary, child, rel, target, findings, seenFiles, ref fileCount, ref truncated);
        }
    }

    private static void ConsiderFile(
        string boundary,
        string lexicalPath,
        string relative,
        SafetyScanTarget target,
        List<SafetyScanDraft> findings,
        HashSet<string> seenFiles,
        ref int fileCount,
        ref bool truncated)
    {
        var name = Path.GetFileName(lexicalPath);
        if (!SafetyScanFiles.IsScanTextName(name) && !SafetyScanRules.IsSecretFileName(name))
        {
            return;
        }

        var opened = SafetyScanFiles.OpenInside(
            boundary,
            lexicalPath,
            target.SectionsOnly ? SafetyScanFiles.MaxClaudeStateBytes : SafetyScanFiles.MaxFileBytes);
        switch (opened.Kind)
        {
            case SafetyScanOpenKind.Escape:
                Add(findings, lexicalPath, "escape", SafetyScanRules.SymlinkEscape, SafetyScanRules.Medium, 1, target, relative);
                return;
            case SafetyScanOpenKind.TooLarge:
                Add(findings, lexicalPath, "large", SafetyScanRules.FileTooLarge, SafetyScanRules.Low, 1, target, relative);
                return;
            case SafetyScanOpenKind.SecretName:
                Add(findings, lexicalPath, "name", SafetyScanRules.CredentialFile, SafetyScanRules.High, 1, target, relative);
                return;
            case SafetyScanOpenKind.NotText:
                // Listed once, under the first name that reaches it, and not counted as a file that was read.
                if (string.IsNullOrEmpty(opened.RealPath) || !seenFiles.Add(SafetyScanFiles.Normalize(opened.RealPath)))
                {
                    return;
                }

                Add(findings, opened.RealPath, opened.ContentStamp, SafetyScanRules.UnreadableFile, SafetyScanRules.Medium, 1, target, relative);
                return;
            case SafetyScanOpenKind.Read:
                if (string.IsNullOrEmpty(opened.RealPath) || !seenFiles.Add(SafetyScanFiles.Normalize(opened.RealPath)))
                {
                    return;
                }

                var text = opened.Text ?? "";
                IReadOnlyList<SafetyScanHit> found;
                bool cut;
                if (!target.SectionsOnly)
                {
                    found = SafetyScanRules.Inspect(text, LooksLikeMcp(lexicalPath, text), out cut);
                }
                else if (!TryInspectSections(lexicalPath, text, out found, out cut))
                {
                    // Not a JSON object, so there is no section to pick out and no reason left for the
                    // larger cap. The file is then treated like any other: read whole when it is small
                    // enough, and listed as too large when it is not.
                    if (opened.ByteCount > SafetyScanFiles.MaxFileBytes)
                    {
                        Add(findings, lexicalPath, "large", SafetyScanRules.FileTooLarge, SafetyScanRules.Low, 1, target, relative);
                        return;
                    }

                    found = SafetyScanRules.Inspect(text, LooksLikeMcp(lexicalPath, text), out cut);
                }

                fileCount++;
                if (cut || found.Count > MaxHitsPerFile)
                {
                    // Some of this file's hits are left out, here or by the rules, so the card must not read as complete.
                    truncated = true;
                }

                var hits = found
                    .OrderBy(hit => SafetyScanRules.SeverityRank(hit.Severity))
                    .Take(MaxHitsPerFile);
                foreach (var hit in hits)
                {
                    Add(findings, opened.RealPath, opened.ContentStamp, hit.Rule, hit.Severity, hit.Line, target, relative, hit.KeyName);
                }

                return;
            default:
                return;
        }
    }

    /// <summary>
    /// Hits of a file that is read by section, each with its line in the whole file.
    /// False when the file is not a JSON object.
    /// </summary>
    private static bool TryInspectSections(string path, string text, out IReadOnlyList<SafetyScanHit> hits, out bool cut)
    {
        hits = [];
        cut = false;
        if (!SafetyScanSections.TryFind(text, out var sections))
        {
            return false;
        }

        var all = new List<SafetyScanHit>();
        var seen = new HashSet<(string Rule, int Line)>();
        foreach (var section in sections)
        {
            var found = SafetyScanRules.Inspect(section.Text, LooksLikeMcp(path, section.Text), out var sectionCut);
            cut |= sectionCut;
            foreach (var hit in found)
            {
                // In a file written on one line, two sections share a line number.
                var line = section.Line + hit.Line - 1;
                if (seen.Add((hit.Rule, line)))
                {
                    all.Add(hit with { Line = line });
                }
            }

            if (all.Count > MaxHitsPerFile * 4)
            {
                // More than the file may keep anyway. The least severe go first, as everywhere else.
                all = all.OrderBy(hit => SafetyScanRules.SeverityRank(hit.Severity)).Take(MaxHitsPerFile).ToList();
                seen = all.Select(hit => (hit.Rule, hit.Line)).ToHashSet();
                cut = true;
            }
        }

        hits = all;
        return true;
    }

    /// <summary>
    /// A full list does not end the walk, because a file further on can hold something worse.
    /// The least severe drafts are let go instead. The number of files read still ends the walk.
    /// The list is cut back a block at a time, so it is not sorted again for every draft.
    /// </summary>
    private static void KeepMostSevere(List<SafetyScanDraft> findings, ref bool truncated)
    {
        var keep = SafetyScanSchema.MaxFindings * 2;
        if (findings.Count <= keep + SafetyScanSchema.MaxFindings)
        {
            return;
        }

        var kept = findings
            .OrderBy(draft => SafetyScanRules.SeverityRank(draft.Severity))
            .Take(keep)
            .ToList();
        findings.Clear();
        findings.AddRange(kept);
        truncated = true;
    }

    private static void Add(
        List<SafetyScanDraft> findings,
        string realPath,
        string stamp,
        string rule,
        string severity,
        int line,
        SafetyScanTarget target,
        string relative,
        string? keyName = null)
    {
        findings.Add(new SafetyScanDraft(
            realPath,
            stamp,
            rule,
            severity,
            line,
            target.Scope,
            target.ScopeName,
            target.Label,
            relative,
            keyName));
    }

    private static bool LooksLikeMcp(string path, string text)
    {
        var name = Path.GetFileName(path);
        if (name.Contains("mcp", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return text.Contains("mcpServers", StringComparison.OrdinalIgnoreCase)
            || text.Contains("mcp_servers", StringComparison.OrdinalIgnoreCase)
            || text.Contains("[mcp_servers]", StringComparison.OrdinalIgnoreCase)
            || text.Contains("\"mcp\"", StringComparison.Ordinal);
    }

    private static bool IsDirectory(string path)
    {
        try
        {
            return Directory.Exists(path) && !File.Exists(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void AddFile(
        List<SafetyScanTarget> list,
        HashSet<string> seen,
        string root,
        string relative,
        string scope,
        string scopeName,
        string label,
        bool sectionsOnly = false)
    {
        var path = Path.GetFullPath(Path.Combine(root, relative));
        if (!SafetyScanFiles.IsContained(root, path))
        {
            return;
        }

        if (!File.Exists(path) && !SafetyScanFiles.IsLink(path))
        {
            return;
        }

        var parent = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(parent))
        {
            return;
        }

        AddReady(list, seen, path, isDirectory: false, scope, scopeName, label, parent, sectionsOnly);
    }

    private static void AddDirectory(
        List<SafetyScanTarget> list,
        HashSet<string> seen,
        string root,
        string relative,
        string scope,
        string scopeName,
        string label)
    {
        var path = Path.GetFullPath(Path.Combine(root, relative));
        if (!SafetyScanFiles.IsContained(root, path))
        {
            return;
        }

        if (!Directory.Exists(path) && !SafetyScanFiles.IsLink(path))
        {
            return;
        }

        AddReady(list, seen, path, isDirectory: true, scope, scopeName, label, path);
    }

    private static void AddReady(
        List<SafetyScanTarget> list,
        HashSet<string> seen,
        string path,
        bool isDirectory,
        string scope,
        string scopeName,
        string label,
        string boundary,
        bool sectionsOnly = false)
    {
        var full = SafetyScanFiles.Normalize(path);
        if (!seen.Add(full))
        {
            return;
        }

        list.Add(new SafetyScanTarget(scope, scopeName, label, full, isDirectory, SafetyScanFiles.Normalize(boundary), sectionsOnly));
    }
}
