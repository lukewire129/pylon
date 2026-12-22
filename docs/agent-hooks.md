# 에이전트 플러그인(훅) 설치

Claude Code, Codex CLI, Antigravity CLI, Grok Build CLI에 Pylon 훅을 설치합니다.

```powershell
# 설치
dotnet run --project src/Pylon.Cli -- install all
dotnet run --project src/Pylon.Cli -- install claude
dotnet run --project src/Pylon.Cli -- install codex
dotnet run --project src/Pylon.Cli -- install agy
dotnet run --project src/Pylon.Cli -- install grok

# 상태 확인 및 제거
dotnet run --project src/Pylon.Cli -- status
dotnet run --project src/Pylon.Cli -- uninstall all
```

## 토큰 0 상태/세션 추적

Pylon 터미널 세션에서 실행된 에이전트의 `session_id`, `transcript_path`, 실시간 상태(`Running` / `Waiting` / `Completed`)를 훅 Named Pipe(`pylon-hooks`)로 자동 보고합니다.

## 훅 이벤트

훅 스크립트(`~/.pylon/hooks/pylon-hook.ps1`)는 에이전트의 훅을 아래 이벤트 이름으로 바꿔 Pylon에 보냅니다. 앱이 켜져 있으면 앱의 파이프로, 꺼져 있으면 터미널 데몬으로 같은 내용을 보내고, 둘 다 같은 규칙(`AgentRunRules`)으로 실행 상태를 바꿉니다.

| 에이전트 | 훅 | 이벤트 | 실행 상태 |
| --- | --- | --- | --- |
| Claude Code | `SessionStart` | `session_start` | 진행 중이던 차례는 그대로, 아니면 `Idle` |
| Claude Code | `UserPromptSubmit` | `prompt_submit` | `Running` |
| Claude Code | `Notification` | 알림 종류에 따라 정해짐 (아래 표) | |
| Claude Code | `PostToolUse` / `PostToolUseFailure` (`async`) | `tool_resume` | `Waiting`일 때만 `Running`으로 복귀 (그 밖에는 무시) |
| Claude Code | `Stop` | `stop` | `Completed` |
| Codex CLI | `notify` | `turn_complete` | `Completed` |
| Antigravity CLI | `SessionStart` / `PreInvocation` / `Stop` | `session_start` / `prompt_submit` / `stop` (`ERROR` → `failed`, `USER_CANCELED` → `cancelled`) | 작업 중 / 완료 / 실패 / 취소 시 `Idle` |
| Grok Build CLI (`~/.grok/hooks/pylon.json`) | `SessionStart` / `UserPromptSubmit` / `Notification` / `PostToolUse`·`PostToolUseFailure` / `Stop` / `StopFailure` / `StopCancelled` / `SessionEnd` | `session_start` / `prompt_submit` / `blocked`·`idle_prompt` / `tool_resume` / `stop` / `failed` / `cancelled` / `session_end` | Claude와 동일한 상태 + 실패·취소·종료 반영 (서브에이전트 및 Claude 호환 중복 호출 자동 제외) |

Claude Code는 `Notification` 훅 입력의 `notification_type`으로 어떤 알림인지 알려 줍니다. 훅 스크립트는 그 값으로 이벤트 이름을 정합니다. 알림 문구(`message`)로 짐작하지 않습니다.

| `notification_type` | 이벤트 | 실행 상태 |
| --- | --- | --- |
| `permission_prompt` (도구 사용 허락 요청. 허락 창이 뜨고 약 6초 동안 입력이 없을 때 옵니다) | `blocked` | `Waiting`. 입력 대기 큐에는 권한 대기로 나옵니다. |
| `elicitation_dialog` 또는 값이 없음(이 필드를 보내지 않는 Claude Code 버전) | `notification` | `Waiting`. 입력 대기 큐에는 입력 대기로 나옵니다. |
| `idle_prompt` (차례를 마친 뒤 약 1분 동안 입력이 없음) | `idle_prompt` | 단순 유휴 알림이므로 `Waiting`으로 바꾸지 않습니다. `stop`이 누락돼 `Running`에 멈춘 경우만 `Idle`로 정리합니다. |
| 그 밖의 정보성 알림 (`auth_success` 등) | 전송 안 함 | 상태 변화 없음 |

- 끝난 실행은 열어 볼 때까지 아직 보지 않은 것으로 남습니다(사이드바의 검토 요청, 입력 대기 큐의 완료·미확인). `idle_prompt`는 열어 보기 전이든 후든 `Waiting`으로 바꾸지 않습니다.
- `PostToolUse` / `PostToolUseFailure`는 `async: true`로 등록해 도구 호출을 지연시키지 않으며, `Waiting` 상태일 때만 `Running`으로 되돌려 권한 승인 직후 상태가 풀리게 합니다.
- 훅 스크립트 파일과 이미 Pylon 훅이 설치된 에이전트의 훅 설정은 앱 업데이트 직후 및 GUI·TUI 시작 시 자동으로 최신 상태로 갱신됩니다(미설치 에이전트는 건드리지 않습니다).

## Chat 모드 상태 반영과 지원 표

터미널 모드는 훅 스크립트, Chat 모드는 CLI 스트림 번역기(`ChatRunStateTranslator`)를 거쳐 모두 같은 `AgentRunRules` 입구로 실행 상태를 반영합니다. Chat 자식 프로세스는 부모의 `PYLON_*` 훅 환경변수를 제거해 터미널 훅과 상태가 섞이지 않게 합니다.

에이전트와 모드별로 알 수 있는 상태 신호는 `AgentStatusCapabilities`에 고정되어 있으며, 알려 줄 수 없는 신호는 추측하지 않고 `알 수 없음`으로 다룹니다.

| 에이전트 | 모드 | 작업 중 | 승인 대기 | 입력 대기 | 완료 | 실패 | 종료 |
| --- | --- | --- | --- | --- | --- | --- | --- |
| Claude Code | 터미널 | 지원 | 지원 | 지원 | 지원 | 알 수 없음 | 지원 |
| Claude Code | Chat | 지원 | 지원 | 알 수 없음 | 지원 | 지원 | 지원 |
| Antigravity | 터미널 | 지원 | 알 수 없음 | 알 수 없음 | 지원 | 지원 | 지원 |
| Antigravity | Chat | 지원 | 알 수 없음 | 알 수 없음 | 지원 | 지원 | 지원 |
| Grok | 터미널 | 지원 | 지원 | 알 수 없음 | 지원 | 지원 | 지원 |
| Grok | Chat | 지원 | 알 수 없음 | 알 수 없음 | 지원 | 지원 | 지원 |
| Codex | 터미널 | 알 수 없음 | 알 수 없음 | 알 수 없음 | 지원 | 알 수 없음 | 지원 |
| Codex | Chat | 알 수 없음 | 알 수 없음 | 알 수 없음 | 알 수 없음 | 알 수 없음 | 알 수 없음 |

## 크로스-에이전트 컨텍스트 이어받기

- `--resume` 시에는 추가 토큰 없이 네이티브 세션을 복구합니다.
- 같은 워크트리에서 새 세션이나 다른 에이전트(`claude` → `codex`/`agy`)를 열 때, 직전 에이전트의 로컬 transcript 핵심 요약을 `SessionStart`에 자동 연결합니다.
- 스냅샷은 `~/.pylon/contexts/<worktree-id>.md`에 저장됩니다 — [데이터 폴더 구조](data-layout.md)
