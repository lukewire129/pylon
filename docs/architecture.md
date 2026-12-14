# 프로젝트 구조

Pylon은 WPF + WebView2 기반의 멀티 프로젝트 Git Worktree · 에이전트 세션 오케스트레이션 데스크톱 워크벤치입니다.

| 프로젝트 | 역할 |
| --- | --- |
| `src/Pylon.Core` | 도메인 모델과 서비스, UI 비의존 ViewModel 계층 |
| `src/Pylon` | WPF 데스크톱 앱 |
| `src/Pylon.Cli` | `pylon` CLI |
| `tests/Pylon.Tests` | 단위 테스트 |

## src/Pylon.Core

- **도메인 모델**: 작업(Work), 프로젝트, 워크트리, 봇, 워크플로우, 훅/컨텍스트 DTO
- **서비스**: Git/Worktree, 파일시스템, DiffPlex, Markdig, PowerShell ConPTY 세션
- **경로 규칙**: Pylon 경로·폴더명 규칙(`PylonPaths`) — [데이터 폴더 구조](data-layout.md)
- **크로스-에이전트 컨텍스트 공유**: `WorktreeContextService` — [에이전트 훅](agent-hooks.md)
- **훅 인스톨러**: `PylonPluginInstallerService`
- **로컬 HTTP API**: 경량 Kestrel, `127.0.0.1:0` 바인딩 + `X-Pylon-Token` 헤더 검증
- **ViewModel 계층**: UI에 의존하지 않음

## src/Pylon

- `Microsoft.Extensions.Hosting` DI
- UI: `WPF-UI`, `WebView2`, `AvalonEdit`
- 오프라인 작업 그래프, xterm.js ConPTY 터미널

## src/Pylon.Cli

`pylon install claude | codex | agy | all`, `pylon status`, `pylon uninstall <target>` — [에이전트 훅](agent-hooks.md)

## tests/Pylon.Tests

- 전역 작업 스코프, 5종 워크스페이스 탭
- 작업 폴더 규칙, `~/.pylon/works/` 경로
- `pylon install` 훅 인스톨러
- 크로스-에이전트 컨텍스트 핸드오프, 로컬 API
