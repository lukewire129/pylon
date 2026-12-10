using System.Text;
using Grove.Core.Core.Domain;
using Grove.Core.Core.Services;

namespace Grove.Tests;

public class AgentTranscriptReaderTests
{
    [Fact]
    public void Claude_lines_become_user_assistant_and_tool_entries()
    {
        var lines = new[]
        {
            """{"type":"user","message":{"role":"user","content":"빌드 고쳐줘"}}""",
            """{"type":"assistant","message":{"content":[{"type":"thinking","thinking":"..."}]}}""",
            """{"type":"assistant","message":{"content":[{"type":"tool_use","name":"Bash","input":{"command":"dotnet build","description":"Build"}}]}}""",
            """{"type":"user","message":{"content":[{"type":"tool_result","content":"ok"}]}}""",
            """{"type":"assistant","message":{"content":[{"type":"text","text":"고쳤습니다."}]}}""",
            """{"type":"user","isMeta":true,"message":{"content":"<system-reminder>x</system-reminder>"}}""",
            """{"type":"user","message":{"content":"<command-name>/clear</command-name><command-args></command-args>"}}""",
            """{"type":"assistant","isSidechain":true,"message":{"content":[{"type":"text","text":"subagent"}]}}""",
            """{"type":"attachment","attachment":{}}""",
            """{"type":"user","message":"not an object"}""",
            "[1,2]",
            "not json"
        };

        var entries = lines.SelectMany(l => AgentTranscriptReader.ParseLine(AgentType.Claude, l)).ToList();

        Assert.Equal(
            [
                new AgentChatEntry(AgentChatEntryKind.User, "빌드 고쳐줘"),
                new AgentChatEntry(AgentChatEntryKind.Tool, "Build", "Bash"),
                new AgentChatEntry(AgentChatEntryKind.Assistant, "고쳤습니다."),
                new AgentChatEntry(AgentChatEntryKind.User, "/clear")
            ],
            entries);
    }

    [Fact]
    public void Codex_messages_come_from_event_msg_and_tools_from_response_items()
    {
        var lines = new[]
        {
            """{"type":"session_meta","payload":{"id":"abc","cwd":"C:\\repo"}}""",
            """{"type":"response_item","payload":{"type":"message","role":"user","content":[{"type":"input_text","text":"<environment_context/> 안녕"}]}}""",
            """{"type":"event_msg","payload":{"type":"user_message","message":"안녕"}}""",
            """{"type":"response_item","payload":{"type":"function_call","name":"shell","arguments":"{\"command\":\"ls\"}"}}""",
            """{"type":"response_item","payload":{"type":"custom_tool_call","name":"apply_patch","input":"*** Begin Patch"}}""",
            """{"type":"event_msg","payload":{"type":"agent_message","message":"끝났어요"}}""",
            """{"type":"event_msg","payload":{"type":"token_count"}}"""
        };

        var entries = lines.SelectMany(l => AgentTranscriptReader.ParseLine(AgentType.Codex, l)).ToList();

        Assert.Equal(
            [
                new AgentChatEntry(AgentChatEntryKind.User, "안녕"),
                new AgentChatEntry(AgentChatEntryKind.Tool, "ls", "shell"),
                new AgentChatEntry(AgentChatEntryKind.Tool, "*** Begin Patch", "apply_patch"),
                new AgentChatEntry(AgentChatEntryKind.Assistant, "끝났어요")
            ],
            entries);
    }

    [Fact]
    public void ReadNew_returns_only_appended_complete_lines()
    {
        var dir = Directory.CreateTempSubdirectory("grove-transcript-");
        var file = Path.Combine(dir.FullName, "s.jsonl");
        File.WriteAllText(file, """{"type":"user","message":{"content":"첫번째"}}""" + "\n", Encoding.UTF8);
        var reader = new AgentTranscriptReader(file, AgentType.Claude);

        Assert.Single(reader.ReadNew());
        Assert.Empty(reader.ReadNew());

        // A line still being written (no newline yet) waits for the next read.
        File.AppendAllText(file, """{"type":"user","message":{"content":"두번째"}}""", Encoding.UTF8);
        Assert.Empty(reader.ReadNew());
        File.AppendAllText(file, "\n", Encoding.UTF8);
        Assert.Equal("두번째", Assert.Single(reader.ReadNew()).Text);

        dir.Delete(recursive: true);
    }

    [Fact]
    public void FindTranscript_picks_the_newest_claude_file_for_the_folder()
    {
        var home = Directory.CreateTempSubdirectory("grove-home-");
        var cwd = @"C:\Users\dm\orca\projects\AgentIde";
        var projectDir = Directory.CreateDirectory(Path.Combine(home.FullName, ".claude", "projects", "C--Users-dm-orca-projects-AgentIde"));
        var old = Path.Combine(projectDir.FullName, "old.jsonl");
        var fresh = Path.Combine(projectDir.FullName, "fresh.jsonl");
        File.WriteAllText(old, "");
        File.WriteAllText(fresh, "");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddHours(-2));

        Assert.Equal(fresh, AgentTranscriptReader.FindTranscript(AgentType.Claude, cwd, null, null, home.FullName));
        // Only the old conversation exists since the agent started: fall back to the recorded session id.
        File.SetLastWriteTimeUtc(fresh, DateTime.UtcNow.AddHours(-2));
        Assert.Null(AgentTranscriptReader.FindTranscript(AgentType.Claude, cwd, null, DateTimeOffset.UtcNow.AddMinutes(-1), home.FullName));
        Assert.Equal(old, AgentTranscriptReader.FindTranscript(AgentType.Claude, cwd, "old", DateTimeOffset.UtcNow.AddMinutes(-1), home.FullName));

        home.Delete(recursive: true);
    }
}
