using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Pylon.Core.Domain;
using Pylon.Core.Services;
using Pylon.Core.Workers;
using Xunit;

namespace Pylon.Tests;

public sealed class PylonWorkAndPluginTests
{
    private static readonly JsonSerializerOptions ApiJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    [Fact]
    public void WorkFolderNaming_ValidatesAsciiAndAutoGeneratesTimestampWhenBlank()
    {
        var fixedNow = new DateTimeOffset(2026, 12, 8, 9, 15, 30, 123, TimeSpan.FromHours(9));

        var blank = PylonPaths.ValidateOrGenerateWorkFolderName("   ", fixedNow);
        Assert.True(blank.IsValid);
        Assert.Equal("20261208091530123", blank.FolderName);
        Assert.Null(blank.ErrorMessage);

        var valid = PylonPaths.ValidateOrGenerateWorkFolderName("login-fix_v2");
        Assert.True(valid.IsValid);
        Assert.Equal("login-fix_v2", valid.FolderName);

        var korean = PylonPaths.ValidateOrGenerateWorkFolderName("로그인수정");
        Assert.False(korean.IsValid);
        Assert.Contains("영문", korean.ErrorMessage);

        var withSpace = PylonPaths.ValidateOrGenerateWorkFolderName("login fix");
        Assert.False(withSpace.IsValid);

        var withSlash = PylonPaths.ValidateOrGenerateWorkFolderName("feat/login");
        Assert.False(withSlash.IsValid);

        var reserved = PylonPaths.ValidateOrGenerateWorkFolderName("CON");
        Assert.False(reserved.IsValid);
    }

    [Fact]
    public void BuildDefaultWorktreePath_PlacesWorktreeUnderPylonWorksFolder()
    {
        var tempWorks = Path.Combine(Path.GetTempPath(), $"pylon-works-{Guid.NewGuid():N}");
        var path = PylonPaths.BuildDefaultWorktreePath("login-fix", "BackendApi", "feat/oauth", tempWorks);

        Assert.Equal(Path.Combine(tempWorks, "login-fix", "backendapi", "feat-oauth"), path);
    }

    [Fact]
    public void AddWork_RejectsKoreanFolderName_AndPersistsValidFolderName()
    {
        var state = new WorkspaceStateService(new FakeGitService(), SampleWorkspaceSeed.Create());

        Assert.Throws<ArgumentException>(() => state.AddWork(new WorkCreateRequest(
            Title: "로그인 버그 수정",
            FolderName: "로그인폴더")));

        var created = state.AddWork(new WorkCreateRequest(
            Title: "로그인 버그 수정",
            FolderName: "login-bugfix"));
        Assert.Equal("login-bugfix", created.FolderName);
        Assert.Equal("login-bugfix", created.EffectiveFolderName);

        var autoFolder = state.AddWork(new WorkCreateRequest(
            Title: "자동 폴더 작업",
            FolderName: ""));
        Assert.Matches(@"^\d{17}$", autoFolder.FolderName!);
    }

