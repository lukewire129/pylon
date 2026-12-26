using System.Text;
using Pylon.Core.Domain;
using Pylon.Core.Services;

namespace Pylon.Core.Scratch;

/// <summary>A registered Pylon workspace exposed in a scratch pad's harness so the bot can target it in automations.</summary>
public sealed record ScratchWorkspaceEntry(string Name, string RootPath);

internal static class ScratchTemplates
{
    public const string AgentInstructions = """
        # 낙서장

        이 폴더는 낙서장이다. 새 대화처럼 깨끗하게 시작해 사용자와 아이디어를 나누는 곳이다.

        - 시작하면 `.memory/SOUL.md`와 `.memory/MEMORY.md`를 먼저 읽는다.
        - 오래 남길 사실은 에이전트 자체 메모리가 아니라 `.memory/MEMORY.md`에 한 줄에 하나, 날짜를 붙여 적는다. 자세한 내용은 `.memory/<주제>.md`에 쓰고 MEMORY.md에서 가리킨다.
        - 비밀 정보(비밀번호, 토큰, 키)는 적지 않는다.
        - 이 폴더 밖은 읽거나 쓰지 않는다. 사용자가 경로 또는 다른 낙서장·작업공간 이름을 직접 지정하거나, Pylon 자동화 폴더(`~/.pylon/automations`)를 관리할 때는 예외다.
        - `.memory/bot.json`은 Pylon가 쓰는 파일이니 고치지 않는다.

        ## 다른 낙서장·터미널로 작업 이어주기

        사용자가 다른 낙서장이나 작업공간으로 작업을 이어서 요청해 달라고 하면 지정된 이름(고정한 낙서장 이름·작업공간 이름)이나 폴더 경로, 세션 키 모두로 대상을 지정할 수 있다.

        - 실행 중인 터미널 목록 확인: `pylon agent list` (각 항목의 `name=<지정된 이름>`과 폴더 경로를 함께 보여 준다)
        - 작업 요청 보내기: `pylon agent prompt "<지정된 이름 또는 경로 또는 키>" "<이어서 할 작업 내용>"` (응답까지 기다리려면 `--wait` 추가)
        - 상대 터미널 출력 읽기: `pylon agent read "<지정된 이름 또는 경로 또는 키>"`
        - 대상 낙서장의 터미널이 아직 열려 있지 않으면 `pylon agent list`에 나오지 않는다. 이때는 아래 '다른 낙서장' 목록에서 이름에 맞는 폴더를 확인해 사용자에게 해당 낙서장을 먼저 열어 달라고 알리거나, 사용자가 요청한 범위에서 해당 경로를 참조한다.

        ## 팀 오피스 위임·보고 (`pylon delegation`)

        코딩 에이전트에게 작업을 위임하거나 완료 보고를 사용자 결재함(Pylon 팀 오피스)에 올릴 때는 `pylon delegation`을 사용해 `~/.pylon/delegations.json` 상태를 갱신한다.

        - 위임 시작 등록: `pylon delegation start --id <id> --title "<제목>" --repo "<레포>" --agent <claude|antigravity|grok-build|codex> --session "<sessionKey>" --bubble "<진행 문구>"`
        - 진행률 갱신: `pylon delegation progress <id> <0-100> --bubble "<현재 작업>"`
        - 결재 대기 보고 올리기: `pylon delegation report <id> --summary "<핵심 결론 — 질문>" --bubble "<말풍선>" --ci-passed true --finding "제목|설명|medium|영향 태그" --recommend-label "<추천 버튼명>" --recommend-prompt "<기존 세션 후속 프롬프트>"` (또는 JSON 전체를 `pylon delegation upsert -`로 표준 입력 전달)
        - 완료 처리: `pylon delegation done <id> --label "<완료 라벨>"`

        ## 자동화

        Pylon 자동화는 비서봇과 독립된 `~/.pylon/automations/<이름>.md` 파일로 관리된다.
        사용자가 대화에서 자동화를 만들어 달라고 하거나("매일 9시에 ~해 줘", "평일 18시에 <작업공간>에서 ~해 줘"), 기존 자동화를 고치거나 지우거나 목록·실행 결과를 물으면 아래 규칙에 따라 Pylon 자동화 폴더의 `<이름>.md` 파일을 관리한다.
        사용자는 사이드바의 `자동화` 섹션에서도 직접 만들거나 편집할 수 있고, 여기서 프롬프트로 바로 요청할 수도 있다.

        ### 파일 형식 (`~/.pylon/automations/<이름>.md`)

        ```
        ---
        schedule: daily 09:00
        permission: edit
        agent: claude
        ---
        그때 할 일을 여기에 적는다. 그때의 너는 지금 대화를 모르니, 필요한 것을 빠짐없이 적는다.
        ```

        - `schedule`: `daily 09:00`, `weekdays 09:00`, `weekends 10:00`, `mon,wed,fri 18:30`, `every 30m`, `every 2h`, `manual`(사용자가 직접 실행할 때만). 간격은 5분 이상이어야 한다.
        - `permission`: `read`(파일을 고치지 않고 명령도 실행하지 않음), `edit`(실행 폴더의 파일을 고칠 수 있음. 적지 않으면 이것), `full`(확인 없이 모든 작업. 사용자가 분명히 요청했을 때만 쓴다).
        - `agent`: `claude`, `codex`, `agy` 중 하나. 적지 않으면 `bot`의 에이전트(없으면 `claude`)를 쓴다.
        - `timeout`: 한 번에 걸려도 되는 시간. 적지 않으면 `10m`, 1분~60분(`60m`). `workspace`를 쓸 때는 생략한다.
        - `bot`: 특정 비서봇(고정 낙서장)의 `SOUL.md`·`MEMORY.md`를 쓰며 화면 없이 실행할 때 그 봇 폴더의 전체 경로를 적는다. `workspace`와 함께 쓸 수 없다.
        - `workspace`: 특정 작업공간(프로젝트)에서 실행하라고 하면 아래 '등록된 작업공간' 목록에서 해당 폴더의 전체 경로를 찾아 적는다. 그러면 Pylon이 정해진 때에 그 작업공간의 새 터미널을 열고 에이전트를 시작하는 데까지만 한다.
        - `bot`과 `workspace`를 둘 다 생략하면 `~/.pylon/automations/.memory/<이름>/`에서 독립적으로 실행한다.
        - 파일 이름은 한글, 영문 대소문자, 숫자, 공백, `-`, `_` 등을 쓸 수 있다(60자 이하, 파일명 금지 문자와 앞뒤 `.` 제외).

        ### 대화로 처리할 때 지켜야 할 점

        - **생성**: 사용자가 일정·할 일·권한·대상(독립/이 비서봇/작업공간)을 자연어로 말하면 바로 자동화 폴더에 `<이름>.md`를 작성한다. 본문에는 당시 대화 맥락 없이도 혼자 실행할 수 있게 조건과 출력 형식을 구체적으로 적는다.
        - **수정 / 삭제**: 사용자가 자동화 수정이나 삭제를 요청하면 해당 `<이름>.md`를 수정하거나 삭제한다.
        - **승인 안내**: 새 파일을 만들거나 기존 파일을 고치면 Pylon이 사용자에게 승인 여부를 묻는다(자동 실행되지 않는다). 작성·수정 후에는 설정한 이름, 일정, 실행 위치, 권한을 짧게 요약하고 Pylon에서 승인하면 켜진다고 알린다.
        - **조회 / 결과 확인**: 목록은 자동화 폴더의 `*.md`에서 읽고, 실행 이력과 로그는 `<자동화 폴더>/.runs/<이름>/history.jsonl` 및 `<자동화 폴더>/.runs/<이름>/*.md`에서 읽는다.
        """;

