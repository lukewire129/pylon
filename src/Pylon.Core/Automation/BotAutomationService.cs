using System.Globalization;
using System.Text;
using System.Text.Json;
using Pylon.Core.Domain;
using Pylon.Core.Scratch;
using Pylon.Core.Services;

namespace Pylon.Core.Automation;

/// <summary>What Pylon remembers about one automation. Kept in ~/.pylon/automations.json, outside the bot folder.</summary>
public sealed record AutomationRecord(
    string? ApprovedHash = null,
    string? DeclinedHash = null,
    DateTimeOffset? EnabledAt = null,
    DateTimeOffset? LastRunAt = null,
    string? LastResult = null,
    string? LastRunFile = null);

/// <summary>
/// The approvals and last runs of every automation. The file lives outside the bot folders on purpose: an agent
/// running with "edit" permission can write inside its bot folder, and it must not be able to approve itself.
/// </summary>
public sealed class AutomationStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly object _sync = new();
    private Dictionary<string, AutomationRecord>? _records;

    public string FilePath { get; }

    public AutomationStore(string? filePath = null)
    {
        FilePath = filePath ?? Path.Combine(PylonPaths.UserRootDirectory, "automations.json");
    }

    public AutomationRecord Get(string key)
    {
        lock (_sync)
        {
            return Load().TryGetValue(key, out var record) ? record : new AutomationRecord();
        }
    }

    public AutomationRecord Update(string key, Func<AutomationRecord, AutomationRecord> change)
    {
        lock (_sync)
        {
            var records = Load();
            var next = change(records.TryGetValue(key, out var current) ? current : new AutomationRecord());
            records[key] = next;
            AtomicFileWriter.WriteAllText(FilePath, JsonSerializer.Serialize(records, Json));
            return next;
        }
    }

    private Dictionary<string, AutomationRecord> Load()
    {
        if (_records is not null)
        {
            return _records;
        }

        try
        {
            if (File.Exists(FilePath))
            {
                _records = JsonSerializer.Deserialize<Dictionary<string, AutomationRecord>>(File.ReadAllText(FilePath), Json);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // An unreadable file means "nothing approved": every automation asks again rather than running unasked.
        }

        return _records ??= new Dictionary<string, AutomationRecord>(StringComparer.Ordinal);
    }
}

/// <summary>One automation as the user sees it: the file plus what Pylon knows about it.</summary>
public sealed record AutomationInfo(
    AutomationDefinition Definition,
    bool IsApproved,
    DateTimeOffset? NextRunAt,
    DateTimeOffset? LastRunAt,
    string? LastResult,
    string? LastRunFile,
    bool IsRunning)
{
    public string StatusText => !Definition.IsValid ? $"쓸 수 없음: {Definition.Error}"
        : IsRunning ? "실행 중"
        : !IsApproved ? "꺼짐"
        : NextRunAt is { } next ? $"다음 실행 {next.ToLocalTime().ToString("M/d HH:mm", CultureInfo.InvariantCulture)}"
        : Definition.Schedule.Describe();
}

/// <summary>
/// Runs the automations of the bots (pinned scratch pads). An automation is a file the bot or the user wrote in the
/// bot's folder; it runs only after the user approved that exact file, and each run is one unattended agent run
/// in the bot's folder. Hosted by the desktop app: nothing runs while Pylon is closed, a missed time is made up once.
/// </summary>
public sealed class BotAutomationService
{
    private const int KeptRunFiles = 20;

    private readonly IWorkspaceStateService _state;
    private readonly AutomationStore _store;
    private readonly IAutomationRunner _runner;
    private readonly Func<DateTimeOffset> _now;
    private readonly SemaphoreSlim _oneAtATime = new(1, 1);
    private readonly HashSet<string> _running = new(StringComparer.Ordinal);
    private int _ticking;

    public BotAutomationService(
        IWorkspaceStateService state,
        AutomationStore? store = null,
        IAutomationRunner? runner = null,
        Func<DateTimeOffset>? now = null)
    {
        _state = state;
        _store = store ?? new AutomationStore();
        _runner = runner ?? new AutomationRunner();
        _now = now ?? (() => DateTimeOffset.Now);
    }

    /// <summary>
    /// Asks the user whether a new or changed automation may run (title, message). Set by the window; it is called
    /// from a worker thread. While it is null nothing gets approved, so nothing scheduled runs.
    /// </summary>
    public Func<string, string, bool>? ConfirmApproval { get; set; }

    /// <summary>Raised after an approval or a run changed what <see cref="List"/> returns.</summary>
    public event Action? Changed;

    /// <summary>
    /// Opens a workspace's terminal for an automation with a <c>workspace</c>. Set by the window; while it is null
    /// such an automation cannot start and its run says so.
    /// </summary>
    public IAutomationTerminal? Terminal { get; set; }

