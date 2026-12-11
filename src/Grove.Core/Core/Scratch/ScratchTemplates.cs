namespace Grove.Core.Core.Scratch;

internal static class ScratchTemplates
{
    public const string AgentInstructions = """
        # 낙서장

        이 폴더는 낙서장이다. 새 대화처럼 깨끗하게 시작해 사용자와 아이디어를 나누는 곳이다.

        - 시작하면 `.memory/SOUL.md`와 `.memory/MEMORY.md`를 먼저 읽는다.
        - 오래 남길 사실은 에이전트 자체 메모리가 아니라 `.memory/MEMORY.md`에 한 줄에 하나, 날짜를 붙여 적는다. 자세한 내용은 `.memory/<주제>.md`에 쓰고 MEMORY.md에서 가리킨다.
        - 비밀 정보(비밀번호, 토큰, 키)는 적지 않는다.
        - 이 폴더 밖은 읽거나 쓰지 않는다. 사용자가 경로를 직접 주면 예외다.
        - `.memory/conversation.md`와 `.memory/bot.json`은 Grove가 쓰는 파일이니 고치지 않는다.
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
