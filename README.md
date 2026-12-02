# AgentIde

WPF + WebView2 기반 멀티 봇 · Git Worktree 오케스트레이션 Agent IDE 1차 실행 가능 프로토타입(MVP).

## 프로젝트 구조

- `src/AgentIde.Core`: 도메인 모델(Ticket, Bot, Project, Worktree, Subtask, GraphNode/Edge, A2AEvent), Git/Worktree·파일시스템·DiffPlex·Markdig·PowerShell 세션 서비스, 경량 Kestrel 로컬 HTTP API 백그라운드 서비스(`127.0.0.1:0` + 랜덤 세션 토큰), UI 비의존 ViewModel 계층(`CommunityToolkit.Mvvm`).
- `src/AgentIde.App`: WPF 데스크톱 앱(`Microsoft.Extensions.Hosting` DI, `WPF-UI`, `WebView2`, `AvalonEdit`, `DataTemplate` ViewModel-First 바인딩, 100% 오프라인 신경망 티켓 그래프).
- `tests/AgentIde.Tests`: 전역 티켓 스코프 전환, 5종 워크스페이스 탭 생성/재사용/닫기, 티켓 그래프 브리지·승인 전환, Diff/Markdown/로컬 Kestrel API/PowerShell 세션/상태 마이그레이션 단위 테스트.

## 빌드 · 테스트 · 실행

```powershell
# 솔루션 빌드
dotnet build AgentIde.sln

# 단위 테스트 실행
dotnet test AgentIde.sln

# WPF 데스크톱 앱 실행
dotnet run --project src/AgentIde.App
```

## 주요 기능

- **상단 타이틀바 전역 티켓 스코프 ComboBox**: `전체` 선택 시 전체 봇 + 원본 프로젝트(워크트리 숨김) + 오른쪽 `티켓 현황` 리스트(`[티켓 현황 | 파일·Git]` 전환). 특정 `티켓` 선택 시 참여 봇 + 프로젝트별 다중 워크트리 트리 + 가운데 `티켓 그래프` 자동 오픈 + 오른쪽 워크트리 Git Diff·파일 트리 연동.
- **오프라인 WebView2 신경망 `티켓 그래프`**: 작업 시간 ↔ 연결 수 노드 크기 전환, 활성 A2A 시냅스 애니메이션 & `움직임 멈추기` 토글, 호버 스포트라이트, 드래그/줌/팬, 좌상단 승인 대기 배너 `[승인]` 버튼, 우상단 노드 상세 HUD에서 `에이전트 터미널 열기` / `PowerShell 열기` 양방향 브리지.
- **통합 멀티 탭 워크스페이스 (5종)**: `티켓 그래프`(WebView2), `터미널`(실제 PowerShell / 컨텍스트 환경변수가 주입된 에이전트 터미널), `코드 뷰어`(AvalonEdit), `마크다운`(Markdig → WebView2 오프라인 HTML), `Git Diff`(DiffPlex Unified / Side-by-Side 전환).
