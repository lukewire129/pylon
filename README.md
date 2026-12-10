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
├── state.json                       # 앱 상태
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

## 플러그인 경계 규칙 (`~/.grove/plugins/`)

플러그인은 별도 Node 프로세스이고, Grove 본체와는 느슨하게만 연결됩니다.

- **플러그인은 읽고, 가져오고, 제안만 한다.** 외부 레포 감시, 데이터 수집, 카드로 보여 줄 내용 만들기, "이걸 시작해 달라"는 요청 보내기까지가 플러그인의 일입니다.
- **시스템에 직접 영향을 주는 일은 Grove가 한다.** 워크트리 생성·삭제, git fetch/checkout, 에이전트 실행, 터미널 입력, 사용자 파일 쓰기, 승인·머지 같은 일은 플러그인이 직접 하지 않고 Grove의 좁고 검증된 기능(프로젝트 매칭, 미리보기·사용자 확인, 실패 시 롤백 포함)을 통해서만 합니다.
- **기존 코드는 플러그인을 호출하지 않는다.** 플러그인 모듈이 기존 이벤트를 구독하는 방향만 허용합니다. 플러그인 모듈이 통째로 고장 나도 기존 동작은 그대로여야 합니다.
- **플러그인 UI는 독립 창에서만 보여 준다.** 기존 화면(Inspector, 워크스페이스 탭 등)에 끼워 넣지 않습니다.
- **외부 텍스트는 신뢰하지 않는다.** 이슈·PR 본문 등은 에이전트에게 넘기기 전에 사용자가 미리보기로 확인하고, 자동 시작은 하지 않습니다.
- **Grove 토큰은 카드(웹 콘텐츠)에 노출하지 않는다.** Grove 기능 호출은 플러그인 프로세스만 합니다.
- 플러그인은 `run.command`가 `node`인 것만 지원하며, 실행 스크립트는 플러그인 폴더 안에 있어야 합니다. Node 22 이상이 없으면 켤 수 없습니다.

### 플러그인 설정·카드 계약

- **설정**: `plugin.json`의 `config`(string/number/select/lines)로 입력 항목을 선언하면 Grove가 관리 창에 폼을 그리고, 저장하면 `~/.grove/plugin-data/<id>/config.json`에 쓴 뒤 플러그인을 재시작합니다.
- **필요 도구**: `requires.tools`는 `gh`, `glab`만 허용하며, `when`으로 선택한 호스트에 따라 필요 여부가 정해집니다. Grove는 설치와 `auth status` 로그인만 확인합니다.
- **데이터**: 플러그인은 결과를 `~/.grove/plugin-data/<id>/items.json`에 씁니다. 카드 창은 이 파일을 읽어 WebView2로 전달하고, 카드 페이지(`card.entry`)는 `window.grove.onData / open` 두 가지만 쓸 수 있습니다(외부 네트워크 차단).
- **내장 플러그인**: `repo-watch`(GitHub/GitLab 열린 이슈·PR/MR 감시). 순수 함수 테스트는 `node --test tests/Plugins`.
