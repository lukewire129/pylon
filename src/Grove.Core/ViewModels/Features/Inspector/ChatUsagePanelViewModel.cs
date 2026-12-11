using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Grove.Core.Core.Chat;
using Grove.Core.ViewModels.Features.Workspace;

namespace Grove.Core.ViewModels.Features.Inspector;

public sealed record UsageTurnRow(string Time, string Cost, string Duration, string Tokens);

public sealed record UsageModelRow(string Model, string Cost, string Tokens);

/// <summary>
/// 오른쪽 인스펙터의 "사용량" 탭. 포커스된 대화 카드의 비용을 보여 준다.
/// 비용은 API 정가 기준 추정치다 (구독 요금제의 실제 청구액이 아니다).
/// </summary>
public sealed partial class ChatUsagePanelViewModel : ObservableObject
{
    private AgentChatTabViewModel? _chat;

    [ObservableProperty] private bool _hasChat;
    [ObservableProperty] private bool _hasData;
    [ObservableProperty] private string _chatTitle = string.Empty;
    [ObservableProperty] private string _totalCost = "$0.0000";
    [ObservableProperty] private string _turnsText = "0";
    [ObservableProperty] private string _durationText = "-";
    [ObservableProperty] private string _inputText = "0";
    [ObservableProperty] private string _outputText = "0";
    [ObservableProperty] private string _cacheReadText = "0";
    [ObservableProperty] private string _cacheCreateText = "0";
    [ObservableProperty] private string _averageCostText = "-";
    [ObservableProperty] private IReadOnlyList<UsageTurnRow> _turns = [];
    [ObservableProperty] private IReadOnlyList<UsageModelRow> _models = [];

    /// <summary>포커스된 대화를 바꾼다. null 이면 비운다.</summary>
    public void Attach(AgentChatTabViewModel? chat)
    {
        if (ReferenceEquals(_chat, chat))
        {
            return;
        }

        if (_chat is not null)
        {
            _chat.UsageChanged -= OnUsageChanged;
        }

        _chat = chat;
        if (_chat is not null)
        {
            _chat.UsageChanged += OnUsageChanged;
        }

        Refresh();
    }

    private void OnUsageChanged(object? sender, EventArgs e) => Refresh();

    private void Refresh()
    {
        var chat = _chat;
        HasChat = chat is not null;
        ChatTitle = chat?.Title ?? string.Empty;
        Apply(chat?.Usage ?? ClaudeUsageSnapshot.Empty);
    }

    internal void Apply(ClaudeUsageSnapshot u)
    {
        HasData = u.Turns > 0;
        TotalCost = FormatCost(u.TotalCostUsd);
        TurnsText = u.Turns.ToString(CultureInfo.InvariantCulture);
        DurationText = u.Turns > 0 ? FormatDuration(u.TotalDurationMs) : "-";
        InputText = FormatTokens(u.InputTokens);
        OutputText = FormatTokens(u.OutputTokens);
        CacheReadText = FormatTokens(u.CacheReadTokens);
        CacheCreateText = FormatTokens(u.CacheCreationTokens);
        AverageCostText = u.Turns > 0 ? FormatCost(u.TotalCostUsd / u.Turns) : "-";
        Models = u.Models
            .Select(m => new UsageModelRow(m.Model, FormatCost(m.CostUsd), TokenSummary(m.InputTokens, m.OutputTokens, m.CacheReadTokens + m.CacheCreationTokens)))
            .ToList();
        Turns = u.RecentTurns
            .Select(t => new UsageTurnRow(
                t.At?.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "-",
                FormatCost(t.CostUsd),
                FormatDuration(t.DurationMs),
                TokenSummary(t.InputTokens, t.OutputTokens, t.CacheReadTokens + t.CacheCreationTokens)))
            .ToList();
    }

    public static string FormatCost(double usd) =>
        "$" + usd.ToString(usd >= 1 ? "0.00" : "0.0000", CultureInfo.InvariantCulture);

    public static string FormatDuration(long ms)
    {
        if (ms < 60_000)
        {
            return (ms / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + "초";
        }

        var span = TimeSpan.FromMilliseconds(ms);
        return span.TotalHours >= 1
            ? $"{(int)span.TotalHours}시간 {span.Minutes}분"
            : $"{span.Minutes}분 {span.Seconds}초";
    }

    public static string FormatTokens(long n) => n switch
    {
        >= 1_000_000 => (n / 1_000_000.0).ToString("0.0", CultureInfo.InvariantCulture) + "M",
        >= 10_000 => (n / 1000.0).ToString("0.#", CultureInfo.InvariantCulture) + "k",
        >= 1_000 => (n / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + "k",
        _ => n.ToString(CultureInfo.InvariantCulture)
    };

    private static string TokenSummary(long input, long output, long cache) =>
        $"입력 {FormatTokens(input)} · 출력 {FormatTokens(output)} · 캐시 {FormatTokens(cache)}";
}
