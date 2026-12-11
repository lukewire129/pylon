using System.Text.Json.Nodes;

namespace Grove.Core.Core.Chat;

public sealed record UsageTurn(
    DateTimeOffset? At,
    long DurationMs,
    double CostUsd,
    long InputTokens,
    long OutputTokens,
    long CacheReadTokens,
    long CacheCreationTokens);

public sealed record UsageModel(
    string Model,
    double CostUsd,
    long InputTokens,
    long OutputTokens,
    long CacheReadTokens,
    long CacheCreationTokens);

public sealed record ClaudeUsageSnapshot(
    double TotalCostUsd,
    int Turns,
    long TotalDurationMs,
    long InputTokens,
    long OutputTokens,
    long CacheReadTokens,
    long CacheCreationTokens,
    IReadOnlyList<UsageModel> Models,
    IReadOnlyList<UsageTurn> RecentTurns)
{
    public static ClaudeUsageSnapshot Empty { get; } = new(0, 0, 0, 0, 0, 0, 0, [], []);
}

/// <summary>
/// 대화(turnEnd 이벤트들)에서 사용 비용을 집계한다.
/// Claude가 주는 비용·토큰은 "프로세스가 시작된 뒤 누적값"이라, 턴별 값은 직전 값과의 차이로 구한다.
/// 프로세스가 바뀌면(종료·재시작) 누적이 0부터 다시 시작하므로 <see cref="ResetBaseline"/> 으로 기준을 비운다.
/// 비용은 API 정가 기준 추정치이며 구독 요금제의 실제 청구액이 아니다.
/// </summary>
public sealed class ClaudeUsageTracker
{
    private const int MaxRecentTurns = 50;

    private readonly Dictionary<string, Totals> _previous = new();
    private readonly Dictionary<string, Totals> _perModel = new();
    private readonly List<UsageTurn> _turns = new();
    private double _cost;
    private int _turnCount;
    private long _durationMs;
    private long _in, _out, _cacheRead, _cacheCreate;

    private readonly record struct Totals(double Cost, long In, long Out, long CacheRead, long CacheCreate);

    public void ResetBaseline() => _previous.Clear();

    public void Reset()
    {
        _previous.Clear();
        _perModel.Clear();
        _turns.Clear();
        _cost = 0;
        _turnCount = 0;
        _durationMs = 0;
        _in = _out = _cacheRead = _cacheCreate = 0;
    }

    /// <summary>이벤트를 먹인다. turnEnd 만 집계하고, exited/processEnd 는 기준을 비우며, 나머지는 무시한다.</summary>
    public void Add(JsonObject evt)
    {
        switch (evt["type"]?.GetValue<string>())
        {
            case "exited":
            case "processEnd":
                ResetBaseline();
                break;
            case "turnEnd":
                AddTurn(evt);
                break;
        }
    }

    private void AddTurn(JsonObject evt)
    {
        var cumulative = ReadCumulative(evt);
        double turnCost = 0;
        long dIn = 0, dOut = 0, dRead = 0, dCreate = 0;
        foreach (var (model, cur) in cumulative)
        {
            _previous.TryGetValue(model, out var prev);
            var d = new Totals(
                Delta(cur.Cost, prev.Cost),
                Delta(cur.In, prev.In),
                Delta(cur.Out, prev.Out),
                Delta(cur.CacheRead, prev.CacheRead),
                Delta(cur.CacheCreate, prev.CacheCreate));
            _previous[model] = cur;

            _perModel.TryGetValue(model, out var sum);
            _perModel[model] = new Totals(sum.Cost + d.Cost, sum.In + d.In, sum.Out + d.Out, sum.CacheRead + d.CacheRead, sum.CacheCreate + d.CacheCreate);
            turnCost += d.Cost;
            dIn += d.In;
            dOut += d.Out;
            dRead += d.CacheRead;
            dCreate += d.CacheCreate;
        }

        // 백그라운드 작업이 끝난 뒤 오는 빈 result(num_turns 0)는 턴으로 세지 않는다.
        var realTurn = (evt["numTurns"] is null ? 1 : ReadLong(evt["numTurns"])) != 0 || turnCost > 0;
        if (!realTurn)
        {
            return;
        }

        var duration = ReadLong(evt["durationMs"]);
        _cost += turnCost;
        _in += dIn;
        _out += dOut;
        _cacheRead += dRead;
        _cacheCreate += dCreate;
        _durationMs += duration;
        _turnCount++;

        DateTimeOffset? at = DateTimeOffset.TryParse(evt["at"]?.GetValue<string>(), out var parsed) ? parsed : null;
        _turns.Add(new UsageTurn(at, duration, turnCost, dIn, dOut, dRead, dCreate));
        if (_turns.Count > MaxRecentTurns * 4)
        {
            _turns.RemoveRange(0, _turns.Count - MaxRecentTurns * 2);
        }
    }

    public ClaudeUsageSnapshot Snapshot() => new(
        _cost,
        _turnCount,
        _durationMs,
        _in,
        _out,
        _cacheRead,
        _cacheCreate,
        _perModel
            .OrderByDescending(kv => kv.Value.Cost)
            .Select(kv => new UsageModel(kv.Key, kv.Value.Cost, kv.Value.In, kv.Value.Out, kv.Value.CacheRead, kv.Value.CacheCreate))
            .ToList(),
        _turns.AsEnumerable().Reverse().Take(MaxRecentTurns).ToList());

    // JsonNode 는 저장된 숫자 형식(int/long/double)이 달라도 읽히도록 직접 변환한다.
    private static long ReadLong(JsonNode? node)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<long>(out var l)) return l;
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<double>(out var d)) return (long)d;
        }

        return 0;
    }

    private static double ReadDouble(JsonNode? node)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<double>(out var d)) return d;
            if (v.TryGetValue<long>(out var l)) return l;
            if (v.TryGetValue<int>(out var i)) return i;
        }

        return 0;
    }

    /// <summary>누적값이 줄었다면 프로세스가 바뀐 것으로 보고 현재 값 전체를 이번 증가분으로 본다.</summary>
    private static double Delta(double current, double previous) => current >= previous ? current - previous : current;

    private static long Delta(long current, long previous) => current >= previous ? current - previous : current;

    private static List<KeyValuePair<string, Totals>> ReadCumulative(JsonObject evt)
    {
        var result = new List<KeyValuePair<string, Totals>>();
        if (evt["models"] is JsonArray models)
        {
            foreach (var node in models)
            {
                if (node is JsonObject m && m["model"]?.GetValue<string>() is { Length: > 0 } name)
                {
                    result.Add(new(name, new Totals(
                        ReadDouble(m["costUsd"]),
                        ReadLong(m["inputTokens"]),
                        ReadLong(m["outputTokens"]),
                        ReadLong(m["cacheReadTokens"]),
                        ReadLong(m["cacheCreationTokens"]))));
                }
            }
        }

        if (result.Count == 0 && evt["costUsd"] is not null)
        {
            // 모델별 집계가 없던 예전 기록: 총 비용만 쓴다.
            result.Add(new("(unknown)", new Totals(ReadDouble(evt["costUsd"]), 0, 0, 0, 0)));
        }

        return result;
    }
}