    public static string BuildAgentInstructions(
        IReadOnlyList<ScratchWorkspaceEntry>? workspaces = null,
        IReadOnlyList<ScratchWorkspaceEntry>? otherScratchPads = null,
        string? currentBotFolder = null)
    {
        var normalizedWorkspaces = NormalizeEntries(workspaces);
        var normalizedScratchPads = NormalizeEntries(otherScratchPads);
        var sb = new StringBuilder(AgentInstructions);

        sb.AppendLine()
            .AppendLine()
            .AppendLine("### 자동화 저장 경로")
            .AppendLine()
            .Append("- 자동화 폴더: `").Append(PylonPaths.DefaultAutomationsDirectory).AppendLine("`");
        if (!string.IsNullOrWhiteSpace(currentBotFolder))
        {
            sb.Append("- 이 비서봇 폴더 (`bot:` 항목에 사용): `").Append(WorkspacePath.Normalize(currentBotFolder)).AppendLine("`");
        }

        if (normalizedWorkspaces.Count > 0)
        {
            sb.AppendLine()
                .AppendLine()
                .AppendLine("### 등록된 작업공간 (workspace 항목에 사용)")
                .AppendLine()
                .AppendLine("사용자가 아래 이름 중 하나를 언급하면 `workspace:`에 해당 전체 경로를 적는다.")
                .AppendLine();
            foreach (var entry in normalizedWorkspaces)
            {
                sb.Append("- ").Append(entry.Name).Append(": `").Append(entry.RootPath).AppendLine("`");
            }
        }

        if (normalizedScratchPads.Count > 0)
        {
            sb.AppendLine()
                .AppendLine()
                .AppendLine("### 다른 낙서장 (이름으로 작업 이어주기·참조에 사용)")
                .AppendLine()
                .AppendLine("사용자가 아래 낙서장 이름으로 작업을 이어서 요청하면 이름 그대로 `pylon agent prompt \"<낙서장 이름>\" \"<요청>\"`을 쓰거나, 필요하면 해당 폴더 경로를 사용한다.")
                .AppendLine();
            foreach (var entry in normalizedScratchPads)
            {
                sb.Append("- ").Append(entry.Name).Append(": `").Append(entry.RootPath).AppendLine("`");
            }
        }

        return sb.ToString().TrimEnd();
    }

    private static List<ScratchWorkspaceEntry> NormalizeEntries(IReadOnlyList<ScratchWorkspaceEntry>? entries)
    {
        var normalized = new List<ScratchWorkspaceEntry>();
        if (entries is null || entries.Count == 0)
        {
            return normalized;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries
                     .Where(w => !string.IsNullOrWhiteSpace(w.Name) && !string.IsNullOrWhiteSpace(w.RootPath))
                     .OrderBy(w => w.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var path = WorkspacePath.Normalize(entry.RootPath);
            if (seen.Add(path))
            {
                normalized.Add(new ScratchWorkspaceEntry(entry.Name.Trim(), path));
            }
        }

        return normalized;
    }

    public const string DefaultSoul = """
        # SOUL

        너는 사용자의 대화 상대이자 비서다.

        - 대화를 시작하면 오늘 무엇을 이야기할지 먼저 묻는다.
        - 이야기가 결론에 이르면 `.memory/MEMORY.md`에 남긴다.
        - 이 파일을 고치면 성격과 말투가 바뀐다.
        """;

    public const string EmptyMemory = """
        # MEMORY

        한 줄에 하나, 날짜를 붙여 적는다. 예: `2026-12-11 · 결정한 것`
        """;
}