    /// <summary>The workspaces an automation may run in: registered folders that are not scratch pads.</summary>
    public IReadOnlyList<ProjectModel> Workspaces() => _state.GetAllProjects()
        .Where(p => p.IsRealPath
                    && !string.Equals(p.GroupId, DefaultProjectGroupIds.Scratch, StringComparison.OrdinalIgnoreCase))
        .OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
        .ToList();

    /// <summary>
    /// Saves what the user set in the automation editor. The user writing it in Pylon is the approval of that exact
    /// file, so with <paramref name="switchOn"/> it is on at once; without it, it stays off and is not asked about.
    /// </summary>
    public (AutomationDefinition? Definition, string? Error) Save(ProjectModel bot, AutomationDraft draft, string? previousName, bool switchOn)
    {
        var (definition, error) = AutomationFiles.Save(bot.RootPath, draft, previousName);
        if (definition is null)
        {
            return (null, error);
        }

        if (switchOn)
        {
            Approve(definition);
        }
        else
        {
            Disable(definition);
        }

        return (definition, null);
    }

    /// <summary>Deletes the automation's file. Its past run records stay in the bot's memory folder.</summary>
    public string? Delete(AutomationDefinition definition)
    {
        try
        {
            File.Delete(definition.FilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"파일을 지우지 못했습니다: {ex.Message}";
        }

        _store.Update(definition.Key, r => r with { ApprovedHash = null, DeclinedHash = null });
        Changed?.Invoke();
        return null;
    }

    /// <summary>A bot is a pinned scratch pad: a throwaway pad is deleted when closed, so it gets no schedule.</summary>
    public IReadOnlyList<ProjectModel> Bots() => _state.GetAllProjects()
        .Where(p => string.Equals(p.GroupId, DefaultProjectGroupIds.Scratch, StringComparison.OrdinalIgnoreCase)
                    && Directory.Exists(p.RootPath)
                    && ScratchFolder.IsPinned(p.RootPath))
        .ToList();

    public IReadOnlyList<AutomationInfo> List(string botFolder) =>
        AutomationFiles.Scan(botFolder).Select(Describe).ToList();

    private AutomationInfo Describe(AutomationDefinition definition)
    {
        var record = _store.Get(definition.Key);
        var approved = definition.IsValid && record.ApprovedHash == definition.Hash;
        bool running;
        lock (_running)
        {
            running = _running.Contains(definition.Key);
        }

        return new AutomationInfo(
            definition,
            approved,
            approved ? NextRun(definition, record) : null,
            record.LastRunAt,
            record.LastResult,
            record.LastRunFile is { } file && File.Exists(file) ? file : null,
            running);
    }

    private static DateTimeOffset? NextRun(AutomationDefinition definition, AutomationRecord record)
    {
        // Counted from the later of "last ran" and "switched on": switching on must not run something at once
        // just because its time of day already passed today.
        var from = record.LastRunAt is { } last && record.EnabledAt is { } on ? (last > on ? last : on)
            : record.LastRunAt ?? record.EnabledAt;
        return from is null ? null : definition.Schedule.NextAfter(from.Value);
    }

    /// <summary>Switches the automation on as it is written now. A later edit of the file needs a new approval.</summary>
    public void Approve(AutomationDefinition definition)
    {
        if (!definition.IsValid)
        {
            return;
        }

        var now = _now();
        _store.Update(definition.Key, r => r with { ApprovedHash = definition.Hash, DeclinedHash = null, EnabledAt = now });
        Changed?.Invoke();
    }

    /// <summary>Switches it off, and remembers the user said no to this version so it is not asked again.</summary>
    public void Disable(AutomationDefinition definition)
    {
        _store.Update(definition.Key, r => r with { ApprovedHash = null, DeclinedHash = definition.Hash });
        Changed?.Invoke();
    }

    /// <summary>
    /// One pass: asks about new or changed automations, then runs what is due, one at a time.
    /// Meant to be called on a timer; a pass that is still running makes the next call return at once.
    /// </summary>
    public async Task TickAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.CompareExchange(ref _ticking, 1, 0) != 0)
        {
            return;
        }

