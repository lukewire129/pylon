# 에이전트 플러그인(훅) 설치

Claude Code, Codex CLI, Antigravity CLI에 Pylon 훅을 설치합니다.

```powershell
# 설치
dotnet run --project src/Pylon.Cli -- install all
dotnet run --project src/Pylon.Cli -- install claude
dotnet run --project src/Pylon.Cli -- install codex
dotnet run --project src/Pylon.Cli -- install agy

# 상태 확인 및 제거
dotnet run --project src/Pylon.Cli -- status
dotnet run --project src/Pylon.Cli -- uninstall all
```

## 토큰 0 상태/세션 추적

Pylon 터미널 세션(`PYLON_API_URL`, `PYLON_API_TOKEN`)에서 실행된 에이전트의 `session_id`, `transcript_path`, 실시간 상태(`Running` / `Waiting` / `Completed`)를 `/api/hooks/agent`로 자동 보고합니다.

## 크로스-에이전트 컨텍스트 이어받기

- `--resume` 시에는 추가 토큰 없이 네이티브 세션을 복구합니다.
- 같은 워크트리에서 새 세션이나 다른 에이전트(`claude` → `codex`/`agy`)를 열 때, 직전 에이전트의 로컬 transcript 핵심 요약을 `SessionStart`에 자동 연결합니다.
- 스냅샷은 `~/.pylon/contexts/<worktree-id>.md`에 저장됩니다 — [데이터 폴더 구조](data-layout.md)
