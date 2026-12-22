using System.Text.Json.Nodes;
using Pylon.Core.Chat;
using Pylon.Core.Domain;
using Pylon.Core.Services;
using Pylon.Core.ViewModels.Features.Workspace;

namespace Pylon.Tests;

/// <summary>대화 저장, 이전 세션 목록/불러오기, 권한 모드, 카드로 열기.</summary>
[Collection("ChatStore")]   // 정적 ClaudeChatStore.Default 를 바꿔 끼우므로 같은 컬렉션에서 순서대로 실행한다
public sealed class ClaudeChatTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pylon-chat-tests-" + Guid.NewGuid().ToString("N"));
    private readonly ClaudeChatStore _previousDefault;

    public ClaudeChatTests()
    {
        Directory.CreateDirectory(_root);
        _previousDefault = ClaudeChatStore.Default;
        ClaudeChatStore.Default = new ClaudeChatStore(Path.Combine(_root, "chats"));
    }

    public void Dispose()
    {
        ClaudeChatStore.Default = _previousDefault;
        try { Directory.Delete(_root, recursive: true); } catch { /* 임시 폴더 */ }
    }

    // ---------- 폴더 이름 / 세션 목록 / 트랜스크립트 ----------

    [Fact]
    public void Project_directory_name_replaces_every_non_alphanumeric_with_a_dash()
    {
        Assert.Equal(
            "C--Users-dm-AppData-Local-Temp-cc-probe",
            ClaudeSessionCatalog.EncodeProjectDirectory(@"C:\Users\dm\AppData\Local\Temp\cc_probe"));
    }

    private string WriteSession(string profile, string workDir, string id, DateTime writtenUtc, params string[] lines)
    {
        var dir = ClaudeSessionCatalog.ProjectDirectoryFor(workDir, profile);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, id + ".jsonl");
        File.WriteAllLines(path, lines);
        File.SetLastWriteTimeUtc(path, writtenUtc);
        return path;
    }

    private const string UserLine = """{"type":"user","isSidechain":false,"message":{"role":"user","content":"파일 목록 보여줘"}}""";

    [Fact]
    public void Session_list_is_newest_first_and_skips_sessions_without_a_human_prompt()
    {
        var work = Path.Combine(_root, "proj");
        WriteSession(_root, work, "old", DateTime.UtcNow.AddHours(-3), UserLine);
        WriteSession(_root, work, "new", DateTime.UtcNow.AddHours(-1),
            """{"type":"queue-operation","operation":"enqueue"}""",
            """{"type":"user","message":{"role":"user","content":"<command-name>/clear</command-name>"}}""",
            """{"type":"user","message":{"role":"user","content":"두번째 대화 시작"}}""");
        WriteSession(_root, work, "empty", DateTime.UtcNow, """{"type":"attachment"}""");

        var list = ClaudeSessionCatalog.List(work, _root);

        Assert.Equal(["new", "old"], list.Select(s => s.Id).ToArray());
        Assert.Equal("두번째 대화 시작", list[0].Preview);
    }

    [Fact]
    public void Session_lookup_refuses_ids_that_escape_the_project_folder()
    {
        Assert.Null(ClaudeSessionCatalog.FindTranscript(_root, @"..\..\secret", _root));
        Assert.Null(ClaudeSessionCatalog.FindTranscript(_root, "no-such-session", _root));
    }

    [Fact]
    public void Transcript_becomes_user_messages_tool_cards_and_answers_without_noise()
    {
        var work = Path.Combine(_root, "proj2");
        var path = WriteSession(_root, work, "s1", DateTime.UtcNow,
            """{"type":"queue-operation"}""",
            UserLine,
            """{"type":"assistant","isSidechain":false,"message":{"id":"m1","content":[{"type":"tool_use","id":"t1","name":"Bash","input":{"command":"ls"}}]}}""",
            """{"type":"user","isSidechain":false,"message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"t1","content":"a.txt"}]}}""",
            """{"type":"assistant","isSidechain":true,"message":{"id":"side","content":[{"type":"text","text":"서브에이전트 내부"}]}}""",
            """{"type":"user","isMeta":true,"message":{"role":"user","content":"메타 메시지"}}""",
            """{"type":"assistant","isSidechain":false,"message":{"id":"m2","content":[{"type":"text","text":"a.txt 가 있습니다"}]}}""");

        var events = ClaudeTranscriptReader.ReadEvents(path);

        Assert.Equal(
            "userMessage,blockStart,toolInput,toolResult,assistantText",
            string.Join(",", events.Select(e => e["type"]!.GetValue<string>())));
        Assert.Equal("파일 목록 보여줘", events[0]["text"]!.GetValue<string>());
        Assert.Equal("a.txt 가 있습니다", events[4]["text"]!.GetValue<string>());
    }

    // ---------- 저장소 ----------

    [Fact]
    public void Store_round_trips_events_session_and_mode()
    {
        var store = new ClaudeChatStore(Path.Combine(_root, "store"));
        var events = new List<JsonObject> { new() { ["type"] = "userMessage", ["text"] = "안녕" } };

        store.Save(@"C:\work\a", new ClaudeChatSnapshot("sess-1", "plan", events));
        var loaded = store.Load(@"C:\Work\A\");   // 대소문자·끝 구분자는 같은 폴더로 본다

        Assert.Equal("sess-1", loaded.SessionId);
        Assert.Equal("plan", loaded.PermissionMode);
        Assert.Equal("안녕", Assert.Single(loaded.Events)["text"]!.GetValue<string>());
    }

    [Fact]
    public void Split_conversations_in_the_same_folder_keep_separate_store_files()
    {
        var store = new ClaudeChatStore(Path.Combine(_root, "store-split"));
        store.Save(@"C:\work\a", new ClaudeChatSnapshot("main", null, [new JsonObject { ["type"] = "userMessage", ["text"] = "본대화" }]));
        store.Save(@"C:\work\a", new ClaudeChatSnapshot("split", null, [new JsonObject { ["type"] = "userMessage", ["text"] = "분할대화" }]), "pane-2");

        Assert.Equal("본대화", Assert.Single(store.Load(@"C:\work\a").Events)["text"]!.GetValue<string>());
        Assert.Equal("분할대화", Assert.Single(store.Load(@"C:\work\a", "pane-2").Events)["text"]!.GetValue<string>());
        Assert.NotEqual(store.PathFor(@"C:\work\a"), store.PathFor(@"C:\work\a", "pane-2"));
    }

    [Fact]
    public void Store_treats_a_corrupt_file_as_empty()
    {
        var store = new ClaudeChatStore(Path.Combine(_root, "store2"));
        Directory.CreateDirectory(Path.Combine(_root, "store2"));
        File.WriteAllText(store.PathFor(@"C:\x"), "{ not json");

        var loaded = store.Load(@"C:\x");

        Assert.Null(loaded.SessionId);
        Assert.Empty(loaded.Events);
    }

    // ---------- 권한 모드 ----------

    [Fact]
    public void Permission_mode_becomes_a_launch_flag_only_when_chosen()
    {
        Assert.DoesNotContain("--permission-mode", ClaudeChatSession.BuildArguments(null, null));

        var args = ClaudeChatSession.BuildArguments("abc", "plan");
        Assert.Equal("plan", args[args.ToList().IndexOf("--permission-mode") + 1]);
        Assert.Equal("abc", args[args.ToList().IndexOf("--resume") + 1]);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("default", true)]
    [InlineData("acceptEdits", true)]
    [InlineData("auto", true)]
    [InlineData("plan", true)]
    [InlineData("bypassPermissions", false)]   // 화면에서는 모든 권한 우회를 제공하지 않는다
    [InlineData("nonsense", false)]
    public void Only_the_offered_permission_modes_are_valid(string? mode, bool valid) =>
        Assert.Equal(valid, ClaudeChatSession.IsValidPermissionMode(mode));

    // ---------- 뷰모델 ----------

    private static AgentChatTabViewModel NewChat(string dir) =>
        new(AgentChatTabViewModel.KeyFor(dir), "t", dir);

    [Fact]
    public void Chat_restores_the_saved_conversation_and_replays_it_to_a_new_view()
    {
        var dir = Path.Combine(_root, "work");
        ClaudeChatStore.Default.Save(dir, new ClaudeChatSnapshot("s9", "acceptEdits",
            [new JsonObject { ["type"] = "userMessage", ["text"] = "이어서" }]));

        var chat = NewChat(dir);
        var replay = chat.AttachView(_ => { });

        Assert.Equal("acceptEdits", chat.PermissionMode);
        Assert.Equal("이어서", JsonNode.Parse(Assert.Single(replay))!["text"]!.GetValue<string>());
        Assert.False(chat.IsTurnRunning);
    }

    [Fact]
    public void New_conversation_clears_the_log_tells_attached_views_and_persists_the_empty_state()
    {
        var dir = Path.Combine(_root, "work2");
        ClaudeChatStore.Default.Save(dir, new ClaudeChatSnapshot("s9", null,
            [new JsonObject { ["type"] = "userMessage", ["text"] = "이전" }]));
        var chat = NewChat(dir);
        var received = new List<string>();
        chat.AttachView(received.Add);

        chat.NewConversation();

        Assert.Contains("\"reset\"", received[0]);
        Assert.Empty(chat.AttachView(_ => { }));
        var saved = ClaudeChatStore.Default.Load(dir);
        Assert.Empty(saved.Events);
        Assert.Null(saved.SessionId);
    }

    [Fact]
    public void Changing_the_permission_mode_is_saved_and_unknown_modes_are_ignored()
    {
        var dir = Path.Combine(_root, "work3");
        var chat = NewChat(dir);

        chat.SetPermissionMode("plan");
        chat.SetPermissionMode("bypassPermissions");

        Assert.Equal("plan", chat.PermissionMode);
        Assert.Equal("plan", ClaudeChatStore.Default.Load(dir).PermissionMode);
    }

    // ---------- 카드 ----------

    private static WorkspaceTabsViewModel NewWorkspace() =>
        new(new FakePowerShellSessionFactory(), new ImmediateUiDispatcher(), new MarkdownRenderService(), new FakeLocalApiInfo());

    [Fact]
    public void Chat_opens_as_a_document_card_and_a_second_open_focuses_the_same_card()
    {
        var workspace = NewWorkspace();
        var dir = Path.Combine(_root, "proj");

        var first = workspace.OpenOrFocusAgentChat(dir, "proj · Claude", "p1", "proj");
        var second = workspace.OpenOrFocusAgentChat(dir, "proj · Claude", "p1", "proj");

        Assert.Same(first, second);
        Assert.IsType<AgentChatTabViewModel>(first.Document);
        Assert.True(first.IsChatDocument);
        Assert.Same(first, workspace.ActiveTab);
        Assert.Single(workspace.Tabs);
    }

    [Fact]
    public void Open_chat_cards_are_saved_with_their_folder_so_they_come_back_after_a_restart()
    {
        var workspace = NewWorkspace();
        var dir = Path.Combine(_root, "proj");
        workspace.OpenOrFocusAgentChat(dir, "proj · Claude", "p1", "proj");

        var entry = Assert.Single(workspace.CapturePersistedTabs());

        Assert.Equal(PersistedTabKind.AgentChat, entry.Kind);
        Assert.Equal(WorkspacePath.Normalize(dir), entry.WorkingDirectory);
        Assert.Equal("proj", entry.Label);
    }

    [Fact]
    public void Closing_the_chat_card_saves_the_conversation_and_a_reopened_card_shows_it_again()
    {
        var workspace = NewWorkspace();
        var dir = Path.Combine(_root, "proj");
        var card = workspace.OpenOrFocusAgentChat(dir, "proj · Claude", "p1", "proj");
        ((AgentChatTabViewModel)card.Document).SetPermissionMode("acceptEdits");

        workspace.CloseTab(card);
        var reopened = workspace.OpenOrFocusAgentChat(dir, "proj · Claude", "p1", "proj");

        Assert.Equal("acceptEdits", ((AgentChatTabViewModel)reopened.Document).PermissionMode);
    }

    [Fact]
    public void Compaction_summary_in_transcript_becomes_a_single_system_notice_instead_of_user_bubble()
    {
        var userProfile = Path.Combine(_root, "profile");
        var workDir = Path.Combine(_root, "scratch-compact");
        var projectDir = ClaudeSessionCatalog.ProjectDirectoryFor(workDir, userProfile);
        Directory.CreateDirectory(projectDir);

        var sessionFile = Path.Combine(projectDir, "sess-1.jsonl");
        File.WriteAllLines(sessionFile,
        [
            """{"type":"system","subtype":"compact_boundary"}""",
            """{"type":"user","isCompactSummary":true,"message":{"role":"user","content":"This session is being continued from a previous conversation that ran out of context. Summary: ..."}}""",
            """{"type":"user","message":{"role":"user","content":"코멘트 확인해줘"}}""",
            """{"type":"assistant","message":{"id":"m1","content":[{"type":"text","text":"확인했습니다."}]}}"""
        ]);

        // Session list preview skips the compaction summary and picks the real human prompt.
        var sessions = ClaudeSessionCatalog.List(workDir, userProfile);
        var info = Assert.Single(sessions);
        Assert.Equal("코멘트 확인해줘", info.Preview);

        // Transcript reader emits a single deduplicated systemNotice (not userMessage) for compaction.
        var events = ClaudeTranscriptReader.ReadEvents(sessionFile);
        var notices = events.Where(e => e["type"]?.GetValue<string>() == "systemNotice").ToList();
        var users = events.Where(e => e["type"]?.GetValue<string>() == "userMessage").ToList();

        Assert.Single(notices);
        Assert.Equal(ClaudeTranscriptReader.CompactionNoticeText, notices[0]["text"]?.GetValue<string>());
        Assert.Single(users);
        Assert.Equal("코멘트 확인해줘", users[0]["text"]?.GetValue<string>());
    }

    [Fact]
    public void Cached_chat_snapshot_normalizes_old_compaction_user_message_into_system_notice()
    {
        var dir = Path.Combine(_root, "cached-compact");
        ClaudeChatStore.Default.Save(dir, new ClaudeChatSnapshot(
            "sess-old",
            null,
            [
                new JsonObject
                {
                    ["type"] = "userMessage",
                    ["text"] = "This session is being continued from a previous conversation that ran out of context.\nSummary: ..."
                },
                new JsonObject
                {
                    ["type"] = "userMessage",
                    ["text"] = "실제 질문"
                }
            ]));

        var loaded = ClaudeChatStore.Default.Load(dir);
        Assert.Equal(2, loaded.Events.Count);
        Assert.Equal("systemNotice", loaded.Events[0]["type"]?.GetValue<string>());
        Assert.Equal(ClaudeTranscriptReader.CompactionNoticeText, loaded.Events[0]["text"]?.GetValue<string>());
        Assert.Equal("userMessage", loaded.Events[1]["type"]?.GetValue<string>());
        Assert.Equal("실제 질문", loaded.Events[1]["text"]?.GetValue<string>());
    }

    [Fact]
    public void Live_compact_boundary_stream_event_translates_to_system_notice()
    {
        var translator = new ClaudeStreamTranslator();
        var events = translator.Translate("""{"type":"system","subtype":"compact_boundary"}""");

        var evt = Assert.Single(events);
        Assert.Equal("systemNotice", evt["type"]?.GetValue<string>());
        Assert.Equal(ClaudeTranscriptReader.CompactionNoticeText, evt["text"]?.GetValue<string>());
    }

    // ---------- 답변 중 추가 메시지 대기열 ----------

    private sealed class RecordingChatSession : IAgentChatSession
    {
        public event Action<JsonObject>? UiEvent;
        public List<string> SentMessages { get; } = [];
        public int InterruptCount { get; private set; }

        public AgentType Agent => AgentType.Claude;
        public string WorkingDirectory => @"C:\work\queue";
        public string? SessionId { get; private set; }
        public string? PermissionMode { get; private set; }
        public string? Model { get; private set; }

        public void Emit(JsonObject evt) => UiEvent?.Invoke(evt);

        public void Restore(string? sessionId, string? permissionMode, string? model)
        {
            SessionId = sessionId;
            PermissionMode = permissionMode;
            Model = model;
        }

        public void SendUserMessage(string text) => SentMessages.Add(text);
        public void RespondPermission(string requestId, bool allow, bool remember, string? message = null) { }
        public void Interrupt() => InterruptCount++;
        public void SetPermissionMode(string? mode) => PermissionMode = mode;
        public Task<string?> SetModelAsync(string? model) { Model = model; return Task.FromResult(model); }
        public void StartNewConversation() => SessionId = null;
        public void ResumeFrom(string sessionId) => SessionId = sessionId;
        public Task<JsonObject> LoadCatalogAsync() => Task.FromResult(new JsonObject { ["type"] = "slashCatalog" });
        public Task<JsonObject> LoadMcpStatusAsync() => Task.FromResult(new JsonObject { ["type"] = "mcpStatus" });
        public Task<JsonObject> LoadSessionInfoAsync() => Task.FromResult(new JsonObject { ["type"] = "sessionInfo" });
        public Task ReconnectMcpAsync(string server) => Task.CompletedTask;
        public Task SetMcpEnabledAsync(string server, bool enabled) => Task.CompletedTask;
        public void Dispose() { }
    }

    [Fact]
    public void Mid_turn_messages_wait_in_viewmodel_queue_and_dispatch_one_per_turn()
    {
        var dir = Path.Combine(_root, "queue-seq");
        var session = new RecordingChatSession();
        var chat = NewChat(dir);
        chat.SessionFactory = (_, _) => session;

        var live = new List<JsonObject>();
        chat.AttachView(json => live.Add(JsonNode.Parse(json)!.AsObject()));

        // 1번 메시지 전송 -> 즉시 CLI 로 전달된다.
        chat.SendUserMessage("첫 번째 작업");
        Assert.Equal(["첫 번째 작업"], session.SentMessages);

        // 1번 턴이 도는 중에 2번·3번 메시지를 보낸다 -> CLI 로 아직 나가지 않고 화면 대기열에만 오른다.
        chat.SendUserMessage("두 번째 작업");
        chat.SendUserMessage("세 번째 작업");
        Assert.Equal(["첫 번째 작업"], session.SentMessages);

        var queueAdds = live.Where(e => e["type"]?.GetValue<string>() == "queueAdd").ToList();
        Assert.Equal(2, queueAdds.Count);
        Assert.Equal("두 번째 작업", queueAdds[0]["text"]?.GetValue<string>());
        Assert.Equal("세 번째 작업", queueAdds[1]["text"]?.GetValue<string>());

        // 새 웹뷰가 붙으면 저장 로그 뒤에 대기열 항목도 함께 되감는다.
        var reattached = chat.AttachView(_ => { }).Select(j => JsonNode.Parse(j)!.AsObject()).ToList();
        Assert.Equal(2, reattached.Count(e => e["type"]?.GetValue<string>() == "queueAdd"));
        // 영속 로그에는 아직 실제로 보내지 않은 2·3번 메시지가 들어가지 않는다.
        Assert.Single(chat.SnapshotLog(), e => e["type"]?.GetValue<string>() == "userMessage");

        // 1번 턴 완료 -> 2번만 대기열에서 빠지고 CLI 로 전송된다 (3번은 여전히 대기).
        session.Emit(new JsonObject { ["type"] = "assistantText", ["text"] = "1번 답변" });
        session.Emit(new JsonObject { ["type"] = "turnEnd", ["isError"] = false });

        Assert.Equal(["첫 번째 작업", "두 번째 작업"], session.SentMessages);
        Assert.True(chat.IsTurnRunning);
        Assert.Single(live, e => e["type"]?.GetValue<string>() == "queueRemove" && e["id"]?.GetValue<string>() == queueAdds[0]["id"]?.GetValue<string>());

        // 2번 턴 완료 -> 3번이 CLI 로 전송된다.
        session.Emit(new JsonObject { ["type"] = "assistantText", ["text"] = "2번 답변" });
        session.Emit(new JsonObject { ["type"] = "turnEnd", ["isError"] = false });

        Assert.Equal(["첫 번째 작업", "두 번째 작업", "세 번째 작업"], session.SentMessages);
        Assert.True(chat.IsTurnRunning);

        // 3번 턴 완료 -> 모든 턴 종료, 로그는 프롬프트-답변 순서가 정확히 맞고 queued 플래그가 없다.
        session.Emit(new JsonObject { ["type"] = "assistantText", ["text"] = "3번 답변" });
        session.Emit(new JsonObject { ["type"] = "turnEnd", ["isError"] = false });

        Assert.False(chat.IsTurnRunning);
        var timeline = chat.SnapshotLog()
            .Where(e => e["type"]?.GetValue<string>() is "userMessage" or "assistantText" or "turnEnd")
            .Select(e => e["type"]!.GetValue<string>() + ":" + (e["text"]?.GetValue<string>() ?? ""))
            .ToArray();
        Assert.Equal(
            [
                "userMessage:첫 번째 작업",
                "assistantText:1번 답변",
                "turnEnd:",
                "userMessage:두 번째 작업",
                "assistantText:2번 답변",
                "turnEnd:",
                "userMessage:세 번째 작업",
                "assistantText:3번 답변",
                "turnEnd:"
            ],
            timeline);
        Assert.All(chat.SnapshotLog().Where(e => e["type"]?.GetValue<string>() == "userMessage"), e => Assert.Null(e["queued"]));
    }

    [Fact]
    public void Interrupt_or_error_turn_clears_queued_messages_without_sending_them()
    {
        var dir = Path.Combine(_root, "queue-cancel");
        var session = new RecordingChatSession();
        var chat = NewChat(dir);
        chat.SessionFactory = (_, _) => session;

        var live = new List<JsonObject>();
        chat.AttachView(json => live.Add(JsonNode.Parse(json)!.AsObject()));

        chat.SendUserMessage("첫 번째");
        chat.SendUserMessage("취소될 대기 메시지");

        chat.Interrupt();
        Assert.Equal(1, session.InterruptCount);
        Assert.Contains(live, e => e["type"]?.GetValue<string>() == "queueClear");

        session.Emit(new JsonObject { ["type"] = "turnEnd", ["isError"] = false });
        Assert.Equal(["첫 번째"], session.SentMessages);
        Assert.False(chat.IsTurnRunning);

        // 오류로 끝난 턴도 대기 메시지를 자동으로 이어서 보내지 않고 비운다.
        live.Clear();
        chat.SendUserMessage("두 번째");
        chat.SendUserMessage("오류 뒤 취소될 메시지");
        session.Emit(new JsonObject { ["type"] = "turnEnd", ["isError"] = true });

        Assert.Equal(["첫 번째", "두 번째"], session.SentMessages);
        Assert.Contains(live, e => e["type"]?.GetValue<string>() == "queueClear");
        Assert.False(chat.IsTurnRunning);
    }

    [Fact]
    public void Restoring_legacy_queued_message_absorbed_in_same_turn_keeps_prompt_above_its_answer()
    {
        var dir = Path.Combine(_root, "legacy-same-turn");
        ClaudeChatStore.Default.Save(dir, new ClaudeChatSnapshot(
            "sess-legacy",
            null,
            [
                new JsonObject { ["type"] = "userMessage", ["text"] = "문서 만들어줘" },
                new JsonObject { ["type"] = "blockStart", ["id"] = "t0", ["kind"] = "thinking" },
                new JsonObject { ["type"] = "userMessage", ["text"] = "옛날 문서 지워줘", ["queued"] = true },
                new JsonObject { ["type"] = "assistantText", ["text"] = "문서를 만들었고 옛날 문서 삭제를 시도했어요." },
                new JsonObject { ["type"] = "turnEnd", ["isError"] = false }
            ]));

        var loaded = ClaudeChatStore.Default.Load(dir);
        var order = loaded.Events
            .Where(e => e["type"]?.GetValue<string>() is "userMessage" or "assistantText" or "turnEnd")
            .Select(e => e["type"]!.GetValue<string>() + ":" + (e["text"]?.GetValue<string>() ?? ""))
            .ToArray();

        Assert.Equal(
            [
                "userMessage:문서 만들어줘",
                "userMessage:옛날 문서 지워줘",
                "assistantText:문서를 만들었고 옛날 문서 삭제를 시도했어요.",
                "turnEnd:"
            ],
            order);
        Assert.All(loaded.Events.Where(e => e["type"]?.GetValue<string>() == "userMessage"), e => Assert.Null(e["queued"]));
    }

    [Fact]
    public void Restoring_legacy_queued_message_run_in_separate_turn_places_it_before_the_next_answer()
    {
        var dir = Path.Combine(_root, "legacy-next-turn");
        ClaudeChatStore.Default.Save(dir, new ClaudeChatSnapshot(
            "sess-grok-legacy",
            null,
            [
                new JsonObject { ["type"] = "userMessage", ["text"] = "1번 질문" },
                new JsonObject { ["type"] = "userMessage", ["text"] = "2번 질문", ["queued"] = true },
                new JsonObject { ["type"] = "assistantText", ["text"] = "1번 답변" },
                new JsonObject { ["type"] = "turnEnd", ["isError"] = false },
                new JsonObject { ["type"] = "assistantText", ["text"] = "2번 답변" },
                new JsonObject { ["type"] = "turnEnd", ["isError"] = false }
            ]));

        var loaded = ClaudeChatStore.Default.Load(dir);
        var order = loaded.Events
            .Where(e => e["type"]?.GetValue<string>() is "userMessage" or "assistantText" or "turnEnd")
            .Select(e => e["type"]!.GetValue<string>() + ":" + (e["text"]?.GetValue<string>() ?? ""))
            .ToArray();

        Assert.Equal(
            [
                "userMessage:1번 질문",
                "assistantText:1번 답변",
                "turnEnd:",
                "userMessage:2번 질문",
                "assistantText:2번 답변",
                "turnEnd:"
            ],
            order);
        Assert.All(loaded.Events.Where(e => e["type"]?.GetValue<string>() == "userMessage"), e => Assert.Null(e["queued"]));
    }
}
