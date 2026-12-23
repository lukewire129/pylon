# 프로젝트 구조

Pylon은 WPF + WebView2 기반의 멀티 프로젝트 Git Worktree · 에이전트 세션 오케스트레이션 데스크톱 워크벤치입니다.

| 프로젝트 | 역할 |
| --- | --- |
| `src/Pylon.Core` | 도메인 모델과 서비스, UI 비의존 ViewModel 계층 |
| `src/Pylon` | WPF 데스크톱 앱 |
| `src/Pylon.Cli` | `pylon` CLI · 터미널 TUI · 터미널 데몬 실행 |
| `tests/Pylon.Tests` | 단위 테스트 |

## src/Pylon.Core

- **도메인 모델**: 작업(Work), 프로젝트, 워크트리, 봇, 워크플로우, 훅/컨텍스트 DTO
- **서비스**: Git/Worktree, 파일시스템, DiffPlex, Markdig, 터미널 데몬(ConPTY 세션 호스트)과 그 클라이언트
- **경로 규칙**: Pylon 경로·폴더명 규칙(`PylonPaths`) — [데이터 폴더 구조](data-layout.md)
- **크로스-에이전트 컨텍스트 공유**: `WorktreeContextService` — [에이전트 훅](agent-hooks.md)
- **훅 인스톨러**: `PylonPluginInstallerService`
- **로컬 HTTP API**: 경량 Kestrel, `127.0.0.1:0` 바인딩 + `X-Pylon-Token` 헤더 검증
- **훅 파이프**: 에이전트 훅은 Named Pipe `pylon-hooks`(NDJSON)로 앱의 `PylonHookPipeService`가 받음. 앱이 꺼져 있으면 데몬이 버퍼링 — [터미널 데몬](#터미널-데몬)
- **ViewModel 계층**: UI에 의존하지 않음

## src/Pylon

- `Microsoft.Extensions.Hosting` DI
- UI: `WPF-UI`, `WebView2`, `AvalonEdit`
- 오프라인 작업 그래프, xterm.js 터미널 화면 (ConPTY는 앱이 아니라 데몬이 소유, 터미널 탭은 데몬 세션에 attach)

## src/Pylon.Cli

- 인자 없이 `pylon` 실행 시 터미널 워크스페이스 **TUI** (`PylonTuiApp`). 데스크톱 앱과 같은 `~/.pylon/` 상태와 터미널 데몬을 공유
- `pylon install claude | codex | agy | all`, `pylon status`, `pylon uninstall <target>` — [에이전트 훅](agent-hooks.md)
- `pylon --daemon [start|status|list|stop|attach]`: 터미널 데몬 실행·관리, 실행 중인 세션 미러링
- `pylon agent list | read | prompt | run | wait`: 데몬 세션을 attach 없이 읽고 입력
- `pylon card open`: 실행 중인 화면(TUI·데스크톱)에 카드 열기

## 터미널 데몬

터미널 세션은 UI 프로세스가 아니라 별도 **데몬 프로세스**가 ConPTY로 들고 있습니다. 그래서 데스크톱 앱이나 TUI를 꺼도 셸과 에이전트는 계속 실행되고, 나중에 같은 세션에 다시 attach할 수 있습니다.

```mermaid
flowchart LR
    GUI[Pylon 데스크톱 앱] -- "Named Pipe pylon-pty-daemon" --> D
    TUI[pylon TUI] -- "Named Pipe pylon-pty-daemon" --> D
    CLI[pylon agent / --daemon] -- "read · send · list" --> D
    D["터미널 데몬 (프로세스 1개)"] --> S1[세션 A: ConPTY + 셸]
    D --> S2[세션 B: ConPTY + 셸]
```

- **프로세스**: `PylonTerminalDaemonServer`(`src/Pylon.Core/Services/PylonTerminalDaemon.cs`). Windows 로그인 세션당 하나만 뜨며(`Local\` OS 뮤텍스로 단일 인스턴스 보장), 터미널마다 데몬이 따로 뜨지 않고 **터미널 하나 = 데몬 안의 세션 하나**(세션마다 ConPTY `PowerShellSession` 하나)입니다.
- **실행**: `pylon.exe --daemon`(데스크톱 앱 `Pylon.exe --daemon`도 동일). 클라이언트가 ping으로 확인한 뒤 없으면 `DaemonPowerShellSessionFactory`가 숨김 프로세스로 띄웁니다. 데몬을 쓸 수 없으면(`--no-daemon` 포함) 앱 안의 `PowerShellSession`으로 대체됩니다.
- **프로토콜**: Named Pipe `pylon-pty-daemon` 위의 NDJSON(버전 1.1). 주요 명령은 `attach_or_create`(세션 키로 attach, 없으면 생성), `input`, `resize`, `detach`, `kill`과, attach 없이 쓰는 `read`, `send`, `list`, `ping`, `stop`입니다.
- **재연결**: UI가 종료되면 detach만 하고 세션은 유지됩니다. 같은 세션 키로 다시 `attach_or_create`하면 `Reattached`와 함께 최근 출력(replay 버퍼)을 받습니다. 터미널 탭을 직접 닫으면 세션을 kill합니다. 다만 다른 화면(TUI 등)이 같은 세션을 보고 있으면 detach만 합니다.
- **멀티 클라이언트**: GUI와 TUI가 같은 세션을 동시에 미러링하며, ConPTY는 attach된 화면 중 가장 작은 크기에 맞춥니다.
- **자동 종료**: 세션이 하나도 없으면 30초 뒤, 세션은 있어도 attach한 클라이언트와 실행 중인 에이전트가 없으면 마지막 활동 설정 시간 뒤에 스스로 종료합니다. 켜진 자동화가 있거나 로그인 상주가 켜져 있으면 코어는 유지됩니다.
- **봇 자동화**: 스케줄 실행의 단일 소유자는 이 데몬입니다. GUI·TUI는 `automation_status`로 실행 여부와 승인 대기만 읽습니다.
- **훅 버퍼**: 앱이 꺼진 동안 들어온 에이전트 훅은 데몬이 보관(`hook_enqueue`, 최대 500개)하고, 앱이 시작되면 `hook_drain`으로 가져갑니다.
- **화면 파이프**: TUI는 `pylon card open`을 받기 위해 `PylonFrontendPipeServer`를 열고 `~/.pylon/frontends/`에 자신을 등록합니다.

## tests/Pylon.Tests

- 전역 작업 스코프, 5종 워크스페이스 탭
- 작업 폴더 규칙, `~/.pylon/works/` 경로
- `pylon install` 훅 인스톨러
- 크로스-에이전트 컨텍스트 핸드오프, 로컬 API
