using System.Text.Json;
using Pylon.Core.Delegations;
using Pylon.Core.Domain;
using Pylon.Core.Services;

namespace Pylon.Cli;

/// <summary>
/// Implements <c>pylon delegation ...</c> so assistant bots and scripts can publish delegation status,
/// progress, and structured reports to the Team Office UI.
/// </summary>
public static class DelegationCliHandler
{
    public static async Task<int> ExecuteAsync(
        string[] subArgs,
        TextReader? stdin = null,
        TextWriter? stdout = null,
        TextWriter? stderr = null,
        Func<CancellationToken, Task>? notifyAppAsync = null)
    {
        stdin ??= Console.In;
        stdout ??= Console.Out;
        stderr ??= Console.Error;
        notifyAppAsync ??= NotifyDesktopAppAsync;

        var rest = subArgs.ToList();
        var storePath = TakeOption(rest, "--path");
        var store = new DelegationStore(storePath);

        if (rest.Count == 0 || rest[0].Trim().ToLowerInvariant() is "-h" or "--help" or "help")
        {
            PrintUsage(stdout);
            return 0;
        }

        var sub = rest[0].Trim().ToLowerInvariant();
        rest.RemoveAt(0);

        switch (sub)
        {
            case "list":
            {
                var json = TakeFlag(rest, "--json");
                var board = store.Load();
                if (json)
                {
                    stdout.WriteLine(JsonSerializer.Serialize(board, DelegationJson.SerializerOptions));
                    return 0;
                }

                if (board.Delegations.Count == 0)
                {
                    stdout.WriteLine("No active delegations.");
                    return 0;
                }

                foreach (var d in board.Delegations)
                {
                    var statusText = DelegationStatusJsonConverter.ToWireValue(d.Status);
                    stdout.WriteLine($"{d.DelegationId}\t{statusText}\t{d.Progress}%\t{d.AgentType}\t{d.Repo}\t{d.SessionId}\t{d.Title}");
                }

                return 0;
            }

            case "upsert":
            {
                if (rest.Count < 1)
                {
                    stderr.WriteLine("Usage: pylon delegation upsert (<json-file> | -) [--path <file>]");
                    return 1;
                }

                var source = rest[0];
                string raw;
                if (source == "-")
                {
                    raw = await stdin.ReadToEndAsync().ConfigureAwait(false);
                }
                else
                {
                    if (!File.Exists(source))
                    {
                        stderr.WriteLine($"JSON file not found: {source}");
                        return 1;
                    }

                    raw = await File.ReadAllTextAsync(source).ConfigureAwait(false);
                }

                if (string.IsNullOrWhiteSpace(raw))
                {
                    stderr.WriteLine("Empty JSON payload.");
                    return 1;
                }

                try
                {
                    using var doc = JsonDocument.Parse(raw);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                        doc.RootElement.TryGetProperty("delegations", out _))
                    {
                        var board = JsonSerializer.Deserialize<DelegationBoardState>(raw, DelegationJson.SerializerOptions);
                        if (board is null)
                        {
                            stderr.WriteLine("Invalid delegation board JSON.");
                            return 1;
                        }

                        var saved = store.Save(board);
                        await notifyAppAsync(CancellationToken.None).ConfigureAwait(false);
                        stdout.WriteLine($"Saved {saved.Delegations.Count} delegation(s) to {store.FilePath}");
                        return 0;
                    }

                    var item = JsonSerializer.Deserialize<DelegationItem>(raw, DelegationJson.SerializerOptions);
                    if (item is null || string.IsNullOrWhiteSpace(item.DelegationId))
                    {
                        stderr.WriteLine("Invalid delegation item JSON (delegationId is required).");
                        return 1;
                    }

                    store.Upsert(item);
                    await notifyAppAsync(CancellationToken.None).ConfigureAwait(false);
                    stdout.WriteLine($"Upserted delegation '{item.DelegationId}' ({DelegationStatusJsonConverter.ToWireValue(item.Status)}).");
                    return 0;
                }
                catch (JsonException ex)
                {
                    stderr.WriteLine($"Invalid JSON: {ex.Message}");
                    return 1;
                }
            }

            case "start":
            {
                var id = TakeOption(rest, "--id") ?? $"del_{DateTimeOffset.Now:yyyyMMdd_HHmmss}";
                var title = TakeOption(rest, "--title");
                var repo = TakeOption(rest, "--repo") ?? string.Empty;
                var agent = TakeOption(rest, "--agent") ?? "claude";
                var sessionId = TakeOption(rest, "--session") ?? string.Empty;
                var bubble = TakeOption(rest, "--bubble") ?? "작업 시작 중...";
                var dir = TakeOption(rest, "--dir");
                var progressRaw = TakeOption(rest, "--progress");
                var progress = int.TryParse(progressRaw, out var p) ? Math.Clamp(p, 0, 100) : 5;

                if (string.IsNullOrWhiteSpace(title))
                {
                    stderr.WriteLine("Usage: pylon delegation start --title <title> [--id <id>] [--repo <repo>] [--agent <agent>] [--session <sessionId>] [--bubble <text>] [--progress N] [--dir <path>]");
                    return 1;
                }

                var item = new DelegationItem(
                    DelegationId: id,
                    Title: title,
                    Repo: repo,
                    AgentType: agent,
                    SessionId: sessionId,
                    Status: DelegationStatus.Running,
                    Progress: progress,
                    SpeechBubble: bubble,
                    ReportSummary: bubble,
                    WorkingDirectory: dir);
                store.Upsert(item);
                await notifyAppAsync(CancellationToken.None).ConfigureAwait(false);
                stdout.WriteLine(id);
                return 0;
            }

            case "progress":
            {
                if (rest.Count < 2 || !int.TryParse(rest[1], out var pct))
                {
                    stderr.WriteLine("Usage: pylon delegation progress <delegationId> <0-100> [--bubble <text>]");
                    return 1;
                }

                var id = rest[0].Trim();
                var bubble = TakeOption(rest, "--bubble");
                var found = false;
                store.Mutate(board =>
                {
                    var list = board.Delegations.ToList();
                    var idx = list.FindIndex(d => string.Equals(d.DelegationId, id, StringComparison.OrdinalIgnoreCase));
                    if (idx < 0)
                    {
                        return board;
                    }

                    found = true;
                    var cur = list[idx];
                    list[idx] = cur with
                    {
                        Status = DelegationStatus.Running,
                        Progress = Math.Clamp(pct, 0, 100),
                        SpeechBubble = string.IsNullOrWhiteSpace(bubble) ? cur.SpeechBubble : bubble.Trim(),
                        UpdatedAt = DateTimeOffset.UtcNow
                    };
                    return board with { UpdatedAt = DateTimeOffset.UtcNow, Delegations = list };
                });

                if (!found)
                {
                    stderr.WriteLine($"Delegation not found: '{id}'");
                    return 1;
                }

                await notifyAppAsync(CancellationToken.None).ConfigureAwait(false);
                stdout.WriteLine($"Updated '{id}' -> {Math.Clamp(pct, 0, 100)}%.");
                return 0;
            }

            case "report":
            {
                if (rest.Count < 1)
                {
                    stderr.WriteLine("Usage: pylon delegation report <delegationId> --summary <headline> [--bubble <text>] [--context <text>] [--ci-passed true|false] [--recommend-label <label>] [--recommend-prompt <prompt>] [--finding \"title|detail|severity|impactTag\"]... [--next <agent>]...");
                    return 1;
                }

                var id = rest[0].Trim();
                rest.RemoveAt(0);
                var summary = TakeOption(rest, "--summary");
                var bubble = TakeOption(rest, "--bubble");
                var context = TakeOption(rest, "--context");
                var ciRaw = TakeOption(rest, "--ci-passed");
                var recLabel = TakeOption(rest, "--recommend-label");
                var recPrompt = TakeOption(rest, "--recommend-prompt");
                var findingSpecs = TakeOptions(rest, "--finding");
                var nextTargets = TakeOptions(rest, "--next");

                if (string.IsNullOrWhiteSpace(summary))
                {
                    stderr.WriteLine("Missing --summary <headline>.");
                    return 1;
                }

                bool? ciPassed = null;
                if (bool.TryParse(ciRaw, out var ciVal))
                {
                    ciPassed = ciVal;
                }

                var findings = new List<DelegationFinding>();
                for (var i = 0; i < findingSpecs.Count; i++)
                {
                    var parts = findingSpecs[i].Split('|');
                    findings.Add(new DelegationFinding(
                        Id: (i + 1).ToString("00"),
                        Title: parts.ElementAtOrDefault(0)?.Trim() ?? string.Empty,
                        Detail: parts.ElementAtOrDefault(1)?.Trim() ?? string.Empty,
                        Severity: string.IsNullOrWhiteSpace(parts.ElementAtOrDefault(2)) ? "medium" : parts[2].Trim().ToLowerInvariant(),
                        ImpactTag: parts.ElementAtOrDefault(3)?.Trim() ?? string.Empty));
                }

                var found = false;
                var now = DateTimeOffset.UtcNow;
                store.Mutate(board =>
                {
                    var list = board.Delegations.ToList();
                    var idx = list.FindIndex(d => string.Equals(d.DelegationId, id, StringComparison.OrdinalIgnoreCase));
                    if (idx < 0)
                    {
                        return board;
                    }

                    found = true;
                    var cur = list[idx];
                    var rec = !string.IsNullOrWhiteSpace(recLabel) || !string.IsNullOrWhiteSpace(recPrompt)
                        ? new DelegationRecommendedAction(
                            DelegationActionType.ReuseSession,
                            string.IsNullOrWhiteSpace(recLabel) ? $"같은 {DelegationAgentNames.ToDisplayName(cur.AgentType)} 세션에 이어 지시" : recLabel.Trim(),
                            recPrompt?.Trim())
                        : cur.RecommendedAction;

                    list[idx] = cur with
                    {
                        Status = DelegationStatus.WaitingDecision,
                        Progress = 100,
                        CiPassed = ciPassed ?? cur.CiPassed,
                        SpeechBubble = string.IsNullOrWhiteSpace(bubble) ? summary.Trim() : bubble.Trim(),
                        ReportSummary = summary.Trim(),
                        ReportContext = string.IsNullOrWhiteSpace(context) ? cur.ReportContext : context.Trim(),
                        Findings = findings.Count > 0 ? findings : cur.SafeFindings,
                        RecommendedAction = rec,
                        NextTargets = nextTargets.Count > 0 ? nextTargets : cur.SafeNextTargets,
                        ReportedAt = now,
                        UpdatedAt = now
                    };
                    return board with { UpdatedAt = now, Delegations = list };
                });

                if (!found)
                {
                    stderr.WriteLine($"Delegation not found: '{id}'");
                    return 1;
                }

                await notifyAppAsync(CancellationToken.None).ConfigureAwait(false);
                stdout.WriteLine($"Reported '{id}' as waiting_decision.");
                return 0;
            }

            case "done":
            {
                if (rest.Count < 1)
                {
                    stderr.WriteLine("Usage: pylon delegation done <delegationId> [--label <completionLabel>]");
                    return 1;
                }

                var id = rest[0].Trim();
                rest.RemoveAt(0);
                var label = TakeOption(rest, "--label");
                var found = false;
                var now = DateTimeOffset.UtcNow;
                store.Mutate(board =>
                {
                    var list = board.Delegations.ToList();
                    var idx = list.FindIndex(d => string.Equals(d.DelegationId, id, StringComparison.OrdinalIgnoreCase));
                    if (idx < 0)
                    {
                        return board;
                    }

                    found = true;
                    var cur = list[idx];
                    var completionLabel = string.IsNullOrWhiteSpace(label) ? $"{cur.Title} 완료" : label.Trim();
                    list[idx] = cur with
                    {
                        Status = DelegationStatus.Done,
                        Progress = 100,
                        CompletionLabel = completionLabel,
                        SpeechBubble = completionLabel,
                        UpdatedAt = now
                    };
                    return board with { UpdatedAt = now, Delegations = list };
                });

                if (!found)
                {
                    stderr.WriteLine($"Delegation not found: '{id}'");
                    return 1;
                }

                await notifyAppAsync(CancellationToken.None).ConfigureAwait(false);
                stdout.WriteLine($"Completed '{id}'.");
                return 0;
            }

            case "remove":
            {
                if (rest.Count < 1)
                {
                    stderr.WriteLine("Usage: pylon delegation remove <delegationId>");
                    return 1;
                }

                var id = rest[0].Trim();
                store.Remove(id);
                await notifyAppAsync(CancellationToken.None).ConfigureAwait(false);
                stdout.WriteLine($"Removed '{id}'.");
                return 0;
            }

            case "seed-demo":
            {
                var sample = DelegationSampleSeed.CreateSampleBoard();
                store.Save(sample);
                await notifyAppAsync(CancellationToken.None).ConfigureAwait(false);
                stdout.WriteLine($"Seeded {sample.Delegations.Count} demo delegation(s) into {store.FilePath}");
                return 0;
            }

            default:
                stderr.WriteLine($"Unknown delegation subcommand: '{sub}'");
                PrintUsage(stderr);
                return 1;
        }
    }

    private static async Task NotifyDesktopAppAsync(CancellationToken ct)
    {
        try
        {
            await AgentReviewNotifier.SendRequestToAppAsync(
                new AgentHookEventRequest(AgentReviewRules.RefreshDelegationsEvent),
                ct).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort notification when desktop app is not running.
        }
    }

    private static void PrintUsage(TextWriter output)
    {
        output.WriteLine("Manage assistant bot delegations shown in Pylon Team Office");
        output.WriteLine();
        output.WriteLine("Usage: pylon delegation <COMMAND> [--path <file>]");
        output.WriteLine();
        output.WriteLine("Commands:");
        output.WriteLine("  list [--json]                                         List current delegations");
        output.WriteLine("  upsert (<json-file> | -)                              Upsert a delegation item or full board from JSON");
        output.WriteLine("  start --title <T> [--id <ID>] [--repo <R>] [--agent <A>] [--session <S>] [--bubble <B>] [--progress N] [--dir <D>]");
        output.WriteLine("  progress <id> <0-100> [--bubble <text>]               Update running progress");
        output.WriteLine("  report <id> --summary <S> [--bubble <B>] [--context <C>] [--ci-passed true|false] [--recommend-label <L>] [--recommend-prompt <P>] [--finding \"title|detail|severity|impactTag\"]... [--next <agent>]...");
        output.WriteLine("  done <id> [--label <text>]                            Mark a delegation as done");
        output.WriteLine("  remove <id>                                           Remove a delegation");
        output.WriteLine("  seed-demo                                             Write sample delegations for testing");
    }

    private static bool TakeFlag(List<string> list, string flag)
    {
        var i = list.FindIndex(a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase));
        if (i < 0) return false;
        list.RemoveAt(i);
        return true;
    }

    private static string? TakeOption(List<string> list, string option)
    {
        var i = list.FindIndex(a => string.Equals(a, option, StringComparison.OrdinalIgnoreCase));
        if (i < 0 || i + 1 >= list.Count) return null;
        var value = list[i + 1];
        list.RemoveRange(i, 2);
        return value;
    }

    private static List<string> TakeOptions(List<string> list, string option)
    {
        var values = new List<string>();
        while (true)
        {
            var value = TakeOption(list, option);
            if (value is null) return values;
            values.Add(value);
        }
    }
}