        try
        {
            foreach (var bot in Bots())
            {
                foreach (var definition in AutomationFiles.Scan(bot.RootPath).Where(d => d.IsValid))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var record = _store.Get(definition.Key);
                    if (record.ApprovedHash != definition.Hash)
                    {
                        if (record.DeclinedHash == definition.Hash || ConfirmApproval is not { } confirm)
                        {
                            continue;
                        }

                        if (confirm("자동화 켜기", ApprovalMessage(bot, definition, changed: record.ApprovedHash is not null)))
                        {
                            Approve(definition);
                        }
                        else
                        {
                            Disable(definition);
                        }

                        continue; // just switched on: its first run is at its next time, not now
                    }

                    if (NextRun(definition, record) is { } due && due <= _now())
                    {
                        await RunAsync(bot, definition, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
        finally
        {
            Interlocked.Exchange(ref _ticking, 0);
        }
    }

    /// <summary>
    /// Asks the user about this automation right now (the "켜기" menu item) and switches it on or leaves it off.
    /// False when there is nobody to ask or the answer was no.
    /// </summary>
    public bool RequestApproval(ProjectModel bot, AutomationDefinition definition)
    {
        if (!definition.IsValid || ConfirmApproval is not { } confirm)
        {
            return false;
        }

        var record = _store.Get(definition.Key);
        if (!confirm("자동화 켜기", ApprovalMessage(bot, definition, changed: record.ApprovedHash is not null && record.ApprovedHash != definition.Hash)))
        {
            return false;
        }

        Approve(definition);
        return true;
    }

    private static string ApprovalMessage(ProjectModel bot, AutomationDefinition definition, bool changed)
    {
        var prompt = definition.Prompt.Length > 600 ? definition.Prompt[..600] + "…" : definition.Prompt;
        return $"""
            봇 '{bot.Name}'의 자동화 '{definition.Name}'{(changed ? "이(가) 바뀌었습니다. 다시 켤까요?" : "을(를) 켤까요?")}

            언제: {definition.Schedule.Describe()}
            어디서: {definition.PlaceText}
            권한: {definition.PermissionText}

            할 일:
            {prompt}

            {(definition.RunsInWorkspace
                ? "켜면 정해진 때에 그 작업공간의 터미널을 열고 이 봇의 에이전트를 시작합니다. Pylon이 켜져 있을 때만 실행됩니다."
                : "켜면 정해진 때에 이 봇을 혼자 실행합니다. Pylon이 켜져 있을 때만 실행됩니다.")}
            """;
    }

    /// <summary>
    /// Runs it now, whether or not it is switched on: the user asking for this run is the consent for this run.
    /// Null when the bot has no usable automation of that name.
    /// </summary>
    public async Task<AutomationRunResult?> RunNowAsync(ProjectModel bot, string name, CancellationToken cancellationToken = default)
    {
        var definition = AutomationFiles.Scan(bot.RootPath)
            .FirstOrDefault(d => d.IsValid && string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase));
        return definition is null ? null : await RunAsync(bot, definition, cancellationToken).ConfigureAwait(false);
    }

    private Task<AutomationRunResult> RunAsync(ProjectModel bot, AutomationDefinition definition, CancellationToken cancellationToken) =>
        definition.RunsInWorkspace
            ? RunInWorkspaceAsync(bot, definition, cancellationToken)
            : RunUnattendedAsync(bot, definition, cancellationToken);

    /// <summary>
    /// Opens the workspace's terminal and starts the bot's agent there with the automation's text, then is done:
    /// what the agent does next is in that terminal, like an agent the user started by hand.
    /// </summary>
    private async Task<AutomationRunResult> RunInWorkspaceAsync(ProjectModel bot, AutomationDefinition definition, CancellationToken cancellationToken)
    {
        var startedAt = _now();
        var agent = ScratchFolder.ReadInfo(bot.RootPath)?.Agent ?? "claude";
        string? error;
        try
        {
            error = await StartInWorkspaceAsync(bot, definition, agent, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            error = ex.Message;
        }

        var result = error is null
            ? new AutomationRunResult(true, 0, false,
                $"작업공간 터미널에서 {agent}을(를) 시작했습니다. 진행과 결과는 그 터미널에서 확인하세요.", TimeSpan.Zero, null, InTerminal: true)
            : new AutomationRunResult(false, -1, false, string.Empty, TimeSpan.Zero, error);

        var runFile = TryWriteRunFile(definition, startedAt, result);
        _store.Update(definition.Key, r => r with { LastRunAt = startedAt, LastResult = result.ResultText, LastRunFile = runFile });
        if (!result.Started)
        {
            // The bot's dot shows that its automation could not start; a started one shows on the workspace's terminal.
            Report(bot, "failed", agent, "automation:" + definition.Name);
        }

        Changed?.Invoke();
        return result;
    }

    /// <summary>Null when the agent was started in the workspace's terminal; otherwise why not.</summary>
    private async Task<string?> StartInWorkspaceAsync(ProjectModel bot, AutomationDefinition definition, string agent, CancellationToken cancellationToken)
    {
        // Only a registered workspace: the user chose it in the editor, and Pylon needs its record to open its terminal.
        if (Workspaces().FirstOrDefault(p => WorkspacePath.IsSame(p.RootPath, definition.Workspace)) is not { } workspace)
        {
            return $"등록된 작업공간이 아닙니다: {definition.Workspace}. 먼저 그 폴더를 작업공간으로 추가해 주세요.";
        }

        if (!Directory.Exists(workspace.RootPath))
        {
            return $"작업공간 폴더가 없습니다: {workspace.RootPath}";
        }

        if (Terminal is not { } terminal)
        {
            return "터미널을 열 수 없는 상태입니다.";
        }

        var promptFile = PromptFilePath(definition);
        if (AutomationTerminalLaunch.BuildLaunchCommand(agent, definition.Permission, promptFile) is not { } launch)
        {
            return $"작업공간 터미널에서는 Claude나 Codex 봇만 시작할 수 있습니다. (이 봇의 에이전트: {agent})";
        }

        Directory.CreateDirectory(Path.GetDirectoryName(promptFile)!);
        await File.WriteAllTextAsync(promptFile, AutomationTerminalLaunch.BuildPrompt(definition, bot.Name),
            new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
        return await terminal.StartAsync(workspace, launch, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The prompt file the workspace's agent is pointed at. Kept beside Pylon's records, outside every repository.</summary>
    private string PromptFilePath(AutomationDefinition definition)
    {
        var bot = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(WorkspacePath.Normalize(definition.BotFolder).ToLowerInvariant())))[..12].ToLowerInvariant();
        return Path.Combine(Path.GetDirectoryName(Path.GetFullPath(_store.FilePath))!, "automation-prompts", $"{bot}-{definition.Name}.md");
    }

    private async Task<AutomationRunResult> RunUnattendedAsync(ProjectModel bot, AutomationDefinition definition, CancellationToken cancellationToken)
    {
        await _oneAtATime.WaitAsync(cancellationToken).ConfigureAwait(false);
        var agent = ScratchFolder.ReadInfo(bot.RootPath)?.Agent ?? "claude";
        // Reported like a terminal of its own, so the bot's dot shows it working and then "not looked at yet",
        // and a chat the user has open in the same bot keeps its own status.
        var terminalKey = "automation:" + definition.Name;
        try
        {
            lock (_running)
            {
                _running.Add(definition.Key);
            }

            Report(bot, "running", agent, terminalKey);
            Changed?.Invoke();

            var startedAt = _now();
            AutomationRunResult result;
            try
            {
                result = await _runner.RunAsync(definition, agent, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                result = new AutomationRunResult(false, -1, false, string.Empty, TimeSpan.Zero, ex.Message);
            }

            var runFile = TryWriteRunFile(definition, startedAt, result);
            _store.Update(definition.Key, r => r with { LastRunAt = startedAt, LastResult = result.ResultText, LastRunFile = runFile });
            Report(bot, result.Succeeded ? "completed" : "failed", agent, terminalKey);
            return result;
        }
        finally
        {
            lock (_running)
            {
                _running.Remove(definition.Key);
            }

            _oneAtATime.Release();
            Changed?.Invoke();
        }
    }

    private void Report(ProjectModel bot, string evt, string agent, string terminalKey)
    {
        try
        {
            _state.ApplyAgentHookToProject(bot.Id, AgentHookFacts.From(evt, agent, null, null, null, _now(), terminalKey));
        }
        catch
        {
            // The dot is a courtesy; a state error must not lose the run or its record.
        }
    }

    /// <summary>The folder with the records of an automation's runs (inside the bot's memory: it is what happened, not what the bot is).</summary>
    public static string RunsFolder(AutomationDefinition definition) =>
        Path.Combine(definition.BotFolder, ScratchFolder.MemoryDirectoryName, AutomationFiles.FolderName, definition.Name);

    private static string? TryWriteRunFile(AutomationDefinition definition, DateTimeOffset startedAt, AutomationRunResult result)
    {
        try
        {
            var folder = RunsFolder(definition);
            Directory.CreateDirectory(folder);
            var local = startedAt.ToLocalTime();
            var file = Path.Combine(folder, local.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".md");
            var text = new StringBuilder()
                .AppendLine($"# {definition.Name} · {local.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}")
                .AppendLine()
                .AppendLine($"- 결과: {result.ResultText}")
                .AppendLine($"- 걸린 시간: {Math.Max(1, (int)Math.Round(result.Duration.TotalSeconds))}초")
                .AppendLine($"- 어디서: {definition.PlaceText}")
                .AppendLine($"- 권한: {definition.PermissionText}")
                .AppendLine()
                .AppendLine(result.Output.Length > 0 ? result.Output : "(출력 없음)")
                .ToString();
            File.WriteAllText(file, text, new UTF8Encoding(false));

            foreach (var old in Directory.EnumerateFiles(folder, "*.md").OrderDescending(StringComparer.Ordinal).Skip(KeptRunFiles))
            {
                try { File.Delete(old); } catch { /* next run tries again */ }
            }

            return file;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