    [Fact]
    public void PluginInstaller_InstallsChecksAndUninstallsClaudeCodexAgyIdempotently()
    {
        var tempHome = Path.Combine(Path.GetTempPath(), $"pylon-home-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempHome);

        try
        {
            // Seed existing Claude setting and Antigravity hooks.json to verify non-destructive merge
            var claudeDir = Path.Combine(tempHome, ".claude");
            Directory.CreateDirectory(claudeDir);
            File.WriteAllText(Path.Combine(claudeDir, "settings.json"), "{\"theme\":\"dark\"}\n", Encoding.UTF8);

            var agyConfigDir = Path.Combine(tempHome, ".gemini", "config");
            Directory.CreateDirectory(agyConfigDir);
            File.WriteAllText(Path.Combine(agyConfigDir, "hooks.json"), "{\"other-hook\":{\"Stop\":[]}}\n", Encoding.UTF8);

            var installer = new PylonPluginInstallerService(tempHome);
            var results = installer.Install("all");

            Assert.Equal(4, results.Count);
            Assert.All(results, r => Assert.True(r.Succeeded));
            Assert.True(File.Exists(installer.HookScriptPath));

            var claudeJson = File.ReadAllText(installer.ClaudeSettingsPath, Encoding.UTF8);
            Assert.Contains("\"theme\": \"dark\"", claudeJson);
            Assert.Contains("SessionStart", claudeJson);
            Assert.Contains("pylon-hook.ps1", claudeJson);

            var codexToml = File.ReadAllText(installer.CodexConfigPath, Encoding.UTF8);
            Assert.Contains("pylon-hook.ps1", codexToml);
            Assert.Contains("turn_complete", codexToml);

            var agyJson = File.ReadAllText(installer.AgyHookConfigPath, Encoding.UTF8);
            Assert.Contains("\"other-hook\"", agyJson);
            Assert.Contains("\"pylon\"", agyJson);
            Assert.Contains("\"PreInvocation\"", agyJson);
            Assert.Contains("pylon-hook.ps1", agyJson);

            var grokJson = File.ReadAllText(installer.GrokHookConfigPath, Encoding.UTF8);
            Assert.Contains("\"SessionStart\"", grokJson);
            Assert.Contains("\"UserPromptSubmit\"", grokJson);
            Assert.Contains("\"Notification\"", grokJson);
            Assert.Contains("\"PostToolUse\"", grokJson);
            Assert.Contains("\"PostToolUseFailure\"", grokJson);
            Assert.Contains("\"Stop\"", grokJson);
            Assert.Contains("\"StopFailure\"", grokJson);
            Assert.Contains("\"StopCancelled\"", grokJson);
            Assert.Contains("\"SessionEnd\"", grokJson);
            Assert.Contains("pylon-hook.ps1", grokJson);
            Assert.DoesNotContain("\"async\"", grokJson);

            var statuses = installer.GetStatus();
            Assert.All(statuses, s => Assert.True(s.IsInstalled));

            // Uninstall all cleanly (while preserving other-hook in ~/.gemini/config/hooks.json)
            var removed = installer.Uninstall("all");
            Assert.All(removed, r => Assert.True(r.Succeeded));
            Assert.All(installer.GetStatus(), s => Assert.False(s.IsInstalled));
            var agyAfterUninstall = File.ReadAllText(installer.AgyHookConfigPath, Encoding.UTF8);
            Assert.Contains("\"other-hook\"", agyAfterUninstall);
            Assert.DoesNotContain("\"pylon\"", agyAfterUninstall);
            Assert.False(File.Exists(installer.GrokHookConfigPath));
        }
        finally
        {
            if (Directory.Exists(tempHome))
            {
                Directory.Delete(tempHome, recursive: true);
            }
        }
    }

    [Fact]
    public void PluginInstaller_CodexInsertsNotifyBeforeFirstTableHeaderAndRejectsDuplicateRootNotify()
    {
        var tempHome = Path.Combine(Path.GetTempPath(), $"pylon-codex-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempHome);

        try
        {
            var codexDir = Path.Combine(tempHome, ".codex");
            Directory.CreateDirectory(codexDir);
            var configPath = Path.Combine(codexDir, "config.toml");

            File.WriteAllText(configPath, """
model = "gpt-5.6-sol"
service_tier = "default"
[projects.'c:\users\dm']
trust_level = "trusted"

[hooks.state.'test']
enabled = true
""", Encoding.UTF8);

            var installer = new PylonPluginInstallerService(tempHome);
            var installResult = Assert.Single(installer.Install("codex"));
            Assert.True(installResult.Succeeded);

            var installedToml = File.ReadAllText(configPath, Encoding.UTF8);
            var notifyIdx = installedToml.IndexOf("notify = [", StringComparison.Ordinal);
            var firstTableIdx = installedToml.IndexOf("[projects.", StringComparison.Ordinal);
            Assert.True(notifyIdx > 0, "notify should be inserted after existing root keys");
            Assert.True(notifyIdx < firstTableIdx, "notify must be placed before the first TOML [table] header");

            // Re-installing should remain idempotent and keep notify at root
            var reinstallResult = Assert.Single(installer.Install("codex"));
            Assert.True(reinstallResult.Succeeded);
            var reinstalledToml = File.ReadAllText(configPath, Encoding.UTF8);
            Assert.Equal(installedToml, reinstalledToml);

            // Uninstalling removes the managed block cleanly while keeping root keys and tables
            var uninstallResult = Assert.Single(installer.Uninstall("codex"));
            Assert.True(uninstallResult.Succeeded);
            var afterUninstall = File.ReadAllText(configPath, Encoding.UTF8);
            Assert.DoesNotContain("pylon-managed hook", afterUninstall);
            Assert.Contains("model = \"gpt-5.6-sol\"", afterUninstall);
            Assert.Contains("[projects.'c:\\users\\dm']", afterUninstall);
            Assert.Contains("[hooks.state.'test']", afterUninstall);

            // If another tool already defined a root-level notify, Install("codex") refuses instead of producing duplicate keys
            var conflictingToml = """
model = "gpt-5.6-sol"
notify = ["powershell.exe", "-File", "other-hook.ps1"]

[projects.'c:\users\dm']
trust_level = "trusted"
""";
            File.WriteAllText(configPath, conflictingToml, Encoding.UTF8);

            var conflictResult = Assert.Single(installer.Install("codex"));
            Assert.False(conflictResult.Succeeded);
            Assert.Equal(conflictingToml, File.ReadAllText(configPath, Encoding.UTF8));
        }
        finally
        {
            if (Directory.Exists(tempHome))
            {
                Directory.Delete(tempHome, recursive: true);
            }
        }
    }

    [Fact]
    public void PluginInstaller_UninstallHooksIfNoSiblingInstalled_RespectsSiblingPackage()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pylon-uninst-{Guid.NewGuid():N}");
        var tempHome = Path.Combine(tempRoot, "home");
        var tempLocalAppData = Path.Combine(tempRoot, "localappdata");
        Directory.CreateDirectory(tempHome);
        Directory.CreateDirectory(tempLocalAppData);

        try
        {
            var installer = new PylonPluginInstallerService(tempHome);
            Assert.All(installer.Install("all"), r => Assert.True(r.Succeeded));
            Assert.True(File.Exists(installer.HookScriptPath));

            // Create sibling CLI exe: uninstalling App must keep hooks intact
            var cliCurrentDir = Path.Combine(tempLocalAppData, PylonUpdateChannels.CliPackId, "current");
            Directory.CreateDirectory(cliCurrentDir);
            var cliExePath = Path.Combine(cliCurrentDir, "pylon.exe");
            File.WriteAllText(cliExePath, string.Empty, Encoding.UTF8);

            var cleanedWithSibling = PylonPluginInstallerService.UninstallHooksIfNoSiblingInstalled(
                PylonUpdateChannels.AppPackId,
                localAppDataOverride: tempLocalAppData,
                userProfileOverride: tempHome);
            Assert.False(cleanedWithSibling);
            Assert.All(installer.GetStatus(), s => Assert.True(s.IsInstalled));
            Assert.True(File.Exists(installer.HookScriptPath));

            // Remove sibling CLI exe: uninstalling App now removes all hooks and the hook script
            File.Delete(cliExePath);

            var cleanedWithoutSibling = PylonPluginInstallerService.UninstallHooksIfNoSiblingInstalled(
                PylonUpdateChannels.AppPackId,
                localAppDataOverride: tempLocalAppData,
                userProfileOverride: tempHome);
            Assert.True(cleanedWithoutSibling);
            Assert.All(installer.GetStatus(), s => Assert.False(s.IsInstalled));
            Assert.False(File.Exists(installer.HookScriptPath));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void PluginInstaller_InstallAndUninstall_CleansUpLegacyGroveHooks()
    {
        var tempHome = Path.Combine(Path.GetTempPath(), $"pylon-legacy-grove-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempHome);

        try
        {
            var claudeDir = Path.Combine(tempHome, ".claude");
            Directory.CreateDirectory(claudeDir);
            var claudeSeed = """
{
  "hooks": {
    "SessionStart": [
      { "hooks": [{ "type": "command", "command": "powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"C:\\Users\\dm\\.grove\\hooks\\grove-hook.ps1\" -Agent claude -Event session_start" }] },
      { "hooks": [{ "type": "command", "command": "other-tool.exe" }] }
    ],
    "UserPromptSubmit": [
      { "hooks": [{ "type": "command", "command": "powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"C:\\Users\\dm\\.grove\\hooks\\grove-hook.ps1\" -Agent claude -Event prompt_submit" }] }
    ],
    "Notification": [
      { "hooks": [{ "type": "command", "command": "powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"C:\\Users\\dm\\.grove\\hooks\\grove-hook.ps1\" -Agent claude -Event notification" }] }
    ],
    "Stop": [
      { "hooks": [{ "type": "command", "command": "powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"C:\\Users\\dm\\.grove\\hooks\\grove-hook.ps1\" -Agent claude -Event stop" }] }
    ]
  }
}
""";
            File.WriteAllText(Path.Combine(claudeDir, "settings.json"), claudeSeed, Encoding.UTF8);

            var codexDir = Path.Combine(tempHome, ".codex");
            Directory.CreateDirectory(codexDir);
            var codexSeed = """
model = "gpt-5.6-sol"

# >>> grove-managed hook >>>
notify = ["powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", "C:\\Users\\dm\\.grove\\hooks\\grove-hook.ps1", "-Agent", "codex", "-Event", "turn_complete"]
# <<< grove-managed hook <<<

[projects.'c:\users\dm']
trust_level = "trusted"
""";
            File.WriteAllText(Path.Combine(codexDir, "config.toml"), codexSeed, Encoding.UTF8);

            var agyConfigDir = Path.Combine(tempHome, ".gemini", "config");
            Directory.CreateDirectory(agyConfigDir);
            var agySeed = """
{
  "other-hook": { "Stop": [] },
  "grove": {
    "SessionStart": [{ "type": "command", "command": "powershell.exe -File \"C:\\Users\\dm\\.grove\\hooks\\grove-hook.ps1\" -Agent agy -Event session_start" }],
    "Stop": [{ "type": "command", "command": "powershell.exe -File \"C:\\Users\\dm\\.grove\\hooks\\grove-hook.ps1\" -Agent agy -Event stop" }]
  }
}
""";
            File.WriteAllText(Path.Combine(agyConfigDir, "hooks.json"), agySeed, Encoding.UTF8);

            var installer = new PylonPluginInstallerService(tempHome);

            // Legacy Grove hooks should not count as Pylon being installed
            Assert.All(installer.GetStatus(), s => Assert.False(s.IsInstalled));

            // Install("all") replaces legacy Grove entries across all three agents
            var installResults = installer.Install("all");
            Assert.All(installResults, r => Assert.True(r.Succeeded, r.Message));

            var claudeAfterInstall = File.ReadAllText(installer.ClaudeSettingsPath, Encoding.UTF8);
            Assert.DoesNotContain("grove-hook.ps1", claudeAfterInstall);
            Assert.Contains("pylon-hook.ps1", claudeAfterInstall);
            Assert.Contains("\"PostToolUse\"", claudeAfterInstall);
            Assert.Contains("\"PostToolUseFailure\"", claudeAfterInstall);
            Assert.Contains("-Event tool_resume", claudeAfterInstall);
            Assert.Contains("\"async\": true", claudeAfterInstall);
            Assert.Contains("other-tool.exe", claudeAfterInstall);

            var codexAfterInstall = File.ReadAllText(installer.CodexConfigPath, Encoding.UTF8);
            Assert.DoesNotContain("grove-hook.ps1", codexAfterInstall);
            Assert.DoesNotContain("grove-managed hook", codexAfterInstall);
            Assert.Contains("pylon-hook.ps1", codexAfterInstall);
            Assert.Contains("pylon-managed hook", codexAfterInstall);

            var agyAfterInstall = File.ReadAllText(installer.AgyHookConfigPath, Encoding.UTF8);
            Assert.DoesNotContain("grove-hook.ps1", agyAfterInstall);
            Assert.DoesNotContain("\"grove\"", agyAfterInstall);
            Assert.Contains("\"pylon\"", agyAfterInstall);
            Assert.Contains("\"other-hook\"", agyAfterInstall);

            // Re-seed legacy Grove entries and verify Uninstall("all") also cleans them up
            File.WriteAllText(installer.ClaudeSettingsPath, claudeSeed, Encoding.UTF8);
            File.WriteAllText(installer.CodexConfigPath, codexSeed, Encoding.UTF8);
            File.WriteAllText(installer.AgyHookConfigPath, agySeed, Encoding.UTF8);

            var uninstallResults = installer.Uninstall("all");
            Assert.All(uninstallResults, r => Assert.True(r.Succeeded, r.Message));
            Assert.DoesNotContain("grove-hook.ps1", File.ReadAllText(installer.ClaudeSettingsPath, Encoding.UTF8));
            Assert.Contains("other-tool.exe", File.ReadAllText(installer.ClaudeSettingsPath, Encoding.UTF8));
            Assert.DoesNotContain("grove-hook.ps1", File.ReadAllText(installer.CodexConfigPath, Encoding.UTF8));
            Assert.DoesNotContain("\"grove\"", File.ReadAllText(installer.AgyHookConfigPath, Encoding.UTF8));
            Assert.Contains("\"other-hook\"", File.ReadAllText(installer.AgyHookConfigPath, Encoding.UTF8));
        }
        finally
        {
            if (Directory.Exists(tempHome))
            {
                Directory.Delete(tempHome, recursive: true);
            }
        }
    }

    [Fact]
    public void AgentHooks_TracksStatusSessionAndSharesContextAcrossDifferentAgentsOnSameWorktree()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pylon-ctx-{Guid.NewGuid():N}");
        var contextsDir = Path.Combine(tempRoot, "contexts");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var state = new WorkspaceStateService(new FakeGitService(), SampleWorkspaceSeed.Create());
            var work = state.AddWork(new WorkCreateRequest("인증 리팩토링", FolderName: "auth-refactor"));
            var project = state.GetAllProjects().First();
            var wt = state.AddWorktree(new WorktreeCreateRequest(
                project.Id,
                "auth-wt",
                "feat/auth",
                Purpose: "JWT 갱신 로직 정리",
                WorkId: work.Id,
                Path: Path.Combine(tempRoot, "wt-auth")));

            // Create a mock Claude JSONL transcript
            var transcriptPath = Path.Combine(tempRoot, "claude-session.jsonl");
            File.WriteAllLines(transcriptPath,
            [
                "{\"role\":\"user\",\"content\":\"JWT 토큰 만료 시 자동 재발급 버그를 고쳐줘\"}",
                "{\"role\":\"assistant\",\"content\":\"RefreshTokenService의 만료 비교 조건을 UTC 기준으로 수정했고 단위 테스트를 추가했습니다.\"}"
            ], Encoding.UTF8);

            var contextService = new WorktreeContextService(contextsDir);
            var hooks = new AgentHookProcessor(state, contextService);

            // 1. Claude prompt_submit -> Running
            var r1 = hooks.Handle(new AgentHookEventRequest(
                Event: "prompt_submit",
                AgentType: "claude",
                WorktreeId: wt.Id,
                SessionId: "claude-sess-001",
                TranscriptPath: transcriptPath));
            Assert.Equal(WorktreeRunStatus.Running, state.GetWorktree(wt.Id)!.RunStatus);

            // 2. Claude notification -> Waiting
            var r2 = hooks.Handle(new AgentHookEventRequest(
                Event: "notification",
                AgentType: "claude",
                WorktreeId: wt.Id,
                SessionId: "claude-sess-001"));
            Assert.Equal(WorktreeRunStatus.Waiting, state.GetWorktree(wt.Id)!.RunStatus);

            // 3. Claude stop -> Completed + context file saved under ~/.pylon/contexts/
            var stopBody = hooks.Handle(new AgentHookEventRequest(
                Event: "stop",
                AgentType: "claude",
                WorktreeId: wt.Id,
                SessionId: "claude-sess-001",
                TranscriptPath: transcriptPath));
            Assert.NotNull(stopBody);
            Assert.True(stopBody!.Matched);
            Assert.Equal(WorktreeRunStatus.Completed, stopBody.Status);
            Assert.True(File.Exists(stopBody.ContextFilePath));

            // 4. Resume same Claude session -> 0 injected context
            var resumeBody = hooks.Handle(new AgentHookEventRequest(
                Event: "session_start",
                AgentType: "claude",
                WorktreeId: wt.Id,
                SessionId: "claude-sess-001",
                IsResume: true));
            Assert.Null(resumeBody!.AdditionalContext);

            // 5. Switch to Codex (new session on same worktree) -> receives Claude's handoff context!
            var switchBody = hooks.Handle(new AgentHookEventRequest(
                Event: "session_start",
                AgentType: "codex",
                WorktreeId: wt.Id,
                SessionId: "codex-thread-999",
                IsResume: false));
            Assert.NotNull(switchBody!.AdditionalContext);
            // The injection is pointers, not an excerpt: the file it names holds the previous work,
            // and the agent's own conversation log is offered for the full history.
            Assert.Contains(stopBody.ContextFilePath!, switchBody.AdditionalContext);
            Assert.Contains(transcriptPath, switchBody.AdditionalContext);
            Assert.DoesNotContain("RefreshTokenService", switchBody.AdditionalContext);
            var handoffFile = File.ReadAllText(stopBody.ContextFilePath!);
            Assert.Contains("JWT 토큰 만료", handoffFile);
            Assert.Contains("RefreshTokenService", handoffFile);
            // Codex has no conversation yet: Claude's stays the resume target until Codex is prompted.
            Assert.Equal("claude-sess-001", state.GetWorktree(wt.Id)!.RunSessionId);
            Assert.Equal(AgentType.Claude, state.GetWorktree(wt.Id)!.RunAgentType);

            var rCodexPrompt = hooks.Handle(new AgentHookEventRequest(
                Event: "prompt_submit",
                AgentType: "codex",
                WorktreeId: wt.Id,
                SessionId: "codex-thread-999"));
            Assert.Equal("codex-thread-999", state.GetWorktree(wt.Id)!.RunSessionId);
            Assert.Equal(AgentType.Codex, state.GetWorktree(wt.Id)!.RunAgentType);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task AgentHooks_MatchesRawProjectRootCwd_AndTogglesSidebarStatusIndicator()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pylon-proj-hook-{Guid.NewGuid():N}");
        var projDir = Path.Combine(tempRoot, "MyApi");
        var contextsDir = Path.Combine(tempRoot, "contexts");
        Directory.CreateDirectory(projDir);

        try
        {
            var state = new WorkspaceStateService(new FakeGitService(), SampleWorkspaceSeed.Create());
            var proj = await state.RegisterLocalProjectAsync(projDir, activeWorkId: null);
            Assert.Equal(WorktreeRunStatus.Idle, proj.RunStatus);
            Assert.False(proj.ShowAgentStatusIndicator);

            var hooks = new AgentHookProcessor(state, new WorktreeContextService(contextsDir));

            // Prompt submit from a subdirectory of the raw project -> Running (indicator visible)
            var subDir = Path.Combine(projDir, "src");
            Directory.CreateDirectory(subDir);
            var runBody = hooks.Handle(new AgentHookEventRequest(
                Event: "prompt_submit",
                AgentType: "claude",
                Cwd: subDir,
                SessionId: "proj-sess-1"));
            Assert.True(runBody!.Matched);
            Assert.Equal(proj.Id, runBody.ProjectId);

            var runningProj = state.GetProject(proj.Id)!;
            Assert.Equal(WorktreeRunStatus.Running, runningProj.RunStatus);
            Assert.True(runningProj.ShowAgentStatusIndicator);
            Assert.Contains("claude", runningProj.AgentStatusTooltip, StringComparison.OrdinalIgnoreCase);

            // Notification -> Waiting
            hooks.Handle(new AgentHookEventRequest(
                Event: "notification",
                AgentType: "claude",
                Cwd: projDir,
                SessionId: "proj-sess-1"));
            Assert.Equal(WorktreeRunStatus.Waiting, state.GetProject(proj.Id)!.RunStatus);

            // Stop -> Completed
            hooks.Handle(new AgentHookEventRequest(
                Event: "stop",
                AgentType: "claude",
                Cwd: projDir,
                SessionId: "proj-sess-1",
                Summary: "API 엔드포인트 정리 완료"));
            Assert.Equal(WorktreeRunStatus.Completed, state.GetProject(proj.Id)!.RunStatus);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void SettingsPopup_InstallsPlugins_RestartsTerminals_AndTracksActiveTabContextUsage()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pylon-settings-{Guid.NewGuid():N}");
        var tempHome = Path.Combine(tempRoot, "home");
        var contextsDir = Path.Combine(tempRoot, "contexts");
        var wtDir = Path.Combine(tempRoot, "wt-1");
        Directory.CreateDirectory(tempHome);
        Directory.CreateDirectory(wtDir);

        try
        {
            var transcriptPath = Path.Combine(tempRoot, "claude.jsonl");
            File.WriteAllLines(transcriptPath,
            [
                "{\"message\":{\"role\":\"assistant\",\"usage\":{\"input_tokens\":12000,\"cache_read_input_tokens\":30000,\"output_tokens\":1500}}}"
            ], Encoding.UTF8);

            var git = new FakeGitService();
            var state = new WorkspaceStateService(git, SampleWorkspaceSeed.Create());
            var work = state.AddWork(new WorkCreateRequest("설정 테스트", FolderName: "settings-test"));
            var project = state.GetAllProjects().First();
            var wt = state.AddWorktree(new WorktreeCreateRequest(project.Id, "wt-settings", "feat/settings", WorkId: work.Id, Path: wtDir));

            var contextService = new WorktreeContextService(contextsDir);
            var installer = new PylonPluginInstallerService(tempHome);
            var sessionFactory = new FakePowerShellSessionFactory();
            var dispatcher = new ImmediateUiDispatcher();
            var api = new FakeLocalApiInfo();
            var sidebar = new Pylon.Core.ViewModels.Features.Sidebar.LeftSidebarViewModel(state, new FakeFolderPickerService());
            var workspace = new Pylon.Core.ViewModels.Features.Workspace.WorkspaceTabsViewModel(sessionFactory, dispatcher, new MarkdownRenderService(), api, new FileSystemService());
            var inspector = new Pylon.Core.ViewModels.Features.Inspector.RightInspectorViewModel(state, git, new FileSystemService(), new DiffService());
            var shell = new Pylon.Core.ViewModels.Shell.MainShellViewModel(
                state, api, dispatcher, sidebar, workspace, inspector,
                gitService: git,
                worktreeContextService: contextService,
                pluginInstaller: installer);
            shell.IsCliInstalled = _ => true;

            // 1. Open terminal on worktree -> initially no context usage
            shell.ResumeWorktreeInTerminal(wt.Id);
            Assert.False(shell.HasActiveTabContextUsage);
            Assert.Single(sessionFactory.CreatedSessions);

            // 2. Record usage from transcript -> bottom status bar updates automatically
            var usage = contextService.RecordUsageFromTranscript(wt.Id, AgentType.Claude, "sess-1", transcriptPath);
            Assert.NotNull(usage);
            Assert.Equal(42_000, usage!.ContextTokens);
            Assert.True(shell.HasActiveTabContextUsage);
            Assert.Contains("42k", shell.ActiveTabContextUsageText);
            Assert.Contains("21%", shell.ActiveTabContextUsageText);

            // 3. Open settings popup -> install plugins & restart open terminals
            shell.OpenSettingsCommand.Execute(null);
            Assert.True(shell.IsSettingsDialogOpen);
            Assert.Equal(3, shell.PluginStatuses.Count);
            Assert.Equal(3, shell.AgentUsageSummaries.Count);
            Assert.Contains(shell.AgentUsageSummaries, a => a.AgentType == AgentType.Claude && a.TurnCount == 1);

            shell.InstallPluginCommand.Execute("all");
            Assert.All(shell.PluginStatuses, s =>
            {
                Assert.True(s.IsInstalled);
                Assert.False(s.CanInstall);
                Assert.Equal("설치됨", s.InstallButtonText);
            });
            Assert.Equal(2, sessionFactory.CreatedSessions.Count);
            Assert.Contains("자동 재시작", shell.SettingsStatusMessage);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task RightInspector_FetchAndPull_ShowsBehindBadgeAndClearsAfterPull()
    {
        var fakeGit = new PullSyncFakeGitService();
        var state = new WorkspaceStateService(fakeGit, SampleWorkspaceSeed.Create());
        var project = state.GetAllProjects().First();
        var inspector = new Pylon.Core.ViewModels.Features.Inspector.RightInspectorViewModel(
            state, fakeGit, new FileSystemService(), new DiffService());

        await inspector.LoadProjectAsync(project);
        await inspector.FetchActiveTargetAsync();

        Assert.True(inspector.HasRemoteDifference);
        Assert.True(inspector.IsBehindRemote);
        Assert.Equal("↓3 ↑1", inspector.RemoteSyncBadgeText);
        Assert.Equal("풀 (↓3)", inspector.PullButtonLabel);
        Assert.Equal("↓3 ↑1", state.GetProject(project.Id)!.RemoteSyncBadgeText);
        Assert.True(state.GetProject(project.Id)!.HasRemoteDifference);

        await inspector.PullActiveTargetAsync();

        Assert.True(fakeGit.Pulled);
        Assert.Equal(0, inspector.RemoteBehindCount);
        Assert.Equal("풀", inspector.PullButtonLabel);
        Assert.Equal("↑1", state.GetProject(project.Id)!.RemoteSyncBadgeText);
        Assert.Contains("원격 풀 완료", inspector.SourceControlMessage);
    }

    [Fact]
    public async Task AgentQuotaService_ShowsOnlyInstalledClis_FetchesClaudeOAuth_CodexRpc_AndAgyJson()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pylon-quota-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            // Seed mock Claude ~/.claude/.credentials.json
            var credPath = Path.Combine(tempRoot, ".credentials.json");
            File.WriteAllText(credPath, "{\"claudeAiOauth\":{\"accessToken\":\"test-tok\",\"subscriptionType\":\"max\"}}", Encoding.UTF8);

            var futureIso = DateTimeOffset.UtcNow.AddHours(3).ToString("o");
            var futureUnix = DateTimeOffset.UtcNow.AddHours(4).ToUnixTimeSeconds();

            var claudeJson = $"{{\"five_hour\":{{\"utilization\":42.0,\"resets_at\":\"{futureIso}\"}},\"seven_day\":{{\"utilization\":19.0,\"resets_at\":\"{futureIso}\"}}}}";
            var codexRpcJson = $"{{\"jsonrpc\":\"2.0\",\"id\":2,\"result\":{{\"rateLimits\":{{\"planType\":\"pro\",\"primary\":{{\"usedPercent\":68.0,\"resetsAt\":{futureUnix}}},\"secondary\":{{\"usedPercent\":24.0,\"resetsAt\":{futureUnix}}}}}}}}}";
            var agyJson = "{\"plan\":\"Ultra\",\"five_hour\":{\"used_percentage\":85.0},\"seven_day\":{\"used_percentage\":30.0}}";

            // Only claude & codex installed -> agy hidden
            var quotaService = new AgentQuotaService(
                claudeCredentialsPathOverride: credPath,
                cliInstalledDetector: cmd => cmd is "claude" or "codex",
                claudeUsageFetcher: (tok, _) => Task.FromResult<string?>(tok == "test-tok" ? claudeJson : null),
                codexRpcRunner: _ => Task.FromResult<string?>(codexRpcJson),
                agyUsageRunner: _ => Task.FromResult<string?>(agyJson));

            var installedBefore = quotaService.GetInstalledAgentQuotas();
            Assert.Equal(2, installedBefore.Count);
            Assert.DoesNotContain(installedBefore, q => q.AgentType == AgentType.Agy);

            await quotaService.RefreshAllAsync(includeCliCommands: true);

            var claude = quotaService.GetInstalledAgentQuotas().Single(q => q.AgentType == AgentType.Claude);
            Assert.Equal("Max", claude.PlanName);
            Assert.Equal("42%", claude.FiveHour.PercentText);
            Assert.Equal("19%", claude.SevenDay.PercentText);
            Assert.Equal("normal", claude.HeadlineLevel);

            var codex = quotaService.GetInstalledAgentQuotas().Single(q => q.AgentType == AgentType.Codex);
            Assert.Equal("Pro", codex.PlanName);
            Assert.Equal("68%", codex.FiveHour.PercentText);
            Assert.Equal("warning", codex.FiveHour.Level);
            Assert.Equal("24%", codex.SevenDay.PercentText);

            // Verify real agy command.data.groups schema (Gemini Models + Claude and GPT models)
            var realAgyJson = """
            {"status":"SUCCESS","command":{"name":"usage","data":{"groups":[{"name":"Gemini Models","buckets":[{"window":"weekly","remaining_fraction":0.44,"reset_time":"2026-12-12T23:15:23Z"},{"window":"5h","remaining_fraction":0.45,"reset_time":"2026-12-08T05:25:35Z"}]},{"name":"Claude and GPT models","buckets":[{"window":"weekly","remaining_fraction":1.0,"reset_time":"1970-01-01T00:00:00Z"},{"window":"5h","remaining_fraction":1.0,"reset_time":"1970-01-01T00:00:00Z"}]}]}}}
            """;
            var (agy5h, agy7d, _, agyGroups) = AgentQuotaService.ParseAgyUsageOutputWithGroups(realAgyJson);
            Assert.Equal(2, agyGroups.Count);
            Assert.Equal("Gemini Models", agyGroups[0].GroupName);
            Assert.Equal("55%", agyGroups[0].FiveHour.PercentText);
            Assert.Equal("56%", agyGroups[0].SevenDay.PercentText);
            Assert.Equal("Claude and GPT models", agyGroups[1].GroupName);
            Assert.Equal("0%", agyGroups[1].FiveHour.PercentText);
            Assert.Equal(string.Empty, agyGroups[1].FiveHour.ResetCountdownText);
            Assert.Equal("55%", agy5h.PercentText);
            Assert.Equal("56%", agy7d.PercentText);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task AgentQuotaService_FetchesGrokUsageJson_AndRespectsEnabledAgentFilter()
    {
        var futureIso = DateTimeOffset.UtcNow.AddDays(3).ToString("o");
        var grokJson = $$"""
        {
          "status": "ok",
          "plan": "Premium",
          "period": "weekly",
          "usedPercent": 57.49783299624386,
          "resetsAt": "{{futureIso}}",
          "payAsYouGo": { "mode": "unlimited", "usedCents": 0 },
          "partialFailure": null
        }
        """;

        var codexCalled = 0;
        var agyCalled = 0;
        var grokCalled = 0;

        var quotaService = new AgentQuotaService(
            cliInstalledDetector: cmd => cmd is "codex" or "agy" or "grok",
            codexRpcRunner: _ => { codexCalled++; return Task.FromResult<string?>(null); },
            agyUsageRunner: _ => { agyCalled++; return Task.FromResult<string?>(null); },
            grokUsageRunner: _ => { grokCalled++; return Task.FromResult<string?>(grokJson); });

        Assert.Equal(4, quotaService.GetAllAgentQuotas().Count);
        Assert.Equal(3, quotaService.GetInstalledAgentQuotas().Count);

        // Disable codex & agy -> only grok remains visible and refreshed
        quotaService.SetEnabledAgents([AgentType.Grok]);
        var visible = quotaService.GetInstalledAgentQuotas();
        Assert.Single(visible);
        Assert.Equal(AgentType.Grok, visible[0].AgentType);

        await quotaService.RefreshAllAsync(includeCliCommands: true);

        Assert.Equal(0, codexCalled);
        Assert.Equal(0, agyCalled);
        Assert.Equal(1, grokCalled);

        var grok = quotaService.GetInstalledAgentQuotas().Single(q => q.AgentType == AgentType.Grok);
        Assert.Equal("Premium", grok.PlanName);
        Assert.Equal("--", grok.FiveHour.PercentText);
        Assert.Equal("57%", grok.SevenDay.PercentText);
        Assert.Equal("Grok 57%", grok.CompactChipText);
        Assert.Equal("normal", grok.HeadlineLevel);
        Assert.False(string.IsNullOrWhiteSpace(grok.SevenDay.ResetCountdownText));
    }

    [Fact]
    public async Task GitService_Stages_Unstages_SplitsStatus_AndCommitsStagedOnly()
    {
        var tempRepo = Path.Combine(Path.GetTempPath(), $"pylon-stage-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRepo);

        static void RunGit(string dir, string args)
        {
            var psi = new System.Diagnostics.ProcessStartInfo("git", args)
            {
                WorkingDirectory = dir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = System.Diagnostics.Process.Start(psi)!;
            p.WaitForExit();
            Assert.Equal(0, p.ExitCode);
        }

        try
        {
            RunGit(tempRepo, "init");
            RunGit(tempRepo, "config user.name TestUser");
            RunGit(tempRepo, "config user.email test@example.com");

            var fileA = Path.Combine(tempRepo, "a.txt");
            var fileB = Path.Combine(tempRepo, "b.txt");
            File.WriteAllText(fileA, "line1\n", Encoding.UTF8);
            File.WriteAllText(fileB, "baseB\n", Encoding.UTF8);
            RunGit(tempRepo, "add -A");
            RunGit(tempRepo, "commit -m init");

            // Modify both files
            File.WriteAllText(fileA, "line1\nstagedA\n", Encoding.UTF8);
            File.WriteAllText(fileB, "baseB\nunstagedB\n", Encoding.UTF8);

            var git = new GitService();

            // Stage only a.txt
            var stageRes = await git.StageFileAsync(tempRepo, "a.txt");
            Assert.True(stageRes.Succeeded, stageRes.Message);

            var changes = await git.GetChangedFilesAsync("wt1", tempRepo, isRealPath: true);
            Assert.Contains(changes, c => c.RelativePath == "a.txt" && c.IsStaged);
            Assert.Contains(changes, c => c.RelativePath == "b.txt" && !c.IsStaged);

            // Modify a.txt again so it has both staged and unstaged changes (MM)
            File.WriteAllText(fileA, "line1\nstagedA\nworkingA\n", Encoding.UTF8);
            var mmChanges = await git.GetChangedFilesAsync("wt1", tempRepo, isRealPath: true);
            var stagedA = mmChanges.Single(c => c.RelativePath == "a.txt" && c.IsStaged);
            var unstagedA = mmChanges.Single(c => c.RelativePath == "a.txt" && !c.IsStaged);

            var stagedDiff = await git.GetFileDiffContentsAsync(stagedA, tempRepo);
            Assert.Contains("line1", stagedDiff.OldContent);
            Assert.Contains("stagedA", stagedDiff.NewContent);
            Assert.DoesNotContain("workingA", stagedDiff.NewContent);

            var unstagedDiff = await git.GetFileDiffContentsAsync(unstagedA, tempRepo);
            Assert.Contains("stagedA", unstagedDiff.OldContent);
            Assert.Contains("workingA", unstagedDiff.NewContent);

            // Unstage a.txt -> returns to unstaged git diff
            var unstageRes = await git.UnstageFileAsync(tempRepo, "a.txt");
            Assert.True(unstageRes.Succeeded, unstageRes.Message);

            var afterUnstage = await git.GetChangedFilesAsync("wt1", tempRepo, isRealPath: true);
            Assert.DoesNotContain(afterUnstage, c => c.IsStaged);
            Assert.Contains(afterUnstage, c => c.RelativePath == "a.txt" && !c.IsStaged);

            // Stage a.txt and commit staged only -> b.txt remains unstaged
            Assert.True((await git.StageFileAsync(tempRepo, "a.txt")).Succeeded);
            var commitRes = await git.CommitStagedAsync(tempRepo, "commit only a");
            Assert.True(commitRes.Succeeded, commitRes.Message);

            var afterCommit = await git.GetChangedFilesAsync("wt1", tempRepo, isRealPath: true);
            Assert.DoesNotContain(afterCommit, c => c.RelativePath == "a.txt");
            Assert.Contains(afterCommit, c => c.RelativePath == "b.txt" && !c.IsStaged);
        }
        finally
        {
            if (Directory.Exists(tempRepo))
            {
                try { Directory.Delete(tempRepo, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public async Task AgentHookCompletion_ReloadsInspectorFileTree_AndGitChanges()
    {
        var tempRepo = Path.Combine(Path.GetTempPath(), $"pylon-hook-reload-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRepo);

        static void RunGit(string dir, string args)
        {
            var psi = new System.Diagnostics.ProcessStartInfo("git", args)
            {
                WorkingDirectory = dir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = System.Diagnostics.Process.Start(psi)!;
            p.WaitForExit();
            Assert.Equal(0, p.ExitCode);
        }

        try
        {
            RunGit(tempRepo, "init");
            RunGit(tempRepo, "config user.name TestUser");
            RunGit(tempRepo, "config user.email test@example.com");
            File.WriteAllText(Path.Combine(tempRepo, "initial.txt"), "hello\n", Encoding.UTF8);
            RunGit(tempRepo, "add -A");
            RunGit(tempRepo, "commit -m init");

            var git = new GitService();
            var fileSystem = new FileSystemService();
            var state = new WorkspaceStateService(git, SampleWorkspaceSeed.Create());
            var work = state.AddWork(new WorkCreateRequest("훅 리로드 테스트", FolderName: "hook-reload"));
            var proj = state.GetAllProjects().First();
            var wt = state.AddWorktree(new WorktreeCreateRequest(proj.Id, "wt-hook", "main", WorkId: work.Id, Path: tempRepo));
            var inspector = new Pylon.Core.ViewModels.Features.Inspector.RightInspectorViewModel(
                state,
                git,
                fileSystem,
                new DiffService(),
                new BotHarnessService(),
                shellLauncher: new FakeShellLauncherService());

            await inspector.LoadWorktreeAsync(wt, forceRefresh: true);
            Assert.DoesNotContain(inspector.FileTree, n => n.Name == "created-by-agent.txt");
            Assert.DoesNotContain(inspector.ChangedFiles, c => c.RelativePath == "created-by-agent.txt");

            // Simulate agent creating a file during a turn, then firing turn_complete hook
            File.WriteAllText(Path.Combine(tempRepo, "created-by-agent.txt"), "agent output\n", Encoding.UTF8);

            AgentHookCompletedEventArgs? captured = null;
            state.AgentHookCompleted += (_, e) => captured = e;
            state.ApplyAgentHook(wt.Id, AgentHookFacts.From("turn_complete", "claude", "sess-1", null, "done", DateTimeOffset.Now));

            Assert.NotNull(captured);
            Assert.Equal(tempRepo, captured!.TargetPath);

            await inspector.RefreshAfterAgentHookAsync(captured.TargetPath);

            Assert.Contains(inspector.FileTree, n => n.Name == "created-by-agent.txt");
            Assert.Contains(inspector.ChangedFiles, c => c.RelativePath == "created-by-agent.txt");
        }
        finally
        {
            if (Directory.Exists(tempRepo))
            {
                try { Directory.Delete(tempRepo, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public async Task PylonHookPipeService_HandlesNamedPipeEvents_AndReturnsSessionStartContext()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pylon-pipe-{Guid.NewGuid():N}");
        var contextsDir = Path.Combine(tempRoot, "contexts");
        Directory.CreateDirectory(tempRoot);
        var pipeName = $"pylon-test-{Guid.NewGuid():N}";

        try
        {
            var state = new WorkspaceStateService(new FakeGitService(), SampleWorkspaceSeed.Create());
            var work = state.AddWork(new WorkCreateRequest("파이프 테스트", FolderName: "pipe-test"));
            var proj = state.GetAllProjects().First();
            var wt = state.AddWorktree(new WorktreeCreateRequest(proj.Id, "wt-pipe", "feat/pipe", WorkId: work.Id, Path: tempRoot));
            var contextService = new WorktreeContextService(contextsDir);

            using var pipeService = new PylonHookPipeService(state, contextService, pipeName: pipeName, publishRuntimeFile: false);
            await pipeService.StartAsync(CancellationToken.None);

            try
            {
                // 1. Send stop event over NamedPipeClientStream with summary
                var stopResp = await SendPipeHookAsync(pipeName, new PipeHookEnvelope(
                    Token: pipeService.SessionToken,
                    Event: "stop",
                    AgentType: "claude",
                    WorktreeId: wt.Id,
                    SessionId: "pipe-sess-1",
                    Summary: "Named Pipe IPC로 상태를 안전하게 기록했습니다."));

                Assert.NotNull(stopResp);
                Assert.True(stopResp!.Matched);
                Assert.Equal(WorktreeRunStatus.Completed, stopResp.Status);
                Assert.Equal(WorktreeRunStatus.Completed, state.GetWorktree(wt.Id)!.RunStatus);

                // 2. Send session_start for a different agent (codex) -> receives handoff context over Named Pipe
                var startResp = await SendPipeHookAsync(pipeName, new PipeHookEnvelope(
                    Token: pipeService.SessionToken,
                    Event: "session_start",
                    AgentType: "codex",
                    WorktreeId: wt.Id,
                    SessionId: "codex-sess-2",
                    IsResume: false));

                Assert.NotNull(startResp);
                Assert.True(startResp!.Matched);
                Assert.NotNull(startResp.AdditionalContext);
                var handoffPath = contextService.GetContextFilePath(wt.Id);
                Assert.Contains(handoffPath, startResp.AdditionalContext);
                Assert.Contains("Named Pipe IPC", File.ReadAllText(handoffPath));
            }
            finally
            {
                await pipeService.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task RestoreOpenTabs_AutoResumesProjectTerminal_WhenSavedSessionIdExists()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pylon-resume-{Guid.NewGuid():N}");
        var projDir = Path.Combine(tempRoot, "MainProj");
        var statePath = Path.Combine(tempRoot, "state.json");
        Directory.CreateDirectory(projDir);

        try
        {
            var git = new FakeGitService();
            var store = new JsonAppStateStore(statePath);
            var state = new WorkspaceStateService(git, seedData: null, appStateStore: store);
            var proj = await state.RegisterLocalProjectAsync(projDir, activeWorkId: null);

            // Simulate hook recording a Claude session on the main project
            state.UpdateProjectRunState(proj.Id, WorktreeRunStatus.Completed, AgentType.Claude, "claude-sess-777", persist: true);

            // Open project PowerShell tab and persist on shutdown
            var dispatcher = new ImmediateUiDispatcher();
            var api = new FakeLocalApiInfo();
            var ws1 = new Pylon.Core.ViewModels.Features.Workspace.WorkspaceTabsViewModel(new FakePowerShellSessionFactory(), dispatcher, new MarkdownRenderService(), api, new FileSystemService());
            var shell1 = new Pylon.Core.ViewModels.Shell.MainShellViewModel(
                state, api, dispatcher,
                new Pylon.Core.ViewModels.Features.Sidebar.LeftSidebarViewModel(state, new FakeFolderPickerService()),
                ws1,
                new Pylon.Core.ViewModels.Features.Inspector.RightInspectorViewModel(state, git, new FileSystemService(), new DiffService()),
                gitService: git);

            ws1.OpenOrFocusPowerShell(projDir, proj.Name);
            shell1.Shutdown();

            // Cold reload -> restored tab automatically launches `claude --resume claude-sess-777`
            var reloadedState = new WorkspaceStateService(git, seedData: null, appStateStore: new JsonAppStateStore(statePath));
            var ws2 = new Pylon.Core.ViewModels.Features.Workspace.WorkspaceTabsViewModel(new FakePowerShellSessionFactory(), dispatcher, new MarkdownRenderService(), api, new FileSystemService());
            var shell2 = new Pylon.Core.ViewModels.Shell.MainShellViewModel(
                reloadedState, api, dispatcher,
                new Pylon.Core.ViewModels.Features.Sidebar.LeftSidebarViewModel(reloadedState, new FakeFolderPickerService()),
                ws2,
                new Pylon.Core.ViewModels.Features.Inspector.RightInspectorViewModel(reloadedState, git, new FileSystemService(), new DiffService()),
                gitService: git);

            await shell2.InitializeAsync(restoreOpenTabs: true, autoOpenInitialTab: false);

            var restoredTab = Assert.Single(ws2.Tabs.OfType<Pylon.Core.ViewModels.Features.Workspace.TerminalTabViewModel>());
            Assert.Equal("claude --resume claude-sess-777", restoredTab.AgentLaunchCommand);
            // InitializeAsync starts background refreshes that touch state.json. Stop them before the folder is deleted.
            shell2.Shutdown();
        }
        finally
        {
            DeleteDirectoryWithRetry(tempRoot);
        }
    }

    /// <summary>A shell's background work can still hold state.json for a moment after the test body ends.</summary>
    private static void DeleteDirectoryWithRetry(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }

                return;
            }
            catch (IOException) when (attempt < 20)
            {
                Thread.Sleep(50);
            }
            catch (UnauthorizedAccessException) when (attempt < 20)
            {
                Thread.Sleep(50);
            }
        }
    }

    [Fact]
    public async Task RestoreOpenTabs_RestoresWorkspaceSplitPaneAndInTabTerminalSplit()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pylon-split-restore-{Guid.NewGuid():N}");
        var projADir = Path.Combine(tempRoot, "ProjA");
        var projBDir = Path.Combine(tempRoot, "ProjB");
        var statePath = Path.Combine(tempRoot, "state.json");
        Directory.CreateDirectory(projADir);
        Directory.CreateDirectory(projBDir);

        try
        {
            var git = new FakeGitService();
            var store = new JsonAppStateStore(statePath);
            var state = new WorkspaceStateService(git, seedData: null, appStateStore: store);
            var projA = await state.RegisterLocalProjectAsync(projADir, activeWorkId: null);
            var projB = await state.RegisterLocalProjectAsync(projBDir, activeWorkId: null);

            state.UpdateProjectRunState(projA.Id, WorktreeRunStatus.Completed, AgentType.Claude, "sess-a", persist: true);
            state.UpdateProjectRunState(projB.Id, WorktreeRunStatus.Completed, AgentType.Codex, "sess-b", persist: true);

            var dispatcher = new ImmediateUiDispatcher();
            var api = new FakeLocalApiInfo();
            var ws1 = new Pylon.Core.ViewModels.Features.Workspace.WorkspaceTabsViewModel(new FakePowerShellSessionFactory(), dispatcher, new MarkdownRenderService(), api, new FileSystemService());
            var shell1 = new Pylon.Core.ViewModels.Shell.MainShellViewModel(
                state, api, dispatcher,
                new Pylon.Core.ViewModels.Features.Sidebar.LeftSidebarViewModel(state, new FakeFolderPickerService()),
                ws1,
                new Pylon.Core.ViewModels.Features.Inspector.RightInspectorViewModel(state, git, new FileSystemService(), new DiffService()),
                gitService: git);

            var tabA = ws1.OpenOrFocusPowerShell(projADir, projA.Name);
            var tabB = ws1.OpenOrFocusPowerShell(projBDir, projB.Name);

            // Split tabA internally (vertical) and place tabB in the workspace split pane (vertical)
            tabA.SplitVertical();
            ws1.OpenInSplitPane(tabB, placeOnRight: true, Pylon.Core.ViewModels.Features.Workspace.WorkspaceSplitOrientation.Vertical);
            shell1.Shutdown();

            // Cold reload
            var reloadedState = new WorkspaceStateService(git, seedData: null, appStateStore: new JsonAppStateStore(statePath));
            var ws2 = new Pylon.Core.ViewModels.Features.Workspace.WorkspaceTabsViewModel(new FakePowerShellSessionFactory(), dispatcher, new MarkdownRenderService(), api, new FileSystemService());
            var shell2 = new Pylon.Core.ViewModels.Shell.MainShellViewModel(
                reloadedState, api, dispatcher,
                new Pylon.Core.ViewModels.Features.Sidebar.LeftSidebarViewModel(reloadedState, new FakeFolderPickerService()),
                ws2,
                new Pylon.Core.ViewModels.Features.Inspector.RightInspectorViewModel(reloadedState, git, new FileSystemService(), new DiffService()),
                gitService: git);

            await shell2.InitializeAsync(restoreOpenTabs: true, autoOpenInitialTab: false);

            // Both projects' tabs are restored in Tabs, while PrimaryTabs isolates to the active project (projA).
            Assert.Equal(2, ws2.Tabs.Count);
            Assert.Equal(projA.Id, ws2.ActiveProjectId);
            var restoredPrimary = Assert.IsType<Pylon.Core.ViewModels.Features.Workspace.TerminalTabViewModel>(Assert.Single(ws2.PrimaryTabs));
            Assert.Equal(restoredPrimary, ws2.ActiveTab);
            Assert.Equal("claude --resume sess-a", restoredPrimary.AgentLaunchCommand);

            // Switching to projB isolates view to projB's restored tab (which preserved its split assignment & codex resume)
            ws2.SwitchProjectScope(projB.Id);
            Assert.Equal(Pylon.Core.ViewModels.Features.Workspace.WorkspaceSplitOrientation.Vertical, ws2.SplitOrientation);
            var restoredSplit = Assert.IsType<Pylon.Core.ViewModels.Features.Workspace.TerminalTabViewModel>(
                ws2.SplitTabs.FirstOrDefault() ?? Assert.Single(ws2.PrimaryTabs));
            Assert.Equal("codex resume sess-b", restoredSplit.AgentLaunchCommand);

            // Switch back to projA and verify in-tab split on tabA restored with matching orientation
            ws2.SwitchProjectScope(projA.Id);
            Assert.True(restoredPrimary.HasSplitPane);
            Assert.Equal(Pylon.Core.ViewModels.Features.Workspace.WorkspaceSplitOrientation.Vertical, restoredPrimary.SplitPaneOrientation);
            Assert.NotNull(restoredPrimary.SplitPaneTerminal);
            Assert.Null(restoredPrimary.SplitPaneTerminal!.AgentLaunchCommand); // same cwd -> does not double-resume
            shell2.Shutdown();
        }
        finally
        {
            DeleteDirectoryWithRetry(tempRoot);
        }
    }

    [Fact]
    public async Task CreateGitBranchAsync_WithCheckout_UpdatesProjectBranchAndFiresStateChanged()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pylon-branch-switch-{Guid.NewGuid():N}");
        var projDir = Path.Combine(tempRoot, "AppRepo");
        Directory.CreateDirectory(projDir);

        try
        {
            var git = new BranchSwitchFakeGitService();
            var state = new WorkspaceStateService(git, seedData: null);
            var proj = await state.RegisterLocalProjectAsync(projDir, activeWorkId: null);
            Assert.Equal("main", proj.DefaultBranch);

            var stateChangedCount = 0;
            state.StateChanged += (_, _) => stateChangedCount++;

            var result = await state.CreateGitBranchAsync(proj.Id, "feat/login", "main", checkoutAfterCreate: true);
            Assert.True(result.Succeeded);
            Assert.Equal("feat/login", state.GetProject(proj.Id)!.DefaultBranch);
            Assert.True(stateChangedCount >= 1);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task GitHeadWatcher_DetectsAtomicHeadSwitch_AndNotifiesBranchChange()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pylon-head-watch-{Guid.NewGuid():N}");
        var projDir = Path.Combine(tempRoot, "WatchedRepo");
        var gitDir = Path.Combine(projDir, ".git");
        var headFile = Path.Combine(gitDir, "HEAD");
        Directory.CreateDirectory(gitDir);
        File.WriteAllText(headFile, "ref: refs/heads/main\n");

        try
        {
            using var watcher = new GitHeadWatcherService();
            var tcs = new TaskCompletionSource<(string TargetId, bool IsProject, string BranchName)>(TaskCreationOptions.RunContinuationsAsynchronously);
            watcher.BranchChanged += (_, args) => tcs.TrySetResult(args);

            var proj = new ProjectModel(
                Id: "proj-watch-1",
                Name: "WatchedRepo",
                RootPath: projDir,
                DefaultBranch: "main",
                Description: "test",
                IsRealPath: true);

            watcher.SyncWatchedTargets([proj], []);

            // Simulate Git's atomic HEAD update on Windows (write HEAD.lock -> replace HEAD)
            var lockFile = Path.Combine(gitDir, "HEAD.lock");
            File.WriteAllText(lockFile, "ref: refs/heads/feat/live-switch\n");
            File.Move(lockFile, headFile, overwrite: true);

            var completed = await Task.WhenAny(tcs.Task, Task.Delay(3000));
            Assert.Same(tcs.Task, completed);
            var detected = await tcs.Task;
            Assert.Equal("proj-watch-1", detected.TargetId);
            Assert.True(detected.IsProject);
            Assert.Equal("feat/live-switch", detected.BranchName);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private sealed class BranchSwitchFakeGitService : IGitService
    {
        public Task<string> GetCurrentBranchAsync(string directoryPath, CancellationToken cancellationToken = default) => Task.FromResult("main");
        public Task<IReadOnlyList<DiscoveredWorktree>> ListWorktreesAsync(string directoryPath, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<DiscoveredWorktree>>([]);
        public Task<IReadOnlyList<GitFileChange>> GetChangedFilesAsync(string worktreeId, string directoryPath, bool isRealPath, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<GitFileChange>>([]);
        public Task<DiffPair> GetFileDiffContentsAsync(GitFileChange change, string rootPath, CancellationToken cancellationToken = default) => Task.FromResult(new DiffPair("", "", "Modified"));
        public Task<bool> IsGitRepositoryAsync(string directoryPath, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<IReadOnlyList<GitBranchInfo>> ListBranchesAsync(string directoryPath, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<GitBranchInfo>>([]);
        public Task<GitOperationResult> AddWorktreeAsync(string repositoryPath, string targetPath, string branchName, bool createNewBranch, string? baseBranch = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new GitOperationResult(true, "ok", CreatedPath: targetPath, BranchName: branchName));
        public Task<GitOperationResult> CreateBranchAsync(string repositoryPath, string branchName, string? baseBranch = null, bool checkoutAfterCreate = true, CancellationToken cancellationToken = default)
            => Task.FromResult(new GitOperationResult(true, "ok", CreatedPath: repositoryPath, BranchName: branchName));
    }

    private static async Task<AgentHookEventResponse?> SendPipeHookAsync(string pipeName, PipeHookEnvelope envelope)
    {
        await using var client = new System.IO.Pipes.NamedPipeClientStream(".", pipeName, System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous);
        await client.ConnectAsync(3000);
        var utf8 = new UTF8Encoding(false);
        await using var writer = new StreamWriter(client, utf8, 4096, leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(client, utf8, false, 4096, leaveOpen: true);

        await writer.WriteLineAsync(JsonSerializer.Serialize(envelope, ApiJsonOptions));
        var line = await reader.ReadLineAsync();
        return string.IsNullOrWhiteSpace(line) ? null : JsonSerializer.Deserialize<AgentHookEventResponse>(line, ApiJsonOptions);
    }

    private sealed class PullSyncFakeGitService : IGitService
    {
        public bool Pulled { get; private set; }
        public Task<string> GetCurrentBranchAsync(string directoryPath, CancellationToken cancellationToken = default) => Task.FromResult("main");
        public Task<IReadOnlyList<DiscoveredWorktree>> ListWorktreesAsync(string directoryPath, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<DiscoveredWorktree>>([]);
        public Task<IReadOnlyList<GitFileChange>> GetChangedFilesAsync(string worktreeId, string directoryPath, bool isRealPath, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<GitFileChange>>([]);
        public Task<DiffPair> GetFileDiffContentsAsync(GitFileChange change, string rootPath, CancellationToken cancellationToken = default) => Task.FromResult(new DiffPair("", "", "Modified"));
        public Task<bool> IsGitRepositoryAsync(string directoryPath, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<IReadOnlyList<GitBranchInfo>> ListBranchesAsync(string directoryPath, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<GitBranchInfo>>([]);
        public Task<GitOperationResult> AddWorktreeAsync(string repositoryPath, string targetPath, string branchName, bool createNewBranch, string? baseBranch = null, CancellationToken cancellationToken = default) => Task.FromResult(new GitOperationResult(false, "fake"));
        public Task<GitOperationResult> CreateBranchAsync(string repositoryPath, string branchName, string? baseBranch = null, bool checkoutAfterCreate = true, CancellationToken cancellationToken = default) => Task.FromResult(new GitOperationResult(false, "fake"));
        public Task<GitRemoteSyncStatus> GetRemoteSyncStatusAsync(string workingDirectory, bool fetchFirst = false, CancellationToken cancellationToken = default)
            => Task.FromResult(Pulled ? new GitRemoteSyncStatus(1, 0, true) : new GitRemoteSyncStatus(1, 3, true));
        public Task<GitOperationResult> PullBranchAsync(string workingDirectory, CancellationToken cancellationToken = default)
        {
            Pulled = true;
            return Task.FromResult(new GitOperationResult(true, "원격 풀 완료: Fast-forward"));
        }
    }

    [Fact]
    public void WorktreeContextService_ExtractsAntigravityTopLevelTokenUsage()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"pylon-agy-transcript-{Guid.NewGuid():N}.jsonl");
        try
        {
            var lines = string.Join(Environment.NewLine,
                "{\"step_index\":1,\"source\":\"USER\",\"type\":\"USER_INPUT\",\"content\":\"hello\"}",
                "{\"step_index\":2,\"source\":\"MODEL\",\"type\":\"PLANNER_RESPONSE\",\"status\":\"DONE\",\"model\":\"gemini-4-neon-medium\",\"input_tokens\":4592,\"cache_read_tokens\":55799,\"output_tokens\":472}");
            File.WriteAllText(tempFile, lines, Encoding.UTF8);

            var usage = WorktreeContextService.ExtractContextUsage(tempFile, AgentType.Agy, "conv-123");

            Assert.NotNull(usage);
            Assert.Equal(AgentType.Agy, usage.AgentType);
            Assert.Equal("conv-123", usage.SessionId);
            Assert.Equal(4592 + 55799, usage.ContextTokens);
            Assert.Equal(1_000_000L, usage.ContextWindowTokens);
            Assert.Equal(472, usage.TotalOutputTokens);
            Assert.Equal(1, usage.TurnCount);
            Assert.Equal("gemini-4-neon-medium", usage.ModelName);
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }

    [Fact]
    public void TerminalTabViewModel_SupportsRecursiveSplitFocusAndClose()
    {
        var sessionFactory = new FakePowerShellSessionFactory();
        var root = new Pylon.Core.ViewModels.Features.Workspace.TerminalTabViewModel(
            "ps:test",
            "PowerShell",
            Path.GetTempPath(),
            sessionFactory,
            new ImmediateUiDispatcher(),
            new Dictionary<string, string>());

        try
        {
            Assert.False(root.HasSplitPane);
            Assert.False(root.ShowFocusedBorder);
            Assert.True(root.CanCloseSelf);

            // 1st split: root | child1
            root.SplitHorizontal();
            var child1 = root.SplitPaneTerminal;
            Assert.NotNull(child1);
            Assert.True(root.HasSplitPane);
            Assert.True(child1!.CanCloseSelf);
            Assert.False(root.ShowFocusedBorder);
            Assert.True(child1.ShowFocusedBorder);

            // 2nd split from child1: root | (child1 / child2)
            child1.SplitVertical();
            var child2 = child1.SplitPaneTerminal;
            Assert.NotNull(child2);
            Assert.Equal(Pylon.Core.ViewModels.Features.Workspace.WorkspaceSplitOrientation.Vertical, child1.SplitPaneOrientation);
            Assert.True(child2!.ShowFocusedBorder);
            Assert.False(child1.ShowFocusedBorder);

            // Focus back to root
            root.NotifyPaneFocused();
            Assert.True(root.ShowFocusedBorder);
            Assert.False(child1.ShowFocusedBorder);
            Assert.False(child2.ShowFocusedBorder);

            // Close child2 via its own close command
            child2.CloseCurrentPane();
            Assert.Null(child1.SplitPaneTerminal);
            Assert.True(child1.ShowFocusedBorder);

            // Close child1 -> root returns to single pane (no focus border needed)
            child1.CloseCurrentPane();
            Assert.False(root.HasSplitPane);
            Assert.False(root.ShowFocusedBorder);
        }
        finally
        {
            root.OnClosed();
        }
    }

    [Fact]
    public void TerminalTranscriptBuffer_DetectsPowerShellPromptAndShellResetTitle()
    {
        Assert.True(TerminalTranscriptBuffer.LooksLikePowerShellPrompt("\r\nPS C:\\Users\\dm\\repo> "));
        Assert.True(TerminalTranscriptBuffer.LooksLikePowerShellPrompt("\x1B[32mPS C:\\Users\\dm\\repo>\x1B[0m "));
        Assert.True(TerminalTranscriptBuffer.LooksLikePowerShellPrompt("\x1B]9;9;C:\\Users\\dm\\repo\x07"));
        Assert.False(TerminalTranscriptBuffer.LooksLikePowerShellPrompt("Claude is editing file.cs\r\n"));

        Assert.True(TerminalTranscriptBuffer.IsShellResetOscTitle("\x1B]0;Windows PowerShell\x07"));
        Assert.True(TerminalTranscriptBuffer.IsShellResetOscTitle("\x1B]0;pwsh\x07"));
        Assert.False(TerminalTranscriptBuffer.IsShellResetOscTitle("\x1B]0;✳ Claude Code\x07"));
    }

    [Fact]
    public void TerminalTabHeader_TracksFocusedPaneAgentAndTitle()
    {
        var sessionFactory = new FakePowerShellSessionFactory();
        var root = new Pylon.Core.ViewModels.Features.Workspace.TerminalTabViewModel(
            "ps:focus-header",
            "Pylon",
            Path.GetTempPath(),
            sessionFactory,
            new ImmediateUiDispatcher(),
            new Dictionary<string, string>(),
            label: "Pylon");

        try
        {
            Assert.Equal("Terminal", root.Title);
            Assert.Null(root.TabAgentType);
            Assert.False(root.HasTabAgentLogo);

            root.UpdateDetectedAgent(AgentType.Claude);
            Assert.Equal("Terminal", root.Title);
            Assert.Equal(AgentType.Claude, root.TabAgentType);
            Assert.True(root.HasTabAgentLogo);

            // Split and run Codex in child pane -> tab logo follows focused child while title stays unified
            root.SplitHorizontal();
            var child = root.SplitPaneTerminal!;
            Assert.Equal("Terminal", root.Title);
            Assert.Null(root.TabAgentType);

            child.UpdateDetectedAgent(AgentType.Codex);
            Assert.Equal("Terminal", root.Title);
            Assert.Equal(AgentType.Codex, root.TabAgentType);

            // Switch focus back to root (Claude) -> tab logo switches to Claude
            root.NotifyPaneFocused();
            Assert.Equal("Terminal", root.Title);
            Assert.Equal(AgentType.Claude, root.TabAgentType);

            // Exit Claude back to PowerShell -> tab logo clears without injecting Ctrl+L (\x0c)
            // or forcing a renderer-only clear (which would desync xterm.js from ConPTY).
            root.AttachRendererAndTakeInitialOutput();
            var injectedChunks = new List<string>();
            root.OutputChunkReceived += (_, chunk) => injectedChunks.Add(chunk);
            root.UpdateDetectedAgent(null);
            Assert.Equal("Terminal", root.Title);
            Assert.Null(root.TabAgentType);
            Assert.False(root.HasTabAgentLogo);
            Assert.DoesNotContain("\x0c", injectedChunks);
        }
        finally
        {
            root.OnClosed();
        }
    }

    [Fact]
    public async Task FileSystemService_ScansDeepDirectoriesBeyondDepth4()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pylon-deep-{Guid.NewGuid():N}");
        var deepDir = Path.Combine(tempRoot, "a", "b", "c", "d", "e", "f", "g");
        Directory.CreateDirectory(deepDir);
        var deepFile = Path.Combine(deepDir, "DeepTarget.cs");
        await File.WriteAllTextAsync(deepFile, "// deep", Encoding.UTF8);

        try
        {
            var fs = new FileSystemService();
            var tree = await fs.LoadFileTreeAsync("wt-deep", tempRoot, isRealPath: true);

            FileTreeNode? cursor = tree.SingleOrDefault(n => n.Name == "a");
            foreach (var seg in new[] { "b", "c", "d", "e", "f", "g" })
            {
                Assert.NotNull(cursor);
                cursor = cursor!.Children.SingleOrDefault(n => n.Name == seg);
            }

            Assert.NotNull(cursor);
            Assert.Contains(cursor!.Children, n => !n.IsDirectory && n.Name == "DeepTarget.cs");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task PylonHookPipeService_Stop_DoesNotDeleteRuntimeFileOwnedByNewerInstance()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pylon-rt-owner-{Guid.NewGuid():N}");
        var runtimePath = Path.Combine(tempRoot, "runtime.json");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var state = new WorkspaceStateService(new FakeGitService(), SampleWorkspaceSeed.Create());
            using var pipe1 = new PylonHookPipeService(
                state,
                new WorktreeContextService(Path.Combine(tempRoot, "ctx1")),
                pipeName: $"pylon-test-rt1-{Guid.NewGuid():N}",
                publishRuntimeFile: true,
                runtimeInfoFilePath: runtimePath);
            using var pipe2 = new PylonHookPipeService(
                state,
                new WorktreeContextService(Path.Combine(tempRoot, "ctx2")),
                pipeName: $"pylon-test-rt2-{Guid.NewGuid():N}",
                publishRuntimeFile: true,
                runtimeInfoFilePath: runtimePath);

            var ready1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pipe1.Ready += (_, _) => ready1.TrySetResult();
            await pipe1.StartAsync(CancellationToken.None);
            await ready1.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(File.Exists(runtimePath));

            var ready2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pipe2.Ready += (_, _) => ready2.TrySetResult();
            await pipe2.StartAsync(CancellationToken.None);
            await ready2.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains(pipe2.SessionToken, File.ReadAllText(runtimePath, Encoding.UTF8));

            // Stopping the older instance must NOT delete the newer instance's runtime.json.
            await pipe1.StopAsync(CancellationToken.None);
            Assert.True(File.Exists(runtimePath));
            Assert.Contains(pipe2.SessionToken, File.ReadAllText(runtimePath, Encoding.UTF8));

            // Stopping the owning instance removes runtime.json cleanly.
            await pipe2.StopAsync(CancellationToken.None);
            Assert.False(File.Exists(runtimePath));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void PluginInstaller_GetStatus_MarksOutdatedClaudeAndAgyHooksAsNeedsUpdate()
    {
        var tempHome = Path.Combine(Path.GetTempPath(), $"pylon-outdated-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempHome);

        try
        {
            var installer = new PylonPluginInstallerService(tempHome);
            installer.EnsureHookScript();

            // Seed older Claude hooks (missing PostToolUse / PostToolUseFailure) and older agy hooks (missing PreInvocation).
            var claudeDir = Path.Combine(tempHome, ".claude");
            Directory.CreateDirectory(claudeDir);
            File.WriteAllText(
                Path.Combine(claudeDir, "settings.json"),
                """{"hooks":{"SessionStart":[{"hooks":[{"type":"command","command":"powershell.exe -File pylon-hook.ps1 -Agent claude -Event session_start"}]}],"Stop":[{"hooks":[{"type":"command","command":"powershell.exe -File pylon-hook.ps1 -Agent claude -Event stop"}]}]}}""",
                Encoding.UTF8);

            var agyDir = Path.Combine(tempHome, ".gemini", "config");
            Directory.CreateDirectory(agyDir);
            File.WriteAllText(
                Path.Combine(agyDir, "hooks.json"),
                """{"pylon":{"SessionStart":[{"type":"command","command":"powershell.exe -File pylon-hook.ps1 -Agent agy -Event session_start"}],"Stop":[{"type":"command","command":"powershell.exe -File pylon-hook.ps1 -Agent agy -Event stop"}]}}""",
                Encoding.UTF8);

            var before = installer.GetStatus();
            var claudeBefore = before.Single(s => s.Target == "claude");
            Assert.True(claudeBefore.IsInstalled);
            Assert.True(claudeBefore.NeedsUpdate);
            Assert.True(claudeBefore.CanInstall);
            Assert.Equal("업데이트", claudeBefore.InstallButtonText);

            var agyBefore = before.Single(s => s.Target == "agy");
            Assert.True(agyBefore.IsInstalled);
            Assert.True(agyBefore.NeedsUpdate);
            Assert.True(agyBefore.CanInstall);
            Assert.Equal("업데이트", agyBefore.InstallButtonText);

            Assert.All(installer.Install("all"), r => Assert.True(r.Succeeded));

            var after = installer.GetStatus();
            Assert.All(after, s =>
            {
                Assert.True(s.IsInstalled);
                Assert.False(s.NeedsUpdate);
                Assert.False(s.CanInstall);
                Assert.Equal("설치됨", s.InstallButtonText);
            });
        }
        finally
        {
            if (Directory.Exists(tempHome))
            {
                Directory.Delete(tempHome, recursive: true);
            }
        }
    }

    [Fact]
    public void PluginInstaller_EnsureInstalledHooksUpToDate_UpgradesOnlyOutdatedInstalledAgents()
    {
        var tempHome = Path.Combine(Path.GetTempPath(), $"pylon-autoupgrade-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempHome);

        try
        {
            var installer = new PylonPluginInstallerService(tempHome);

            // Seed outdated Claude and agy hooks (missing newer events) while leaving Codex uninstalled.
            var claudeDir = Path.Combine(tempHome, ".claude");
            Directory.CreateDirectory(claudeDir);
            File.WriteAllText(
                Path.Combine(claudeDir, "settings.json"),
                """{"theme":"dark","hooks":{"SessionStart":[{"hooks":[{"type":"command","command":"powershell.exe -File pylon-hook.ps1 -Agent claude -Event session_start"}]}],"Stop":[{"hooks":[{"type":"command","command":"powershell.exe -File pylon-hook.ps1 -Agent claude -Event stop"}]}]}}""",
                Encoding.UTF8);

            var agyDir = Path.Combine(tempHome, ".gemini", "config");
            Directory.CreateDirectory(agyDir);
            File.WriteAllText(
                Path.Combine(agyDir, "hooks.json"),
                """{"other-hook":{"Stop":[]},"pylon":{"SessionStart":[{"type":"command","command":"powershell.exe -File pylon-hook.ps1 -Agent agy -Event session_start"}],"Stop":[{"type":"command","command":"powershell.exe -File pylon-hook.ps1 -Agent agy -Event stop"}]}}""",
                Encoding.UTF8);

            var upgraded = installer.EnsureInstalledHooksUpToDate();
            Assert.Equal(2, upgraded.Count);
            Assert.All(upgraded, r => Assert.True(r.Succeeded, r.Message));
            Assert.Contains(upgraded, r => r.Target == "claude");
            Assert.Contains(upgraded, r => r.Target == "agy");
            Assert.True(File.Exists(installer.HookScriptPath));

            // Codex and Grok were never installed, so auto-upgrade must not create their config files.
            Assert.False(File.Exists(installer.CodexConfigPath));
            Assert.False(File.Exists(installer.GrokHookConfigPath));

            var statuses = installer.GetStatus();
            var claude = statuses.Single(s => s.Target == "claude");
            var agy = statuses.Single(s => s.Target == "agy");
            var codex = statuses.Single(s => s.Target == "codex");
            var grok = statuses.Single(s => s.Target == "grok");
            Assert.True(claude.IsInstalled);
            Assert.False(claude.NeedsUpdate);
            Assert.True(agy.IsInstalled);
            Assert.False(agy.NeedsUpdate);
            Assert.False(codex.IsInstalled);
            Assert.False(grok.IsInstalled);

            // Preserved user settings while adding missing hook events.
            var claudeJson = File.ReadAllText(installer.ClaudeSettingsPath, Encoding.UTF8);
            Assert.Contains("\"theme\": \"dark\"", claudeJson);
            Assert.Contains("\"PostToolUse\"", claudeJson);
            Assert.Contains("\"PostToolUseFailure\"", claudeJson);

            var agyJson = File.ReadAllText(installer.AgyHookConfigPath, Encoding.UTF8);
            Assert.Contains("\"other-hook\"", agyJson);
            Assert.Contains("\"PreInvocation\"", agyJson);

            // Second call is a no-op once everything is up to date.
            Assert.Empty(installer.EnsureInstalledHooksUpToDate());

            // Outdated Codex managed block (e.g., stale path) is also auto-upgraded when Codex is already installed.
            var codexDir = Path.Combine(tempHome, ".codex");
            Directory.CreateDirectory(codexDir);
            File.WriteAllText(
                installer.CodexConfigPath,
                """
model = "gpt-5.6-sol"

# >>> pylon-managed hook >>>
notify = ["powershell.exe", "-File", "C:\\old\\pylon-hook.ps1", "-Agent", "codex", "-Event", "turn_complete"]
# <<< pylon-managed hook <<<
""",
                Encoding.UTF8);

            Assert.True(installer.GetStatus().Single(s => s.Target == "codex").NeedsUpdate);
            var codexUpgraded = installer.EnsureInstalledHooksUpToDate();
            var codexResult = Assert.Single(codexUpgraded);
            Assert.Equal("codex", codexResult.Target);
            Assert.True(codexResult.Succeeded, codexResult.Message);
            Assert.False(installer.GetStatus().Single(s => s.Target == "codex").NeedsUpdate);
            Assert.Empty(installer.EnsureInstalledHooksUpToDate());

            // Outdated Grok hook file (missing StopFailure / StopCancelled / SessionEnd) is also auto-upgraded
            // while preserving unrelated user hook files in ~/.grok/hooks/.
            var grokDir = Path.GetDirectoryName(installer.GrokHookConfigPath)!;
            Directory.CreateDirectory(grokDir);
            var userGrokHook = Path.Combine(grokDir, "my-custom.json");
            File.WriteAllText(userGrokHook, """{"hooks":{}}""", Encoding.UTF8);
            File.WriteAllText(
                installer.GrokHookConfigPath,
                """{"hooks":{"SessionStart":[{"hooks":[{"type":"command","command":"powershell.exe -File pylon-hook.ps1 -Agent grok -Event session_start"}]}]}}""",
                Encoding.UTF8);

            Assert.True(installer.GetStatus().Single(s => s.Target == "grok").NeedsUpdate);
            var grokUpgraded = installer.EnsureInstalledHooksUpToDate();
            var grokResult = Assert.Single(grokUpgraded);
            Assert.Equal("grok", grokResult.Target);
            Assert.True(grokResult.Succeeded, grokResult.Message);
            Assert.False(installer.GetStatus().Single(s => s.Target == "grok").NeedsUpdate);
            Assert.True(File.Exists(userGrokHook));
            Assert.Empty(installer.EnsureInstalledHooksUpToDate());

            // Verify generated hook script contains Grok dedup/subagent guards and agy Stop/modelName handling.
            var script = File.ReadAllText(installer.HookScriptPath, Encoding.UTF8);
            Assert.Contains("GROK_HOOK_EVENT", script);
            Assert.Contains("subagentType", script);
            Assert.Contains("terminationReason", script);
            Assert.Contains("modelName", script);
        }
        finally
        {
            if (Directory.Exists(tempHome))
            {
                Directory.Delete(tempHome, recursive: true);
            }
        }
    }

    [Fact]
    public void WorkspaceTabs_DefaultPipe_DoesNotPinEphemeralToken_AndSetsWorktreeIdForPowerShell()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"pylon-env-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var defaultFactory = new FakePowerShellSessionFactory();
            var defaultApi = new FakeLocalApiInfo
            {
                BaseUrl = $"pipe://{PylonHookPipeService.DefaultPipeName}",
                SessionToken = "ephemeral-default-token"
            };
            var defaultTabs = new Pylon.Core.ViewModels.Features.Workspace.WorkspaceTabsViewModel(
                defaultFactory, new ImmediateUiDispatcher(), new MarkdownRenderService(), defaultApi, new FileSystemService())
            {
                WorktreeIdForPath = _ => "wt-resolved-1"
            };

            defaultTabs.OpenOrFocusPowerShell(tempDir, "WorktreeShell");
            var defaultEnv = defaultFactory.CreatedSessions.Single().Options.EnvironmentVariables;
            Assert.Equal("1", defaultEnv["PYLON_SESSION"]);
            Assert.Equal("wt-resolved-1", defaultEnv["PYLON_WORKTREE_ID"]);
            Assert.False(defaultEnv.ContainsKey("PYLON_API_TOKEN"));
            Assert.False(defaultEnv.ContainsKey("PYLON_PIPE_NAME"));

            var isolatedFactory = new FakePowerShellSessionFactory();
            var isolatedApi = new FakeLocalApiInfo
            {
                BaseUrl = "pipe://pylon-hooks-9999",
                SessionToken = "isolated-token"
            };
            var isolatedTabs = new Pylon.Core.ViewModels.Features.Workspace.WorkspaceTabsViewModel(
                isolatedFactory, new ImmediateUiDispatcher(), new MarkdownRenderService(), isolatedApi, new FileSystemService());

            isolatedTabs.OpenOrFocusPowerShell(tempDir, "IsolatedShell");
            var isolatedEnv = isolatedFactory.CreatedSessions.Single().Options.EnvironmentVariables;
            Assert.Equal("1", isolatedEnv["PYLON_SESSION"]);
            Assert.Equal("pylon-hooks-9999", isolatedEnv["PYLON_PIPE_NAME"]);
            Assert.Equal("isolated-token", isolatedEnv["PYLON_API_TOKEN"]);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
