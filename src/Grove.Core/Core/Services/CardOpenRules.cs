using Grove.Core.Core.Domain;
using Grove.Core.ViewModels.Features.Workspace;

namespace Grove.Core.Core.Services;

/// <summary>
/// What `grove card open` means, shared by every screen that can host cards (desktop app, TUI) so they read the
/// request the same way.
/// </summary>
public static class CardOpenRules
{
    /// <summary>The agent value that asks for a plain shell card instead of an agent.</summary>
    public const string ShellAgent = "shell";

    public static bool IsShell(string? agent) =>
        string.Equals(agent?.Trim(), ShellAgent, StringComparison.OrdinalIgnoreCase);

    /// <summary>left / right / up (top) / down (bottom); anything else is <see cref="TileDropZone.Center"/> (= invalid).</summary>
    public static TileDropZone ParseDirection(string? direction) => (direction ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "left" => TileDropZone.Left,
        "right" => TileDropZone.Right,
        "up" or "top" => TileDropZone.Top,
        "down" or "bottom" => TileDropZone.Bottom,
        _ => TileDropZone.Center
    };

    /// <summary>
    /// The line that starts the agent: its plain command, or with a hand-over file a first prompt pointing at it.
    /// Null for an agent that cannot be started this way (only claude and codex can).
    /// </summary>
    public static string? BuildLaunchCommand(AgentType agent, string? handoffFile)
    {
        if (!string.IsNullOrWhiteSpace(handoffFile))
        {
            return Plugins.AgentStart.AgentStartContext.BuildLaunchCommand(agent, handoffFile);
        }

        return agent switch
        {
            AgentType.Claude => "claude",
            AgentType.Codex => "codex",
            _ => null
        };
    }

    public static string UnsupportedAgentMessage(AgentType agent) =>
        $"{AgentTypeMetadata.ToBadgeText(agent)} 에이전트는 카드에서 시작할 수 없습니다 (claude, codex만 지원).";

    /// <summary>
    /// The card next to <paramref name="origin"/> in the given direction, judged by the rectangles the cards occupy
    /// (for screens that lay cards out in cells rather than in a tree): the nearest card past that edge whose
    /// span overlaps the origin's the most. Null when nothing lies that way.
    /// </summary>
    public static T? FindNeighbor<T>(IReadOnlyList<(T Item, int X, int Y, int Width, int Height)> rects, T origin, TileDropZone zone)
        where T : class
    {
        if (zone == TileDropZone.Center)
        {
            return null;
        }

        var cur = rects.FirstOrDefault(r => ReferenceEquals(r.Item, origin));
        if (cur.Item is null)
        {
            return null;
        }

        T? best = null;
        var bestGap = int.MaxValue;
        var bestOverlap = 0;
        foreach (var r in rects)
        {
            if (ReferenceEquals(r.Item, origin))
            {
                continue;
            }

            int gap, overlap;
            switch (zone)
            {
                case TileDropZone.Right:
                    gap = r.X - (cur.X + cur.Width);
                    overlap = Overlap(cur.Y, cur.Height, r.Y, r.Height);
                    break;
                case TileDropZone.Left:
                    gap = cur.X - (r.X + r.Width);
                    overlap = Overlap(cur.Y, cur.Height, r.Y, r.Height);
                    break;
                case TileDropZone.Bottom:
                    gap = r.Y - (cur.Y + cur.Height);
                    overlap = Overlap(cur.X, cur.Width, r.X, r.Width);
                    break;
                default:
                    gap = cur.Y - (r.Y + r.Height);
                    overlap = Overlap(cur.X, cur.Width, r.X, r.Width);
                    break;
            }

            // Cards touch or are a divider apart; a negative gap means it lies on the other side.
            if (gap < 0 || overlap <= 0)
            {
                continue;
            }

            if (gap < bestGap || (gap == bestGap && overlap > bestOverlap))
            {
                best = r.Item;
                bestGap = gap;
                bestOverlap = overlap;
            }
        }

        return best;
    }

    private static int Overlap(int start1, int len1, int start2, int len2) =>
        Math.Min(start1 + len1, start2 + len2) - Math.Max(start1, start2);
}
