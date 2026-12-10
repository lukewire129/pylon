using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using Grove.Core.Core.Domain;
using Grove.Core.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Grove.Core.ViewModels.Features.Workspace;

public enum GroupChatCommandKind
{
    GeneralMessage,
    CreateTicket,
    InviteProjects,
    MentionWorktree
}

public sealed record ParsedGroupChatInput(
    GroupChatCommandKind Kind,
    IReadOnlyList<string> MentionedProjects,
    string Prompt);

public static class GroupChatCommandParser
{
    private static readonly Regex MentionRegex = new(@"@([^\s,]+)", RegexOptions.Compiled);

    public static ParsedGroupChatInput Parse(string rawInput, IReadOnlyList<string>? preselectedProjects = null)
    {
        var trimmed = (rawInput ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return new ParsedGroupChatInput(GroupChatCommandKind.GeneralMessage, [], string.Empty);
        }

        if (trimmed.StartsWith("/ticket", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("/티켓", StringComparison.OrdinalIgnoreCase))
        {
            var body = StripLeadingToken(trimmed);
            var (mentions, cleanPrompt) = ExtractMentions(body);
            var merged = MergeProjects(preselectedProjects, mentions);
            return new ParsedGroupChatInput(GroupChatCommandKind.CreateTicket, merged, cleanPrompt);
        }

        if (trimmed.StartsWith("/invite", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("/초대", StringComparison.OrdinalIgnoreCase))
        {
            var body = StripLeadingToken(trimmed);
            var (mentions, cleanPrompt) = ExtractMentions(body);
            var merged = MergeProjects(preselectedProjects, mentions);
            return new ParsedGroupChatInput(GroupChatCommandKind.InviteProjects, merged, cleanPrompt);
        }

        if (trimmed.StartsWith('@'))
        {
            var (mentions, cleanPrompt) = ExtractMentions(trimmed);
            if (mentions.Count > 0 && !string.IsNullOrWhiteSpace(cleanPrompt))
            {
                return new ParsedGroupChatInput(GroupChatCommandKind.MentionWorktree, mentions, cleanPrompt);
            }
        }

        if (preselectedProjects is { Count: > 0 })
        {
            return new ParsedGroupChatInput(
                GroupChatCommandKind.CreateTicket,
                preselectedProjects.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                trimmed);
        }

        return new ParsedGroupChatInput(GroupChatCommandKind.GeneralMessage, [], trimmed);
    }

    private static string StripLeadingToken(string text)
    {
        var firstSpace = text.IndexOfAny([' ', '\t', '\r', '\n']);
        return firstSpace < 0 ? string.Empty : text[(firstSpace + 1)..].Trim();
    }

    private static (IReadOnlyList<string> Mentions, string CleanPrompt) ExtractMentions(string text)
    {
        var mentions = new List<string>();
        var cleaned = MentionRegex.Replace(text, match =>
        {
            var name = match.Groups[1].Value.Trim();
            if (!string.IsNullOrWhiteSpace(name) &&
                !mentions.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                mentions.Add(name);
            }

            return string.Empty;
        });

        cleaned = Regex.Replace(cleaned, @"\s{2,}", " ").Trim();
        return (mentions, cleaned);
    }

    private static IReadOnlyList<string> MergeProjects(IReadOnlyList<string>? first, IReadOnlyList<string> second)
    {
        var result = new List<string>();
        if (first is not null)
        {
            foreach (var p in first)
            {
                if (!string.IsNullOrWhiteSpace(p) && !result.Contains(p, StringComparer.OrdinalIgnoreCase))
                {
                    result.Add(p);
                }
            }
        }

        foreach (var p in second)
        {
            if (!string.IsNullOrWhiteSpace(p) && !result.Contains(p, StringComparer.OrdinalIgnoreCase))
            {
                result.Add(p);
            }
        }

        return result;
    }
}

public sealed partial class ChatProjectChipViewModel : ObservableObject
{
    public string ProjectId { get; }
    public string ProjectName { get; }
    public bool IsAlreadyInRoom { get; }

    [ObservableProperty]
    private bool _isSelected;

    public ChatProjectChipViewModel(string projectId, string projectName, bool isAlreadyInRoom = false)
    {
        ProjectId = projectId;
        ProjectName = projectName;
        IsAlreadyInRoom = isAlreadyInRoom;
    }

    [RelayCommand]
    private void ToggleSelected()
    {
        IsSelected = !IsSelected;
    }
}

public sealed record ChatRoomMemberBadge(
    string DisplayName,
    string StatusText,
    bool IsOrchestrator,
    bool IsRunning);

public sealed partial class GroupChatTabViewModel : WorkspaceTabViewModel
{
    private readonly IWorkspaceStateService _workspaceState;
    private readonly object _refreshSync = new();
    private readonly Func<IReadOnlyList<string>, string, Task> _onCreateTicket;
    private readonly Func<string, IReadOnlyList<string>, string, Task> _onInviteProjects;
    private readonly Func<string, string, string, Task> _onMentionWorktree;
    private readonly Func<string, string, Task> _onSendToOrchestrator;

    public string RoomId { get; }
    public bool IsGeneralRoom => string.Equals(RoomId, "general", StringComparison.OrdinalIgnoreCase);
    public bool IsTicketRoom => !IsGeneralRoom;

    public ObservableCollection<ChatMessageModel> Messages { get; } = [];
    public ObservableCollection<ChatRoomMemberBadge> RoomMembers { get; } = [];
    public ObservableCollection<ChatProjectChipViewModel> SelectableProjects { get; } = [];

    [ObservableProperty]
    private string _draftInput = string.Empty;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _helperHint;

    [ObservableProperty]
    private string _inputPlaceholder;

    public GroupChatTabViewModel(
        string roomId,
        string title,
        string subtitle,
        IWorkspaceStateService workspaceState,
        Func<IReadOnlyList<string>, string, Task> onCreateTicket,
        Func<string, IReadOnlyList<string>, string, Task> onInviteProjects,
        Func<string, string, string, Task> onMentionWorktree,
        Func<string, string, Task> onSendToOrchestrator)
        : base($"chat:{roomId}", WorkspaceTabKind.GroupChat, title, subtitle)
    {
        RoomId = string.IsNullOrWhiteSpace(roomId) ? "general" : roomId.Trim();
        _workspaceState = workspaceState;
        _onCreateTicket = onCreateTicket;
        _onInviteProjects = onInviteProjects;
        _onMentionWorktree = onMentionWorktree;
        _onSendToOrchestrator = onSendToOrchestrator;

        _helperHint = IsGeneralRoom
            ? "작업공간을 선택하거나 /ticket @작업공간1 @작업공간2 업무내용 으로 티켓방을 바로 열 수 있습니다. 선택 없이 입력하면 비서와 일반 대화합니다."
            : "@작업공간명 지시내용 으로 해당 워커에게 바로 지시하거나, /invite @작업공간명 조사내용 으로 새 작업공간을 이 방에 초대할 수 있습니다.";
        _inputPlaceholder = IsGeneralRoom
            ? "잡다한 질문은 바로 입력 · 티켓 시작은 작업공간 선택 또는 /ticket @LiveEdge @EdgeManager ..."
            : "비서에게 메시지 보내기 · @작업공간명 으로 워커 호출 · /invite @작업공간명 으로 초대";

        RefreshFromState();
    }

    public void RefreshFromState()
    {
        lock (_refreshSync)
        {
            var messages = _workspaceState.GetChatMessages(RoomId);
            Messages.Clear();
            foreach (var msg in messages)
            {
                Messages.Add(msg);
            }

            var selectedIds = SelectableProjects
                .Where(p => p is not null && p.IsSelected)
                .Select(p => p.ProjectId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            RoomMembers.Clear();
            var chief = _workspaceState.GetChiefBot();
            RoomMembers.Add(new ChatRoomMemberBadge(chief.Name, chief.StatusText, IsOrchestrator: true, IsRunning: chief.Status == BotStatus.Working));

            var allProjects = _workspaceState.GetAllProjects();
            var activeProjectIdsInRoom = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (IsTicketRoom)
            {
                var ticket = _workspaceState.GetTicket(RoomId);
                if (ticket is not null)
                {
                    Title = $"그룹챗 · {ticket.Title}";
                    Subtitle = $"{ticket.StatusText} · 참여 작업공간 {ticket.RelatedProjectIds.Count}";
                    foreach (var pid in ticket.RelatedProjectIds)
                    {
                        activeProjectIdsInRoom.Add(pid);
                    }
                }

                var projectsById = allProjects.ToDictionary(p => p.Id, p => p.Name, StringComparer.OrdinalIgnoreCase);
                foreach (var wt in _workspaceState.GetWorktreesForTicket(RoomId))
                {
                    activeProjectIdsInRoom.Add(wt.ProjectId);
                    var projName = projectsById.TryGetValue(wt.ProjectId, out var name) ? name : wt.ProjectId;
                    RoomMembers.Add(new ChatRoomMemberBadge(
                        $"@{projName} ({wt.Name})",
                        wt.RunStatusText,
                        IsOrchestrator: false,
                        IsRunning: wt.IsRunActive));
                }
            }

            SelectableProjects.Clear();
            foreach (var project in allProjects)
            {
                var inRoom = activeProjectIdsInRoom.Contains(project.Id);
                if (IsTicketRoom && inRoom)
                {
                    continue;
                }

                var chip = new ChatProjectChipViewModel(project.Id, project.Name, inRoom)
                {
                    IsSelected = selectedIds.Contains(project.Id)
                };
                SelectableProjects.Add(chip);
            }
        }
    }

    [RelayCommand]
    public async Task SendAsync()
    {
        var raw = DraftInput?.Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        var selectedProjects = SelectableProjects
            .Where(p => p.IsSelected)
            .Select(p => p.ProjectName)
            .ToList();

        var parsed = GroupChatCommandParser.Parse(raw, IsGeneralRoom ? selectedProjects : null);
        DraftInput = string.Empty;

        foreach (var chip in SelectableProjects)
        {
            chip.IsSelected = false;
        }

        _workspaceState.AppendChatMessage(new ChatMessageModel(
            $"msg-{Guid.NewGuid():N}",
            RoomId,
            ChatMessageSenderKind.User,
            "나",
            raw,
            DateTimeOffset.Now));

        IsBusy = true;
        try
        {
            if (parsed.Kind == GroupChatCommandKind.CreateTicket)
            {
                var projects = parsed.MentionedProjects;
                if (projects.Count == 0)
                {
                    _workspaceState.AppendChatMessage(new ChatMessageModel(
                        $"msg-{Guid.NewGuid():N}",
                        RoomId,
                        ChatMessageSenderKind.System,
                        "시스템",
                        "티켓으로 묶을 작업공간을 하나 이상 선택하거나 `@작업공간명`으로 지정해 주세요.",
                        DateTimeOffset.Now,
                        IsError: true));
                    return;
                }

                await _onCreateTicket(projects, string.IsNullOrWhiteSpace(parsed.Prompt) ? "작업공간 조사 및 작업" : parsed.Prompt);
                return;
            }

            if (parsed.Kind == GroupChatCommandKind.InviteProjects ||
                (IsTicketRoom && selectedProjects.Count > 0 && parsed.Kind == GroupChatCommandKind.GeneralMessage))
            {
                if (!IsTicketRoom)
                {
                    await _onCreateTicket(parsed.MentionedProjects, parsed.Prompt);
                    return;
                }

                var inviteProjects = parsed.MentionedProjects.Count > 0
                    ? parsed.MentionedProjects
                    : selectedProjects;
                if (inviteProjects.Count == 0)
                {
                    _workspaceState.AppendChatMessage(new ChatMessageModel(
                        $"msg-{Guid.NewGuid():N}",
                        RoomId,
                        ChatMessageSenderKind.System,
                        "시스템",
                        "초대할 작업공간을 선택하거나 `/invite @작업공간명 조사내용` 형식으로 입력해 주세요.",
                        DateTimeOffset.Now,
                        IsError: true));
                    return;
                }

                await _onInviteProjects(RoomId, inviteProjects, string.IsNullOrWhiteSpace(parsed.Prompt) ? "연관 작업공간 추가 조사" : parsed.Prompt);
                return;
            }

            if (parsed.Kind == GroupChatCommandKind.MentionWorktree && IsTicketRoom && parsed.MentionedProjects.Count > 0)
            {
                await _onMentionWorktree(RoomId, parsed.MentionedProjects[0], parsed.Prompt);
                return;
            }

            await _onSendToOrchestrator(RoomId, parsed.Prompt);
        }
        finally
        {
            IsBusy = false;
            RefreshFromState();
        }
    }
}
