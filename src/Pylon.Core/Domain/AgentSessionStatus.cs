using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Pylon.Core.Terminal;

namespace Pylon.Core.Domain;

/// <summary>
/// Execution/permission mode of an active agent session (e.g. auto, plan, accept edits, default).
/// </summary>
public enum AgentExecutionMode
{
    Unknown,
    Default,
    AcceptEdits,
    Auto,
    Plan,
    BypassPermissions,
    DontAsk,
    ReadOnly
}

/// <summary>
/// Snapshot of the active agent's current execution mode, model, and reasoning effort
/// shown in the bottom-right footer of both GUI and TUI panes.
/// </summary>
public sealed record AgentSessionStatus(
    AgentExecutionMode Mode,
    string? Model,
    string? Effort)
{
    public static readonly AgentSessionStatus Empty = new(AgentExecutionMode.Unknown, null, null);

    public bool HasMode => Mode != AgentExecutionMode.Unknown;
    public bool HasModel => !string.IsNullOrWhiteSpace(Model);
    public bool HasEffort => !string.IsNullOrWhiteSpace(Effort);
    public bool HasAny => HasMode || HasModel || HasEffort;

    public string? ModeLabel => Mode switch
    {
        AgentExecutionMode.Auto => "AUTO",
        AgentExecutionMode.Plan => "PLAN",
        AgentExecutionMode.AcceptEdits => "ACCEPT EDITS",
        AgentExecutionMode.BypassPermissions => "BYPASS",
        AgentExecutionMode.DontAsk => "DONT ASK",
        AgentExecutionMode.ReadOnly => "READ ONLY",
        AgentExecutionMode.Default => "DEFAULT",
        _ => null
    };

    public string ModeColorKey => Mode switch
    {
        AgentExecutionMode.Auto => "auto",
        AgentExecutionMode.Plan => "plan",
        AgentExecutionMode.AcceptEdits => "acceptEdits",
        AgentExecutionMode.BypassPermissions => "bypass",
        AgentExecutionMode.DontAsk => "dontAsk",
        AgentExecutionMode.ReadOnly => "readOnly",
        AgentExecutionMode.Default => "default",
        _ => string.Empty
    };

    public string? DisplayModel => FormatDisplayModel(Model);

    public string? EffortLabel => NormalizeEffort(Effort);

    public string EffortColorKey => EffortLabel ?? string.Empty;

    public static AgentExecutionMode ParseMode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return AgentExecutionMode.Unknown;
        }

        var normalized = raw.Trim().ToLowerInvariant();
        return normalized switch
        {
            "auto" or "auto-edit" or "auto_edit" or "autoedit" or "full-auto" or "full_auto" or "full auto" or "auto mode" or "auto-accept" => AgentExecutionMode.Auto,
            "plan" or "plan mode" or "plan-mode" => AgentExecutionMode.Plan,
            "acceptedits" or "accept-edits" or "accept_edits" or "accept edits" => AgentExecutionMode.AcceptEdits,
            "bypasspermissions" or "bypass-permissions" or "bypass_permissions" or "bypass permissions" or "bypass" or "danger-full-access" or "yolo" or "never" => AgentExecutionMode.BypassPermissions,
            "dontask" or "dont-ask" or "dont_ask" or "don't ask" or "dont ask" => AgentExecutionMode.DontAsk,
            "readonly" or "read-only" or "read_only" or "read only" => AgentExecutionMode.ReadOnly,
            "default" or "ask" or "on-request" or "on-failure" or "suggest" or "untrusted" or "normal" => AgentExecutionMode.Default,
            _ => AgentExecutionMode.Unknown
        };
    }

    public static string? NormalizeEffort(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var normalized = raw.Trim().ToLowerInvariant();
        return normalized switch
        {
            "minimal" or "min" => "minimal",
            "low" => "low",
            "medium" or "med" => "medium",
            "high" => "high",
            "xhigh" or "extra-high" or "extra_high" or "extrahigh" => "xhigh",
            "max" => "max",
            "auto" => "auto",
            _ => null
        };
    }

    public static string? FormatDisplayModel(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        if (trimmed.Equals("default", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // Strip trailing YYYYMMDD date suffix (e.g. claude-sonnet-4-6-20260514 -> claude-sonnet-4-6).
        if (trimmed.Length > 9 && trimmed[^9] == '-' && trimmed[^8..].All(char.IsDigit))
        {
            trimmed = trimmed[..^9];
        }

        // Prettify Claude API model ids: claude-opus-4-6 -> Opus 4.6, claude-sonnet-4-5 -> Sonnet 4.5.
        var claudeMatch = ClaudeModelIdRegex().Match(trimmed);
        if (claudeMatch.Success)
        {
            var family = claudeMatch.Groups["family"].Value;
            var familyTitle = char.ToUpperInvariant(family[0]) + family[1..].ToLowerInvariant();
            var version = claudeMatch.Groups["ver"].Value.Replace('-', '.');
            var suffix = claudeMatch.Groups["suffix"].Value;
            return string.IsNullOrEmpty(suffix)
                ? $"{familyTitle} {version}"
                : $"{familyTitle} {version}{suffix}";
        }

        return trimmed;
    }

    private static readonly Regex ClaudeModelIdRegexField = new(
        @"^claude-(?<family>opus|sonnet|haiku)-(?<ver>\d+(?:[.-]\d+)*)(?<suffix>(?:\[[^\]]+\]|\s*\([^)]+\))?)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static Regex ClaudeModelIdRegex() => ClaudeModelIdRegexField;
}

/// <summary>
/// Tracks the active agent's mode, model, and effort for a single terminal session
/// by combining CLI launch flags, typed slash commands, local agent config defaults,
/// Pylon hook telemetry, and live VT screen buffer inspection.
/// </summary>
public sealed class AgentSessionStatusTracker
{
    private readonly object _sync = new();
    private readonly Func<AgentType, string?, AgentSessionStatus> _configReader;
    private readonly StringBuilder _typedLine = new();

    private AgentType? _activeAgent;
    private string? _workingDirectory;

    private AgentSessionStatus _configDefaults = AgentSessionStatus.Empty;
    private AgentSessionStatus _commandStatus = AgentSessionStatus.Empty;
    private AgentSessionStatus _hookStatus = AgentSessionStatus.Empty;

    private AgentExecutionMode _screenMode = AgentExecutionMode.Unknown;
    private string? _screenFooterModel;
    private string? _screenFooterEffort;
    private string? _lastBannerModel;
    private string? _lastBannerEffort;
    private string? _explicitModel;
    private string? _explicitEffort;

    public AgentSessionStatus Current { get; private set; } = AgentSessionStatus.Empty;

    public AgentSessionStatusTracker(Func<AgentType, string?, AgentSessionStatus>? configReader = null)
    {
        _configReader = configReader ?? ReadLocalConfigDefaults;
    }

    public bool SetActiveAgent(AgentType? agent, string? workingDirectory = null)
    {
        lock (_sync)
        {
            if (!string.IsNullOrWhiteSpace(workingDirectory))
            {
                _workingDirectory = workingDirectory;
            }

            if (_activeAgent == agent)
            {
                return false;
            }

            _activeAgent = agent;
            if (!agent.HasValue)
            {
                ResetLocked();
                return RecomputeLocked();
            }

            _screenMode = AgentExecutionMode.Unknown;
            _screenFooterModel = null;
            _screenFooterEffort = null;
            _lastBannerModel = null;
            _lastBannerEffort = null;
            _configDefaults = SafeReadDefaults(agent.Value, _workingDirectory);
            return RecomputeLocked();
        }
    }

    public bool OnLaunchCommand(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return false;
        }

        var parsed = ParseCommandLine(commandLine);
        if (!parsed.HasAny)
        {
            return false;
        }

        lock (_sync)
        {
            _commandStatus = MergeNonEmpty(_commandStatus, parsed);
            if (!string.IsNullOrWhiteSpace(parsed.Model)) _explicitModel = parsed.Model;
            if (!string.IsNullOrWhiteSpace(parsed.Effort)) _explicitEffort = parsed.Effort;
            return RecomputeLocked();
        }
    }

    public bool OnInput(string data)
    {
        if (string.IsNullOrEmpty(data))
        {
            return false;
        }

        var cleaned = data.Replace("\x1b[200~", string.Empty, StringComparison.Ordinal)
                          .Replace("\x1b[201~", string.Empty, StringComparison.Ordinal);

        var changed = false;
        lock (_sync)
        {
            for (var i = 0; i < cleaned.Length; i++)
            {
                var ch = cleaned[i];
                if (ch == '\x1b')
                {
                    if (TryConsumeWin32InputChar(cleaned, ref i, out var decodedChar, out var isEnter, out var isBackspace, out var isReset))
                    {
                        if (isReset)
                        {
                            _typedLine.Clear();
                        }
                        else if (isBackspace)
                        {
                            if (_typedLine.Length > 0) _typedLine.Length--;
                        }
                        else if (isEnter)
                        {
                            changed |= SubmitTypedLineLocked();
                        }
                        else if (decodedChar != '\0' && _typedLine.Length < 256)
                        {
                            _typedLine.Append(decodedChar);
                        }

                        continue;
                    }

                    _typedLine.Clear();
                    break;
                }

                if (ch is '\r' or '\n')
                {
                    changed |= SubmitTypedLineLocked();
                }
                else if (ch is '\b' or '\x7f')
                {
                    if (_typedLine.Length > 0) _typedLine.Length--;
                }
                else if (ch is '\x03' or '\t')
                {
                    _typedLine.Clear();
                }
                else if (!char.IsControl(ch) && _typedLine.Length < 256)
                {
                    _typedLine.Append(ch);
                }
            }
        }

        return changed;
    }

    public bool OnHookTelemetry(string? permissionMode, string? model, string? effort)
    {
        var parsedMode = AgentSessionStatus.ParseMode(permissionMode);
        var cleanModel = CleanModelToken(model);
        var cleanEffort = AgentSessionStatus.NormalizeEffort(effort);
        if (parsedMode == AgentExecutionMode.Unknown && cleanModel is null && cleanEffort is null)
        {
            return false;
        }

        lock (_sync)
        {
            _hookStatus = new AgentSessionStatus(
                parsedMode != AgentExecutionMode.Unknown ? parsedMode : _hookStatus.Mode,
                cleanModel ?? _hookStatus.Model,
                cleanEffort ?? _hookStatus.Effort);

            if (parsedMode != AgentExecutionMode.Unknown)
            {
                _screenMode = parsedMode;
            }

            if (cleanModel is not null)
            {
                _explicitModel = cleanModel;
                _screenFooterModel = null;
            }

            if (cleanEffort is not null)
            {
                _explicitEffort = cleanEffort;
                _screenFooterEffort = null;
            }

            return RecomputeLocked();
        }
    }

    public bool UpdateFromScreen(VtScreenBuffer screen, AgentType? activeAgent, string? workingDirectory = null)
    {
        if (activeAgent is null)
        {
            return SetActiveAgent(null, workingDirectory);
        }

        var lines = new string[screen.Rows];
        for (var r = 0; r < screen.Rows; r++)
        {
            lines[r] = screen.GetRowText(r);
        }

        return UpdateFromScreenLines(lines, activeAgent, workingDirectory);
    }

    public bool UpdateFromScreenLines(IReadOnlyList<string> screenLines, AgentType? activeAgent, string? workingDirectory = null)
    {
        var agentChanged = SetActiveAgent(activeAgent, workingDirectory);
        if (!activeAgent.HasValue)
        {
            return agentChanged;
        }

        var inspection = InspectScreen(screenLines, activeAgent.Value);
        lock (_sync)
        {
            if (inspection.Mode != AgentExecutionMode.Unknown)
            {
                _screenMode = inspection.Mode;
            }

            if (!string.IsNullOrWhiteSpace(inspection.FooterModel))
            {
                _screenFooterModel = inspection.FooterModel;
            }

            if (!string.IsNullOrWhiteSpace(inspection.FooterEffort))
            {
                _screenFooterEffort = inspection.FooterEffort;
            }

            if (!string.IsNullOrWhiteSpace(inspection.BannerModel) &&
                !string.Equals(inspection.BannerModel, _lastBannerModel, StringComparison.OrdinalIgnoreCase))
            {
                _lastBannerModel = inspection.BannerModel;
                if (string.IsNullOrWhiteSpace(_explicitModel))
                {
                    _explicitModel = inspection.BannerModel;
                }
            }

            if (!string.IsNullOrWhiteSpace(inspection.BannerEffort) &&
                !string.Equals(inspection.BannerEffort, _lastBannerEffort, StringComparison.OrdinalIgnoreCase))
            {
                _lastBannerEffort = inspection.BannerEffort;
                if (string.IsNullOrWhiteSpace(_explicitEffort))
                {
                    _explicitEffort = inspection.BannerEffort;
                }
            }

            if (!string.IsNullOrWhiteSpace(inspection.ConfirmationModel))
            {
                _explicitModel = inspection.ConfirmationModel;
                _screenFooterModel = inspection.ConfirmationModel;
            }

            if (!string.IsNullOrWhiteSpace(inspection.ConfirmationEffort))
            {
                _explicitEffort = inspection.ConfirmationEffort;
                _screenFooterEffort = inspection.ConfirmationEffort;
            }

            return RecomputeLocked() || agentChanged;
        }
    }

    public bool Reset()
    {
        lock (_sync)
        {
            _activeAgent = null;
            ResetLocked();
            return RecomputeLocked();
        }
    }

    private void ResetLocked()
    {
        _typedLine.Clear();
        _configDefaults = AgentSessionStatus.Empty;
        _commandStatus = AgentSessionStatus.Empty;
        _hookStatus = AgentSessionStatus.Empty;
        _screenMode = AgentExecutionMode.Unknown;
        _screenFooterModel = null;
        _screenFooterEffort = null;
        _lastBannerModel = null;
        _lastBannerEffort = null;
        _explicitModel = null;
        _explicitEffort = null;
    }

    private bool SubmitTypedLineLocked()
    {
        var line = _typedLine.ToString().Trim();
        _typedLine.Clear();
        if (string.IsNullOrWhiteSpace(line))
        {
            return false;
        }

        // In-session slash commands (/effort high, /model opus, /plan)
        if (line.StartsWith('/'))
        {
            var slash = ParseSlashCommand(line);
            if (!slash.HasAny)
            {
                return false;
            }

            if (slash.Mode != AgentExecutionMode.Unknown)
            {
                _screenMode = slash.Mode;
                _commandStatus = _commandStatus with { Mode = slash.Mode };
            }

            if (!string.IsNullOrWhiteSpace(slash.Model))
            {
                _explicitModel = slash.Model;
                _screenFooterModel = slash.Model;
                _commandStatus = _commandStatus with { Model = slash.Model };
            }

            if (!string.IsNullOrWhiteSpace(slash.Effort))
            {
                _explicitEffort = slash.Effort;
                _screenFooterEffort = slash.Effort;
                _commandStatus = _commandStatus with { Effort = slash.Effort };
            }

            return RecomputeLocked();
        }

        // Shell launch command (e.g. claude --permission-mode plan --model opus --effort high)
        if (AgentPresenceTracker.ParseAgentFromCommandLine(line).HasValue)
        {
            var parsed = ParseCommandLine(line);
            if (parsed.HasAny)
            {
                _commandStatus = MergeNonEmpty(_commandStatus, parsed);
                if (!string.IsNullOrWhiteSpace(parsed.Model)) _explicitModel = parsed.Model;
                if (!string.IsNullOrWhiteSpace(parsed.Effort)) _explicitEffort = parsed.Effort;
                return RecomputeLocked();
            }
        }

        return false;
    }

    private bool RecomputeLocked()
    {
        AgentSessionStatus next;
        if (!_activeAgent.HasValue)
        {
            next = AgentSessionStatus.Empty;
        }
        else
        {
            var mode = FirstKnown(_screenMode, _hookStatus.Mode, _commandStatus.Mode, _configDefaults.Mode);
            var model = FirstNonEmpty(_screenFooterModel, _explicitModel, _hookStatus.Model, _commandStatus.Model, _configDefaults.Model);
            var effort = FirstNonEmpty(_screenFooterEffort, _explicitEffort, _hookStatus.Effort, _commandStatus.Effort, _configDefaults.Effort);
            next = new AgentSessionStatus(mode, model, effort);
        }

        if (Equals(Current, next))
        {
            return false;
        }

        Current = next;
        return true;
    }

    private AgentSessionStatus SafeReadDefaults(AgentType agent, string? workingDirectory)
    {
        try
        {
            return _configReader(agent, workingDirectory);
        }
        catch
        {
            return AgentSessionStatus.Empty;
        }
    }

    public static AgentSessionStatus ParseSlashCommand(string line)
    {
        var trimmed = line.Trim();
        if (!trimmed.StartsWith('/'))
        {
            return AgentSessionStatus.Empty;
        }

        var parts = trimmed.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return AgentSessionStatus.Empty;
        }

        var cmd = parts[0].ToLowerInvariant();
        if (cmd == "/plan")
        {
            return new AgentSessionStatus(AgentExecutionMode.Plan, null, null);
        }

        if (cmd == "/effort" && parts.Length >= 2)
        {
            var eff = AgentSessionStatus.NormalizeEffort(parts[1]);
            return eff is not null ? new AgentSessionStatus(AgentExecutionMode.Unknown, null, eff) : AgentSessionStatus.Empty;
        }

        if (cmd == "/model" && parts.Length >= 2)
        {
            var model = CleanModelToken(parts[1]);
            return model is not null ? new AgentSessionStatus(AgentExecutionMode.Unknown, model, null) : AgentSessionStatus.Empty;
        }

        if (cmd is "/mode" or "/permissions" && parts.Length >= 2)
        {
            var mode = AgentSessionStatus.ParseMode(string.Join(' ', parts.Skip(1)));
            return mode != AgentExecutionMode.Unknown ? new AgentSessionStatus(mode, null, null) : AgentSessionStatus.Empty;
        }

        return AgentSessionStatus.Empty;
    }

    public static AgentSessionStatus ParseCommandLine(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return AgentSessionStatus.Empty;
        }

        var tokens = SplitArgs(commandLine);
        var mode = AgentExecutionMode.Unknown;
        string? model = null;
        string? effort = null;

        for (var i = 0; i < tokens.Count; i++)
        {
            var tok = tokens[i];
            var next = i + 1 < tokens.Count ? tokens[i + 1] : null;

            if (tok.Equals("--dangerously-skip-permissions", StringComparison.OrdinalIgnoreCase) ||
                tok.Equals("--yolo", StringComparison.OrdinalIgnoreCase))
            {
                mode = AgentExecutionMode.BypassPermissions;
                continue;
            }

            if (tok.Equals("--full-auto", StringComparison.OrdinalIgnoreCase))
            {
                mode = AgentExecutionMode.Auto;
                continue;
            }

            if (TryReadFlagValue(tok, next, "--permission-mode", out var permVal, ref i) ||
                TryReadFlagValue(tok, next, "--mode", out permVal, ref i) ||
                TryReadFlagValue(tok, next, "--ask-for-approval", out permVal, ref i) ||
                TryReadFlagValue(tok, next, "-a", out permVal, ref i))
            {
                var parsed = AgentSessionStatus.ParseMode(permVal);
                if (parsed != AgentExecutionMode.Unknown)
                {
                    mode = parsed;
                }
                continue;
            }

            if (TryReadFlagValue(tok, next, "--sandbox", out var sandboxVal, ref i) ||
                TryReadFlagValue(tok, next, "-s", out sandboxVal, ref i))
            {
                var parsed = AgentSessionStatus.ParseMode(sandboxVal);
                if (parsed != AgentExecutionMode.Unknown && mode == AgentExecutionMode.Unknown)
                {
                    mode = parsed;
                }
                continue;
            }

            if (TryReadFlagValue(tok, next, "--model", out var modelVal, ref i) ||
                TryReadFlagValue(tok, next, "-m", out modelVal, ref i))
            {
                model = CleanModelToken(modelVal) ?? model;
                continue;
            }

            if (TryReadFlagValue(tok, next, "--effort", out var effortVal, ref i))
            {
                effort = AgentSessionStatus.NormalizeEffort(effortVal) ?? effort;
                continue;
            }

            if (TryReadFlagValue(tok, next, "-c", out var cfgVal, ref i) ||
                TryReadFlagValue(tok, next, "--config", out cfgVal, ref i))
            {
                var eq = cfgVal?.IndexOf('=') ?? -1;
                if (eq > 0 && cfgVal is not null)
                {
                    var key = cfgVal[..eq].Trim().ToLowerInvariant();
                    var val = cfgVal[(eq + 1)..].Trim().Trim('"', '\'');
                    if (key is "model_reasoning_effort" or "reasoning_effort" or "effort")
                    {
                        effort = AgentSessionStatus.NormalizeEffort(val) ?? effort;
                    }
                    else if (key == "model")
                    {
                        model = CleanModelToken(val) ?? model;
                    }
                    else if (key is "approval_policy" or "sandbox_mode")
                    {
                        var parsed = AgentSessionStatus.ParseMode(val);
                        if (parsed != AgentExecutionMode.Unknown)
                        {
                            mode = parsed;
                        }
                    }
                }
            }
        }

        return new AgentSessionStatus(mode, model, effort);
    }

    public readonly record struct ScreenInspectionResult(
        AgentExecutionMode Mode,
        string? FooterModel,
        string? FooterEffort,
        string? BannerModel,
        string? BannerEffort,
        string? ConfirmationModel,
        string? ConfirmationEffort);

    public static ScreenInspectionResult InspectScreen(IReadOnlyList<string> screenLines, AgentType agent)
    {
        if (screenLines.Count == 0)
        {
            return default;
        }

        // Collect non-empty lines while preserving order.
        var nonEmpty = new List<string>(screenLines.Count);
        for (var i = 0; i < screenLines.Count; i++)
        {
            var line = screenLines[i]?.Trim();
            if (!string.IsNullOrWhiteSpace(line))
            {
                nonEmpty.Add(line);
            }
        }

        if (nonEmpty.Count == 0)
        {
            return default;
        }

        var bottomStart = Math.Max(0, nonEmpty.Count - 8);
        var topEnd = Math.Min(nonEmpty.Count, 12);

        var mode = AgentExecutionMode.Unknown;
        string? footerModel = null;
        string? footerEffort = null;
        string? bannerModel = null;
        string? bannerEffort = null;
        string? confirmModel = null;
        string? confirmEffort = null;

        var sawClaudePromptFooter = false;

        // 1. Scan bottom lines bottom-up for active status bar (mode, model, effort).
        for (var i = nonEmpty.Count - 1; i >= bottomStart; i--)
        {
            var line = nonEmpty[i];

            if (mode == AgentExecutionMode.Unknown)
            {
                mode = DetectModeInFooterLine(line, agent);
            }

            if (agent == AgentType.Claude &&
                (line.Contains("? for shortcuts", StringComparison.OrdinalIgnoreCase) ||
                 line.Contains("shift+tab to cycle", StringComparison.OrdinalIgnoreCase)))
            {
                sawClaudePromptFooter = true;
            }

            var (m, e) = DetectModelAndEffortInLine(line, agent, isFooter: true);
            footerModel ??= m;
            footerEffort ??= e;
        }

        // Claude Code hides the mode badge in Default mode, showing only "? for shortcuts".
        if (agent == AgentType.Claude && mode == AgentExecutionMode.Unknown && sawClaudePromptFooter)
        {
            mode = AgentExecutionMode.Default;
        }

        // 2. Scan recent lines for explicit confirmation messages ("Set model to ...", "Set effort level to ...").
        var confirmStart = Math.Max(0, nonEmpty.Count - 20);
        for (var i = nonEmpty.Count - 1; i >= confirmStart; i--)
        {
            var line = nonEmpty[i];
            if (confirmModel is null)
            {
                var cm = ModelSetConfirmRegex().Match(line);
                if (cm.Success)
                {
                    confirmModel = CleanModelToken(cm.Groups["val"].Value);
                }
            }

            if (confirmEffort is null)
            {
                var ce = EffortSetConfirmRegex().Match(line);
                if (ce.Success)
                {
                    confirmEffort = AgentSessionStatus.NormalizeEffort(ce.Groups["val"].Value);
                }
            }
        }

        // 3. Scan top lines (startup banner) as fallback for model & effort.
        for (var i = 0; i < topEnd; i++)
        {
            var (m, e) = DetectModelAndEffortInLine(nonEmpty[i], agent, isFooter: false);
            bannerModel ??= m;
            bannerEffort ??= e;
        }

        return new ScreenInspectionResult(mode, footerModel, footerEffort, bannerModel, bannerEffort, confirmModel, confirmEffort);
    }

    private static AgentExecutionMode DetectModeInFooterLine(string line, AgentType agent)
    {
        if (agent == AgentType.Claude)
        {
            if (ClaudePlanFooterRegex().IsMatch(line)) return AgentExecutionMode.Plan;
            if (ClaudeAcceptEditsFooterRegex().IsMatch(line)) return AgentExecutionMode.AcceptEdits;
            if (ClaudeAutoFooterRegex().IsMatch(line)) return AgentExecutionMode.Auto;
            if (ClaudeBypassFooterRegex().IsMatch(line)) return AgentExecutionMode.BypassPermissions;
            if (ClaudeDontAskFooterRegex().IsMatch(line)) return AgentExecutionMode.DontAsk;
            return AgentExecutionMode.Unknown;
        }

        if (agent == AgentType.Codex)
        {
            if (CodexPlanFooterRegex().IsMatch(line)) return AgentExecutionMode.Plan;
            if (CodexBypassFooterRegex().IsMatch(line)) return AgentExecutionMode.BypassPermissions;
            if (CodexAutoFooterRegex().IsMatch(line)) return AgentExecutionMode.Auto;
            if (CodexReadOnlyFooterRegex().IsMatch(line)) return AgentExecutionMode.ReadOnly;
            if (CodexDefaultFooterRegex().IsMatch(line)) return AgentExecutionMode.Default;
            return AgentExecutionMode.Unknown;
        }

        if (agent == AgentType.Agy)
        {
            if (AgyPlanFooterRegex().IsMatch(line)) return AgentExecutionMode.Plan;
            if (AgyAcceptEditsFooterRegex().IsMatch(line)) return AgentExecutionMode.AcceptEdits;
            if (AgyAutoFooterRegex().IsMatch(line)) return AgentExecutionMode.Auto;
            if (AgyBypassFooterRegex().IsMatch(line)) return AgentExecutionMode.BypassPermissions;
            if (AgyDefaultFooterRegex().IsMatch(line)) return AgentExecutionMode.Default;
            return AgentExecutionMode.Unknown;
        }

        return AgentExecutionMode.Unknown;
    }

    private static (string? Model, string? Effort) DetectModelAndEffortInLine(string line, AgentType agent, bool isFooter)
    {
        string? model = null;
        string? effort = null;

        // Explicit key-value lines (Codex banner: "model: gpt-5.4", "reasoning effort: high", etc.)
        var kvModel = KeyValueModelRegex().Match(line);
        if (kvModel.Success)
        {
            model = CleanModelToken(kvModel.Groups["val"].Value);
        }

        var kvEffort = KeyValueEffortRegex().Match(line);
        if (kvEffort.Success)
        {
            effort = AgentSessionStatus.NormalizeEffort(kvEffort.Groups["val"].Value);
        }

        if (agent == AgentType.Claude)
        {
            if (model is null)
            {
                var idMatch = ClaudeIdInTextRegex().Match(line);
                if (idMatch.Success)
                {
                    model = idMatch.Value.Trim();
                }
                else
                {
                    var nameMatch = ClaudeNameInTextRegex().Match(line);
                    if (nameMatch.Success)
                    {
                        var fam = nameMatch.Groups["family"].Value;
                        var ver = nameMatch.Groups["ver"].Value;
                        model = $"{char.ToUpperInvariant(fam[0])}{fam[1..].ToLowerInvariant()} {ver}";
                    }
                }
            }

            if (effort is null)
            {
                var effMatch = EffortWordRegex().Match(line);
                if (effMatch.Success)
                {
                    effort = AgentSessionStatus.NormalizeEffort(effMatch.Groups["val"].Value);
                }
                else if (model is not null || isFooter)
                {
                    var sepMatch = SeparatedEffortRegex().Match(line);
                    if (sepMatch.Success)
                    {
                        effort = AgentSessionStatus.NormalizeEffort(sepMatch.Groups["val"].Value);
                    }
                }
            }
        }
        else if (agent == AgentType.Codex)
        {
            var codexMatch = CodexModelEffortRegex().Match(line);
            if (codexMatch.Success)
            {
                model ??= CleanModelToken(codexMatch.Groups["model"].Value);
                if (codexMatch.Groups["effort"].Success)
                {
                    effort ??= AgentSessionStatus.NormalizeEffort(codexMatch.Groups["effort"].Value);
                }
            }

            if (effort is null)
            {
                var effMatch = EffortWordRegex().Match(line);
                if (effMatch.Success)
                {
                    effort = AgentSessionStatus.NormalizeEffort(effMatch.Groups["val"].Value);
                }
            }
        }
        else if (agent == AgentType.Agy)
        {
            var agyMatch = AgyModelEffortRegex().Match(line);
            if (agyMatch.Success)
            {
                model ??= CleanModelToken(agyMatch.Groups["model"].Value);
                if (agyMatch.Groups["effort"].Success)
                {
                    effort ??= AgentSessionStatus.NormalizeEffort(agyMatch.Groups["effort"].Value);
                }
            }

            if (effort is null)
            {
                var effMatch = EffortWordRegex().Match(line);
                if (effMatch.Success)
                {
                    effort = AgentSessionStatus.NormalizeEffort(effMatch.Groups["val"].Value);
                }
                else if (model is not null || isFooter)
                {
                    var sepMatch = SeparatedEffortRegex().Match(line);
                    if (sepMatch.Success)
                    {
                        effort = AgentSessionStatus.NormalizeEffort(sepMatch.Groups["val"].Value);
                    }
                }
            }
        }

        return (model, effort);
    }

    public static AgentSessionStatus ReadLocalConfigDefaults(AgentType agent, string? workingDirectory, string? userProfileOverride = null)
    {
        var profile = string.IsNullOrWhiteSpace(userProfileOverride)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : userProfileOverride;

        return agent switch
        {
            AgentType.Claude => ReadClaudeDefaults(profile, workingDirectory),
            AgentType.Codex => ReadCodexDefaults(profile),
            AgentType.Agy => ReadAgyDefaults(profile),
            _ => AgentSessionStatus.Empty
        };
    }

    private static AgentSessionStatus ReadLocalConfigDefaults(AgentType agent, string? workingDirectory) =>
        ReadLocalConfigDefaults(agent, workingDirectory, userProfileOverride: null);

    private static AgentSessionStatus ReadClaudeDefaults(string profile, string? workingDirectory)
    {
        var mode = AgentExecutionMode.Default;
        string? model = null;
        string? effort = null;

        var paths = new List<string> { Path.Combine(profile, ".claude", "settings.json") };
        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            paths.Add(Path.Combine(workingDirectory, ".claude", "settings.json"));
            paths.Add(Path.Combine(workingDirectory, ".claude", "settings.local.json"));
        }

        foreach (var path in paths)
        {
            if (!File.Exists(path))
            {
                continue;
            }

            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (root.TryGetProperty("model", out var modelEl) && modelEl.ValueKind == JsonValueKind.String)
                {
                    model = CleanModelToken(modelEl.GetString()) ?? model;
                }

                if (root.TryGetProperty("effortLevel", out var effEl) && effEl.ValueKind == JsonValueKind.String)
                {
                    effort = AgentSessionStatus.NormalizeEffort(effEl.GetString()) ?? effort;
                }
                else if (root.TryGetProperty("effort", out var eff2El) && eff2El.ValueKind == JsonValueKind.String)
                {
                    effort = AgentSessionStatus.NormalizeEffort(eff2El.GetString()) ?? effort;
                }

                if (root.TryGetProperty("permissions", out var permsEl) &&
                    permsEl.ValueKind == JsonValueKind.Object &&
                    permsEl.TryGetProperty("defaultMode", out var defModeEl) &&
                    defModeEl.ValueKind == JsonValueKind.String)
                {
                    var parsed = AgentSessionStatus.ParseMode(defModeEl.GetString());
                    if (parsed != AgentExecutionMode.Unknown)
                    {
                        mode = parsed;
                    }
                }
            }
            catch
            {
                // Ignore unreadable or invalid settings files.
            }
        }

        return new AgentSessionStatus(mode, model, effort);
    }

    private static AgentSessionStatus ReadCodexDefaults(string profile)
    {
        var path = Path.Combine(profile, ".codex", "config.toml");
        if (!File.Exists(path))
        {
            return new AgentSessionStatus(AgentExecutionMode.Default, null, null);
        }

        var mode = AgentExecutionMode.Default;
        string? model = null;
        string? effort = null;

        try
        {
            foreach (var rawLine in File.ReadLines(path, Encoding.UTF8))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith('#'))
                {
                    continue;
                }

                if (line.StartsWith('['))
                {
                    break; // Root section ended.
                }

                var eq = line.IndexOf('=');
                if (eq <= 0)
                {
                    continue;
                }

                var key = line[..eq].Trim().Trim('"', '\'');
                var rawVal = StripInlineTomlComment(line[(eq + 1)..]).Trim().Trim('"', '\'');
                if (string.IsNullOrWhiteSpace(rawVal))
                {
                    continue;
                }

                if (key.Equals("model", StringComparison.Ordinal))
                {
                    model = CleanModelToken(rawVal) ?? model;
                }
                else if (key.Equals("model_reasoning_effort", StringComparison.Ordinal) ||
                         key.Equals("reasoning_effort", StringComparison.Ordinal))
                {
                    effort = AgentSessionStatus.NormalizeEffort(rawVal) ?? effort;
                }
                else if (key.Equals("approval_policy", StringComparison.Ordinal))
                {
                    var parsed = AgentSessionStatus.ParseMode(rawVal);
                    if (parsed != AgentExecutionMode.Unknown)
                    {
                        mode = parsed;
                    }
                }
                else if (key.Equals("sandbox_mode", StringComparison.Ordinal) && mode == AgentExecutionMode.Default)
                {
                    var parsed = AgentSessionStatus.ParseMode(rawVal);
                    if (parsed is AgentExecutionMode.ReadOnly or AgentExecutionMode.BypassPermissions)
                    {
                        mode = parsed;
                    }
                }
            }
        }
        catch
        {
            // Ignore unreadable config.toml.
        }

        return new AgentSessionStatus(mode, model, effort);
    }

    private static AgentSessionStatus ReadAgyDefaults(string profile)
    {
        var mode = AgentExecutionMode.Default;
        string? model = null;
        string? effort = null;

        string[] paths =
        [
            Path.Combine(profile, ".gemini", "settings.json"),
            Path.Combine(profile, ".gemini", "antigravity-cli", "settings.json")
        ];

        foreach (var path in paths)
        {
            if (!File.Exists(path))
            {
                continue;
            }

            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (root.TryGetProperty("model", out var mEl) && mEl.ValueKind == JsonValueKind.String)
                {
                    model = CleanModelToken(mEl.GetString()) ?? model;
                }

                if ((root.TryGetProperty("effort", out var eEl) || root.TryGetProperty("thinkingLevel", out eEl)) &&
                    eEl.ValueKind == JsonValueKind.String)
                {
                    effort = AgentSessionStatus.NormalizeEffort(eEl.GetString()) ?? effort;
                }

                if ((root.TryGetProperty("mode", out var modeEl) || root.TryGetProperty("permissionMode", out modeEl)) &&
                    modeEl.ValueKind == JsonValueKind.String)
                {
                    var parsed = AgentSessionStatus.ParseMode(modeEl.GetString());
                    if (parsed != AgentExecutionMode.Unknown)
                    {
                        mode = parsed;
                    }
                }
            }
            catch
            {
                // Ignore unreadable settings.
            }
        }

        return new AgentSessionStatus(mode, model, effort);
    }

    private static string StripInlineTomlComment(string value)
    {
        var inQuotes = false;
        var quoteChar = '\0';
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (inQuotes)
            {
                if (c == quoteChar && (i == 0 || value[i - 1] != '\\'))
                {
                    inQuotes = false;
                }
            }
            else if (c is '"' or '\'')
            {
                inQuotes = true;
                quoteChar = c;
            }
            else if (c == '#')
            {
                return value[..i];
            }
        }

        return value;
    }

    private static bool TryReadFlagValue(string token, string? nextToken, string flag, out string? value, ref int index)
    {
        if (token.Equals(flag, StringComparison.OrdinalIgnoreCase))
        {
            if (nextToken is not null && !nextToken.StartsWith('-'))
            {
                value = nextToken;
                index++;
                return true;
            }

            value = null;
            return true;
        }

        var prefix = flag + "=";
        if (token.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            value = token[prefix.Length..].Trim('"', '\'');
            return true;
        }

        value = null;
        return false;
    }

    private static List<string> SplitArgs(string commandLine)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        var quote = '\0';

        foreach (var ch in commandLine)
        {
            if (quote != '\0')
            {
                if (ch == quote)
                {
                    quote = '\0';
                }
                else
                {
                    current.Append(ch);
                }
            }
            else if (ch is '"' or '\'')
            {
                quote = ch;
            }
            else if (char.IsWhiteSpace(ch))
            {
                if (current.Length > 0)
                {
                    result.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(ch);
            }
        }

        if (current.Length > 0)
        {
            result.Add(current.ToString());
        }

        return result;
    }

    private static bool TryConsumeWin32InputChar(
        string text,
        ref int index,
        out char decodedChar,
        out bool isEnter,
        out bool isBackspace,
        out bool isReset)
    {
        decodedChar = '\0';
        isEnter = false;
        isBackspace = false;
        isReset = false;

        if (index + 2 >= text.Length || text[index + 1] != '[')
        {
            return false;
        }

        var end = index + 2;
        while (end < text.Length && (char.IsAsciiDigit(text[end]) || text[end] == ';'))
        {
            end++;
        }

        if (end >= text.Length || text[end] != '_')
        {
            return false;
        }

        var paramSpan = text.AsSpan(index + 2, end - (index + 2));
        index = end;

        Span<int> fields = stackalloc int[6];
        var fieldIdx = 0;
        var cur = 0;
        var hasDigits = false;
        for (var p = 0; p < paramSpan.Length; p++)
        {
            var c = paramSpan[p];
            if (c == ';')
            {
                if (fieldIdx < fields.Length && hasDigits) fields[fieldIdx] = cur;
                fieldIdx++;
                cur = 0;
                hasDigits = false;
            }
            else
            {
                cur = cur * 10 + (c - '0');
                hasDigits = true;
            }
        }

        if (fieldIdx < fields.Length && hasDigits) fields[fieldIdx] = cur;

        var vk = fields[0];
        var uc = fields[2];
        var keyDown = fields[3] != 0;
        var controlState = fields[4];
        if (!keyDown)
        {
            return true;
        }

        // Ignore modifier-only presses.
        if (uc == 0 && vk is 0x10 or 0x11 or 0x12 or 0x14 or 0x5B or 0x5C or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5)
        {
            return true;
        }

        var ctrl = (controlState & 0x000C) != 0;
        var alt = (controlState & 0x0003) != 0;
        var shift = (controlState & 0x0010) != 0;

        if (vk == 0x0D || uc is '\r' or '\n')
        {
            if (shift || ctrl || alt) isReset = true;
            else isEnter = true;
            return true;
        }

        if (vk == 0x08 || uc is '\b' or '\x7f')
        {
            isBackspace = true;
            return true;
        }

        if (ctrl || alt || vk == 0x09 || uc == 0)
        {
            isReset = true;
            return true;
        }

        if (uc >= 0x20 && uc <= 0xFFFF && !char.IsControl((char)uc))
        {
            decodedChar = (char)uc;
        }

        return true;
    }

    private static string? CleanModelToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var cleaned = raw.Trim().Trim('"', '\'', ',', ';', '·', '•', '|', '(', ')');
        if (cleaned.Length == 0 || cleaned.Equals("default", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return cleaned.Length <= 48 ? cleaned : cleaned[..48].TrimEnd();
    }

    private static AgentSessionStatus MergeNonEmpty(AgentSessionStatus existing, AgentSessionStatus incoming) =>
        new(
            incoming.Mode != AgentExecutionMode.Unknown ? incoming.Mode : existing.Mode,
            !string.IsNullOrWhiteSpace(incoming.Model) ? incoming.Model : existing.Model,
            !string.IsNullOrWhiteSpace(incoming.Effort) ? incoming.Effort : existing.Effort);

    private static AgentExecutionMode FirstKnown(params AgentExecutionMode[] modes)
    {
        foreach (var mode in modes)
        {
            if (mode != AgentExecutionMode.Unknown)
            {
                return mode;
            }
        }

        return AgentExecutionMode.Unknown;
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return null;
    }

    // --- Claude Code footer & banner patterns ---
    private static readonly Regex ClaudePlanFooterRegexField = new(@"(?:⏸\s*plan\s+mode|\bplan\s+mode\s+on\b)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ClaudeAcceptEditsFooterRegexField = new(@"(?:⏵⏵\s*accept\s+edits|\baccept\s+edits\s+on\b)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ClaudeAutoFooterRegexField = new(@"(?:⏵⏵\s*auto(?:\s+mode)?|\bauto\s+mode\s+on\b|\bauto-accept\s+on\b)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ClaudeBypassFooterRegexField = new(@"(?:⏵⏵\s*bypass\s+permissions|\bbypass\s+permissions\s+on\b)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ClaudeDontAskFooterRegexField = new(@"(?:\bdon't\s+ask\s+on\b|\bdont\s+ask\s+on\b|\bdontAsk\b)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ClaudeIdInTextRegexField = new(@"\bclaude-(?:opus|sonnet|haiku)-[\w.-]+(?:\[1m\])?", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ClaudeNameInTextRegexField = new(@"\b(?:Claude\s+)?(?<family>Opus|Sonnet|Haiku)\s+(?<ver>\d+(?:\.\d+)?)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // --- Codex CLI footer & banner patterns ---
    private static readonly Regex CodexPlanFooterRegexField = new(@"(?:\bplan\s+mode\b|\[plan\]|·\s*plan\b)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex CodexBypassFooterRegexField = new(@"(?:\bdanger-full-access\b|\bapproval:\s*never\b|\byolo\b)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex CodexAutoFooterRegexField = new(@"(?:\bfull[- ]auto\b|\bauto[- ]edit\b|\bapproval:\s*auto\b|·\s*auto\b)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex CodexReadOnlyFooterRegexField = new(@"(?:\bread[- ]only\b|\bsandbox:\s*read-only\b)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex CodexDefaultFooterRegexField = new(@"(?:\bon-request\b|\bapproval:\s*on-request\b|\bsuggest\b)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex CodexModelEffortRegexField = new(
        @"\b(?<model>(?:gpt-\d+(?:\.\d+)?(?:-[\w.-]+)?|o[134](?:-[\w.-]+)?|codex-[\w.-]+))(?:\s+(?<effort>minimal|low|medium|high|xhigh|max)\b)?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // --- Antigravity CLI (agy) patterns ---
    private static readonly Regex AgyPlanFooterRegexField = new(@"(?:\bplan\s+mode\b|⏸\s*plan|\[plan\]|\bmode:\s*plan\b)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex AgyAcceptEditsFooterRegexField = new(@"(?:\baccept[- ]edits\b|\bmode:\s*accept-edits\b)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex AgyAutoFooterRegexField = new(@"(?:\bauto\s+mode\b|⏵⏵\s*auto|\[auto\]|\bmode:\s*auto\b)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex AgyBypassFooterRegexField = new(@"(?:\bbypass\b|\byolo\b)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex AgyDefaultFooterRegexField = new(@"(?:\bmode:\s*(?:default|ask)\b|\[ask\])", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex AgyModelEffortRegexField = new(
        @"(?<model>(?:Gemini\s+[A-Za-z0-9]+(?:\.[0-9]+)?(?:\s+(?:Pro|Flash|Ultra|Lite|Thinking))?|gemini-[\w.-]+|Claude\s+(?:Opus|Sonnet|Haiku)\s+\d+(?:\.\d+)?))(?:\s*\((?<effort>minimal|low|medium|high|xhigh|max)\))?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // --- Shared model/effort patterns ---
    private static readonly Regex KeyValueModelRegexField = new(@"\bmodel\s*:\s*(?<val>[^\s·•|]+(?:\s+\d+(?:\.\d+)?)?)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex KeyValueEffortRegexField = new(@"\b(?:reasoning\s+effort|effort(?:\s+level)?|thinking(?:\s+level)?)\s*:\s*(?<val>minimal|low|medium|high|xhigh|max|auto)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex EffortWordRegexField = new(@"(?:\b(?<val>minimal|low|medium|high|xhigh|max)\s+effort\b|\beffort(?:\s+level)?\s+(?:set\s+to|is|=)\s+(?<val>minimal|low|medium|high|xhigh|max|auto)\b)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex SeparatedEffortRegexField = new(@"(?:[·•/]\s*(?<val>minimal|low|medium|high|xhigh|max)\b|\((?<val>minimal|low|medium|high|xhigh|max)\))", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ModelSetConfirmRegexField = new(@"(?:Set\s+model\s+to|Model\s+(?:set|changed|switched)\s+to)\s+(?<val>[^\s·•,]+(?:\s+\d+(?:\.\d+)?)?)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex EffortSetConfirmRegexField = new(@"(?:Set\s+effort(?:\s+level)?\s+to|Effort(?:\s+level)?\s+(?:set|changed)\s+to)\s+(?<val>minimal|low|medium|high|xhigh|max|auto)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static Regex ClaudePlanFooterRegex() => ClaudePlanFooterRegexField;
    private static Regex ClaudeAcceptEditsFooterRegex() => ClaudeAcceptEditsFooterRegexField;
    private static Regex ClaudeAutoFooterRegex() => ClaudeAutoFooterRegexField;
    private static Regex ClaudeBypassFooterRegex() => ClaudeBypassFooterRegexField;
    private static Regex ClaudeDontAskFooterRegex() => ClaudeDontAskFooterRegexField;
    private static Regex ClaudeIdInTextRegex() => ClaudeIdInTextRegexField;
    private static Regex ClaudeNameInTextRegex() => ClaudeNameInTextRegexField;
    private static Regex CodexPlanFooterRegex() => CodexPlanFooterRegexField;
    private static Regex CodexBypassFooterRegex() => CodexBypassFooterRegexField;
    private static Regex CodexAutoFooterRegex() => CodexAutoFooterRegexField;
    private static Regex CodexReadOnlyFooterRegex() => CodexReadOnlyFooterRegexField;
    private static Regex CodexDefaultFooterRegex() => CodexDefaultFooterRegexField;
    private static Regex CodexModelEffortRegex() => CodexModelEffortRegexField;
    private static Regex AgyPlanFooterRegex() => AgyPlanFooterRegexField;
    private static Regex AgyAcceptEditsFooterRegex() => AgyAcceptEditsFooterRegexField;
    private static Regex AgyAutoFooterRegex() => AgyAutoFooterRegexField;
    private static Regex AgyBypassFooterRegex() => AgyBypassFooterRegexField;
    private static Regex AgyDefaultFooterRegex() => AgyDefaultFooterRegexField;
    private static Regex AgyModelEffortRegex() => AgyModelEffortRegexField;
    private static Regex KeyValueModelRegex() => KeyValueModelRegexField;
    private static Regex KeyValueEffortRegex() => KeyValueEffortRegexField;
    private static Regex EffortWordRegex() => EffortWordRegexField;
    private static Regex SeparatedEffortRegex() => SeparatedEffortRegexField;
    private static Regex ModelSetConfirmRegex() => ModelSetConfirmRegexField;
    private static Regex EffortSetConfirmRegex() => EffortSetConfirmRegexField;
}
