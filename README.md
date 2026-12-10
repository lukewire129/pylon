# Grove

WPF + WebView2 기반 멀티 프로젝트 Git Worktree · 에이전트 세션 오케스트레이션 데스크톱 워크벤치.

## 프로젝트 구조

- `src/Grove.Core`: 도메인 모델(작업/Work, 프로젝트, 워크트리, 봇, 워크플로우, 훅/컨텍스트 DTO), Git/Worktree·파일시스템·DiffPlex·Markdig·PowerShell ConPTY 세션 서비스, Grove 경로·폴더명 규칙(`GrovePaths`), 워크트리 크로스-에이전트 컨텍스트 공유(`WorktreeContextService`), 에이전트 훅 인스톨러(`GrovePluginInstallerService`), 경량 Kestrel 로컬 HTTP API(`127.0.0.1:0` + `X-Grove-Token`), UI 비의존 ViewModel 계층.
- `src/Grove`: WPF 데스크톱 앱(`Microsoft.Extensions.Hosting` DI, `WPF-UI`, `WebView2`, `AvalonEdit`, 오프라인 작업 그래프 및 xterm.js ConPTY 터미널).
- `src/Grove.Cli`: `grove` CLI (`grove install claude | codex | agy | all`, `grove status`, `grove uninstall <target>`).
- `tests/Grove.Tests`: 전역 작업 스코프, 5종 워크스페이스 탭, 작업 폴더 규칙, `~/.grove/works/` 경로, `grove install` 훅 인스톨러, 크로스-에이전트 컨텍스트 핸드오프 및 로컬 API 단위 테스트.

## 데이터 · 워크트리 폴더 구조 (`~/.grove/`)

```text
C:\Users\<사용자>\.grove\
├── state.json                       # 앱 상태 (기존 ~/.agentide/state.json 자동 폴백 로드)
├── bots\                            # 봇 하네스 문서
├── hooks\grove-hook.ps1             # 에이전트 훅 릴레이 스크립트
├── contexts\<worktree-id>.md        # 워크트리별 크로스-에이전트 컨텍스트 스냅샷
└── works\<작업폴더>\<프로젝트>\<워크트리>\
```

- **작업 폴더명 규칙**: 영문(`a-z`, `A-Z`), 숫자(`0-9`), `-`, `_`만 허용 (한글·공백·특수문자·Windows 예약어 차단). 비워두면 `yyyyMMddHHmmssfff` (년월일시분초밀리초 3자리)로 자동 생성됩니다.

## 에이전트 플러그인(훅) 설치

```powershell
# 설치 (Claude Code, Codex CLI, Antigravity CLI)
dotnet run --project src/Grove.Cli -- install all
dotnet run --project src/Grove.Cli -- install claude
dotnet run --project src/Grove.Cli -- install codex
dotnet run --project src/Grove.Cli -- install agy

# 상태 확인 및 제거
dotnet run --project src/Grove.Cli -- status
dotnet run --project src/Grove.Cli -- uninstall all
```

- **토큰 0 상태/세션 추적**: Grove 터미널 세션(`GROVE_API_URL`, `GROVE_API_TOKEN`)에서 실행된 에이전트의 `session_id`, `transcript_path`, 실시간 상태(`Running` / `Waiting` / `Completed`)를 `/api/hooks/agent`로 자동 보고합니다.
- **크로스-에이전트 컨텍스트 이어받기**: `--resume` 시에는 추가 토큰 없이 네이티브 세션을 복구하고, 같은 워크트리에서 새 세션이나 다른 에이전트(`claude` → `codex`/`agy`)를 열 때 직전 에이전트의 로컬 transcript 핵심 요약을 `SessionStart`에 자동 연결합니다.

## 빌드 · 테스트 · 실행

```powershell
# 솔루션 빌드
dotnet build Grove.sln

# 단위 테스트 실행
dotnet test Grove.sln

# WPF 데스크톱 앱 실행
dotnet run --project src/Grove
```
