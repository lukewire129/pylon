namespace Pylon.Core.Plugins.InstructionHealth;

/// <summary>
/// The card window calls this. The page only sends a finding id. The shell, set at startup, asks and then starts the agent.
/// </summary>
public static class InstructionHealthNavigation
{
    public static Func<string?, Task<InstructionHealthStartResult>>? Start { get; set; }

    public static Action? Refresh { get; set; }

    public static void RequestRefresh() => Refresh?.Invoke();

    public static async Task<InstructionHealthStartResult> StartAsync(string? findingId)
    {
        if (!InstructionHealthRules.IsFindingId(findingId))
        {
            return new InstructionHealthStartResult(
                InstructionHealthStartKind.Refused,
                "어떤 항목인지 알 수 없습니다.");
        }

        var start = Start;
        if (start is null)
        {
            return new InstructionHealthStartResult(
                InstructionHealthStartKind.Refused,
                "에이전트 시작은 Pylon 앱에서만 동작합니다.");
        }

        return await start(findingId).ConfigureAwait(false);
    }
}
