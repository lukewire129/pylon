using System.Text;
using Pylon.Cli;
using Pylon.Core.Domain;
using Pylon.Core.Services;
using Pylon.Core.ViewModels.Features.Workspace;
using Pylon.Core.Workers;

namespace Pylon.Tests;

public sealed class AgentSessionStatusTests : IDisposable
{
    private readonly string _tempDir;

    public AgentSessionStatusTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"pylon-session-status-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore temp cleanup races.
        }
    }

    [Theory]
    [InlineData("auto", AgentExecutionMode.Auto, "AUTO", "auto")]
    [InlineData("plan", AgentExecutionMode.Plan, "PLAN", "plan")]
    [InlineData("acceptEdits", AgentExecutionMode.AcceptEdits, "ACCEPT EDITS", "acceptEdits")]
    [InlineData("accept-edits", AgentExecutionMode.AcceptEdits, "ACCEPT EDITS", "acceptEdits")]
    [InlineData("bypassPermissions", AgentExecutionMode.BypassPermissions, "BYPASS", "bypass")]
    [InlineData("dontAsk", AgentExecutionMode.DontAsk, "DONT ASK", "dontAsk")]
    [InlineData("read-only", AgentExecutionMode.ReadOnly, "READ ONLY", "readOnly")]
    [InlineData("default", AgentExecutionMode.Default, "DEFAULT", "default")]
    public void ParseMode_MapsKnownModesToLabelsAndColors(
        string raw,
        AgentExecutionMode expectedMode,
        string expectedLabel,
        string expectedColorKey)
    {
        var parsed = AgentSessionStatus.ParseMode(raw);
        Assert.Equal(expectedMode, parsed);

        var status = new AgentSessionStatus(parsed, null, null);
        Assert.Equal(expectedLabel, status.ModeLabel);
        Assert.Equal(expectedColorKey, status.ModeColorKey);
    }

    [Theory]
    [InlineData("claude-opus-4-6-20260514", "Opus 4.6")]
    [InlineData("claude-sonnet-4-6", "Sonnet 4.6")]
    [InlineData("claude-haiku-4-5-20251001", "Haiku 4.5")]
    [InlineData("gpt-5.4", "gpt-5.4")]
    [InlineData("Gemini 2.5 Pro", "Gemini 2.5 Pro")]
    [InlineData("default", null)]
    public void FormatDisplayModel_PrettifiesClaudeAndPreservesOthers(string raw, string? expected)
    {
        Assert.Equal(expected, AgentSessionStatus.FormatDisplayModel(raw));
    }

    [Fact]
    public void ParseCommandLine_ExtractsClaudeCodexAndAgyFlags()
    {
        var claude = AgentSessionStatusTracker.ParseCommandLine(
            "claude --permission-mode plan --model claude-opus-4-6 --effort high");
        Assert.Equal(AgentExecutionMode.Plan, claude.Mode);
        Assert.Equal("claude-opus-4-6", claude.Model);
        Assert.Equal("high", claude.Effort);

        var codex = AgentSessionStatusTracker.ParseCommandLine(
            "codex --full-auto -m gpt-5.4 -c model_reasoning_effort=xhigh");
        Assert.Equal(AgentExecutionMode.Auto, codex.Mode);
        Assert.Equal("gpt-5.4", codex.Model);
        Assert.Equal("xhigh", codex.Effort);

        var yolo = AgentSessionStatusTracker.ParseCommandLine("claude --dangerously-skip-permissions");
        Assert.Equal(AgentExecutionMode.BypassPermissions, yolo.Mode);
    }

    [Fact]
    public void ClaudeScreenInspection_TracksLiveShiftTabModeChangesAndModelEffort()
    {
        var tracker = new AgentSessionStatusTracker((_, _) => AgentSessionStatus.Empty);

        // Plan mode + startup banner model/effort
        tracker.UpdateFromScreenLines(
        [
            "Claude Code v2.1",
            "Opus 4.6 · Claude Max · high effort",
            "────────────────────────────────────────",
            "❯ ",
            "────────────────────────────────────────",
            "⏸ plan mode on (shift+tab to cycle)"
        ], AgentType.Claude);

        Assert.Equal(AgentExecutionMode.Plan, tracker.Current.Mode);
        Assert.Equal("Opus 4.6", tracker.Current.DisplayModel);
        Assert.Equal("high", tracker.Current.EffortLabel);

        // User presses Shift+Tab -> auto mode
        tracker.UpdateFromScreenLines(
        [
            "────────────────────────────────────────",
            "❯ ",
            "────────────────────────────────────────",
            "⏵⏵ auto mode on (shift+tab to cycle)"
        ], AgentType.Claude);

        Assert.Equal(AgentExecutionMode.Auto, tracker.Current.Mode);
        Assert.Equal("Opus 4.6", tracker.Current.DisplayModel);
        Assert.Equal("high", tracker.Current.EffortLabel);

        // User presses Shift+Tab -> back to default (? for shortcuts without mode banner)
        tracker.UpdateFromScreenLines(
        [
            "────────────────────────────────────────",
            "❯ ",
            "────────────────────────────────────────",
            "? for shortcuts"
        ], AgentType.Claude);

        Assert.Equal(AgentExecutionMode.Default, tracker.Current.Mode);
    }

    [Fact]
    public void CodexAndAgyScreenInspection_DetectsModelEffortAndMode()
    {
        var codexTracker = new AgentSessionStatusTracker((_, _) => AgentSessionStatus.Empty);
        codexTracker.UpdateFromScreenLines(
        [
            "› Ready",
            "gpt-5.4 xhigh · 96% left · full-auto"
        ], AgentType.Codex);

        Assert.Equal(AgentExecutionMode.Auto, codexTracker.Current.Mode);
        Assert.Equal("gpt-5.4", codexTracker.Current.DisplayModel);
        Assert.Equal("xhigh", codexTracker.Current.EffortLabel);

        var agyTracker = new AgentSessionStatusTracker((_, _) => AgentSessionStatus.Empty);
        agyTracker.UpdateFromScreenLines(
        [
            "Antigravity CLI 1.0",
            "Gemini 2.5 Pro (High) · mode: plan"
        ], AgentType.Agy);

        Assert.Equal(AgentExecutionMode.Plan, agyTracker.Current.Mode);
        Assert.Equal("Gemini 2.5 Pro", agyTracker.Current.DisplayModel);
        Assert.Equal("high", agyTracker.Current.EffortLabel);
    }

    [Fact]
    public void TypedSlashCommands_OverrideBannerValuesAndClearOnAgentExit()
    {
        var tracker = new AgentSessionStatusTracker((_, _) => new AgentSessionStatus(AgentExecutionMode.Default, "claude-sonnet-4-6", "medium"));
        tracker.SetActiveAgent(AgentType.Claude);

        Assert.Equal("Sonnet 4.6", tracker.Current.DisplayModel);
        Assert.Equal("medium", tracker.Current.EffortLabel);

        tracker.OnInput("/effort max\r");
        tracker.OnInput("/model claude-opus-4-6\r");
        tracker.OnInput("/plan\r");

        Assert.Equal(AgentExecutionMode.Plan, tracker.Current.Mode);
        Assert.Equal("Opus 4.6", tracker.Current.DisplayModel);
        Assert.Equal("max", tracker.Current.EffortLabel);

        // Exiting back to shell clears all session status.
        tracker.SetActiveAgent(null);
        Assert.False(tracker.Current.HasAny);
    }

    [Fact]
    public void ReadLocalConfigDefaults_ReadsClaudeAndCodexSettings()
    {
        var claudeDir = Path.Combine(_tempDir, ".claude");
        Directory.CreateDirectory(claudeDir);
        File.WriteAllText(
            Path.Combine(claudeDir, "settings.json"),
            """{"model":"claude-opus-4-6","effortLevel":"high","permissions":{"defaultMode":"acceptEdits"}}""",
            Encoding.UTF8);

        var codexDir = Path.Combine(_tempDir, ".codex");
        Directory.CreateDirectory(codexDir);
        File.WriteAllText(
            Path.Combine(codexDir, "config.toml"),
            """
            model = "gpt-5.4"
            model_reasoning_effort = "xhigh"
            approval_policy = "on-request"
            """,
            Encoding.UTF8);

        var claudeDefaults = AgentSessionStatusTracker.ReadLocalConfigDefaults(AgentType.Claude, null, _tempDir);
        Assert.Equal(AgentExecutionMode.AcceptEdits, claudeDefaults.Mode);
        Assert.Equal("claude-opus-4-6", claudeDefaults.Model);
        Assert.Equal("high", claudeDefaults.Effort);

        var codexDefaults = AgentSessionStatusTracker.ReadLocalConfigDefaults(AgentType.Codex, null, _tempDir);
        Assert.Equal(AgentExecutionMode.Default, codexDefaults.Mode);
        Assert.Equal("gpt-5.4", codexDefaults.Model);
        Assert.Equal("xhigh", codexDefaults.Effort);
    }

    [Fact]
    public void TerminalTabViewModel_ExposesBottomRightStatusBarProperties()
    {
        var fakeFactory = new FakePowerShellSessionFactory();
        var vm = new TerminalTabViewModel(
            "term:status-test",
            "Terminal",
            _tempDir,
            fakeFactory,
            new ImmediateUiDispatcher(),
            new Dictionary<string, string>(),
            overrideLaunchCommand: "claude --permission-mode plan --model claude-opus-4-6 --effort high");

        Assert.True(vm.HasAgentStatusBar);
        Assert.Equal("PLAN", vm.SessionModeLabel);
        Assert.Equal("plan", vm.SessionModeColorKey);
        Assert.Equal("Opus 4.6", vm.SessionModelText);
        Assert.Equal("high", vm.SessionEffortLabel);
        Assert.Equal("high", vm.SessionEffortColorKey);

        vm.ApplyHookSessionTelemetry("auto", "claude-sonnet-4-6", "medium");
        Assert.Equal("AUTO", vm.SessionModeLabel);
        Assert.Equal("auto", vm.SessionModeColorKey);
        Assert.Equal("Sonnet 4.6", vm.SessionModelText);
        Assert.Equal("medium", vm.SessionEffortLabel);

        vm.UpdateDetectedAgent(null);
        Assert.False(vm.HasAgentStatusBar);
    }

    [Fact]
    public async Task HookProcessor_ForwardsPermissionModeModelAndEffortToTelemetryCallback()
    {
        var state = new WorkspaceStateService(new FakeGitService(), seedData: null);
        var project = await state.RegisterLocalProjectAsync(_tempDir, activeWorkId: null);
        var contexts = new WorktreeContextService(Path.Combine(_tempDir, "contexts"));
        var processor = new AgentHookProcessor(state, contexts);

        string? gotTermKey = null;
        string? gotMode = null;
        string? gotModel = null;
        string? gotEffort = null;
        processor.SessionTelemetryObserved = (termKey, _, _, _, mode, model, effort) =>
        {
            gotTermKey = termKey;
            gotMode = mode;
            gotModel = model;
            gotEffort = effort;
        };

        var resp = processor.Handle(new AgentHookEventRequest(
            Event: "session_start",
            AgentType: "claude",
            Cwd: project.RootPath,
            TerminalKey: "pwsh:demo",
            PermissionMode: "plan",
            Model: "claude-opus-4-6",
            Effort: "high"));

        Assert.True(resp.Matched);
        Assert.Equal("pwsh:demo", gotTermKey);
        Assert.Equal("plan", gotMode);
        Assert.Equal("claude-opus-4-6", gotModel);
        Assert.Equal("high", gotEffort);
    }

    [Fact]
    public void TuiPaneFooter_RendersRightAlignedColoredStatusWithinExactWidth()
    {
        var status = new AgentSessionStatus(AgentExecutionMode.Plan, "claude-opus-4-6", "high");
        var wide = PylonTuiApp.BuildPaneFooterAnsi(60, status);
        var frame = TuiScreenFrame.FromAnsi(60, 1, wide, 1, 1, false);

        var row = ExtractRow(frame, 0);
        Assert.Equal(60, row.Length);
        Assert.EndsWith(" ● PLAN  · Opus 4.6 · high ", row);
        Assert.StartsWith("   ", row); // right-aligned with leading spaces
        Assert.Contains("\x1b[38;2;56;189;248m", wide); // Plan sky blue
        Assert.Contains("\x1b[38;2;245;158;11m", wide); // High effort amber

        // Narrow pane never overflows width.
        var narrow = PylonTuiApp.BuildPaneFooterAnsi(16, status);
        var narrowFrame = TuiScreenFrame.FromAnsi(16, 1, narrow, 1, 1, false);
        var narrowRow = ExtractRow(narrowFrame, 0);
        Assert.Equal(16, narrowRow.Length);
    }

    private static string ExtractRow(TuiScreenFrame frame, int row)
    {
        var sb = new StringBuilder(frame.Width);
        for (var c = 0; c < frame.Width; c++)
        {
            var cell = frame[row, c];
            if (cell.IsContinuation) continue;
            sb.Append(string.IsNullOrEmpty(cell.Glyph) ? " " : cell.Glyph);
        }

        return sb.ToString();
    }
}
