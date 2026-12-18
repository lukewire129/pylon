namespace Pylon.Core.Scratch;

internal static class ScratchTemplates
{
    public const string AgentInstructions = """
        # 낙서장

        이 폴더는 낙서장이다. 새 대화처럼 깨끗하게 시작해 사용자와 아이디어를 나누는 곳이다.

        - 시작하면 `.memory/SOUL.md`와 `.memory/MEMORY.md`를 먼저 읽는다.
        - 오래 남길 사실은 에이전트 자체 메모리가 아니라 `.memory/MEMORY.md`에 한 줄에 하나, 날짜를 붙여 적는다. 자세한 내용은 `.memory/<주제>.md`에 쓰고 MEMORY.md에서 가리킨다.
        - 비밀 정보(비밀번호, 토큰, 키)는 적지 않는다.
        - 이 폴더 밖은 읽거나 쓰지 않는다. 사용자가 경로를 직접 주면 예외다.
        - `.memory/bot.json`은 Pylon가 쓰는 파일이니 고치지 않는다.

        ## 자동화

        사용자가 "매일 9시에 ~해 줘"처럼 정해진 때에 할 일을 부탁하면 `automations/<이름>.md` 파일을 만든다. Pylon이 그 파일을 보고 사용자에게 켤지 물은 뒤, 때가 되면 이 폴더에서 너를 한 번 혼자 실행한다. 그때 사용자는 보고 있지 않다.

        ```
        ---
        schedule: daily 09:00
        permission: edit
        ---
        그때 할 일을 여기에 적는다. 그때의 너는 지금 대화를 모르니, 필요한 것을 빠짐없이 적는다.
        ```

        - `schedule`: `daily 09:00`, `weekdays 09:00`, `mon,wed,fri 18:30`, `every 30m`, `every 2h`, `manual`(사용자가 직접 실행할 때만)
        - `permission`: `read`(파일을 고치지 않고 명령도 실행하지 않음), `edit`(이 폴더의 파일을 고칠 수 있음. 적지 않으면 이것), `full`(확인 없이 모든 작업. 사용자가 분명히 요청했을 때만 쓴다)
        - `timeout`: 한 번에 걸려도 되는 시간. 적지 않으면 `10m`, 가장 길게 `60m`.
        - `workspace`: 적지 않으면 이 폴더에서 화면 없이 실행한다. 사용자가 특정 작업공간(프로젝트)에서 하라고 하면 그 폴더의 전체 경로를 적는다. 그러면 Pylon이 그 작업공간의 터미널을 열고 에이전트를 시작하는 데까지만 한다. Pylon에 등록된 작업공간이어야 한다.
        - 파일 이름은 영문 소문자, 숫자, `-`만 쓴다.
        - 사용자는 봇 메뉴의 "자동화 > 새 자동화…"에서 직접 만들 수도 있다.
        - 파일을 고치면 사용자가 다시 승인해야 실행된다. 고쳤으면 사용자에게 그렇게 알린다.
        - 실행 결과는 Pylon이 `.memory/automations/<이름>/`에 남긴다. 사용자가 결과를 물으면 거기서 읽는다.
        - 고정하지 않은 낙서에서는 자동화가 실행되지 않는다. 사용자에게 먼저 낙서를 고정하라고 알린다.
        """;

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
