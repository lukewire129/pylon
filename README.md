<p align="center">
  <img src="docs/assets/pylon-logo.png" alt="Pylon logo" width="120">
</p>

<h1 align="center">Pylon</h1>

<p align="center">
<b>멀티 프로젝트 Git Worktree · AI 에이전트 세션 오케스트레이션 워크벤치 (Windows GUI + TUI)</b>
</p>

<p align="center">
  <a href="https://github.com/lukewire129/pylon/releases"><img src="https://img.shields.io/github/v/release/lukewire129/pylon" alt="Release"></a>
  <a href="https://github.com/lukewire129/pylon/actions/workflows/ci.yml"><img src="https://github.com/lukewire129/pylon/actions/workflows/ci.yml/badge.svg" alt="CI"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-blue.svg" alt="License: MIT"></a>
  <img src="https://img.shields.io/badge/platform-Windows-0078D6" alt="Platform">
  <img src="https://img.shields.io/badge/.NET-10-512BD4" alt=".NET 10">
</p>

여러 저장소와 Git Worktree에서 동시에 돌아가는 AI 코딩 에이전트(Claude Code, Codex, Antigravity 등)를 한 화면에서 추적·제어하고, 데스크톱 GUI와 터미널 TUI를 오가며 작업을 이어갈 수 있습니다.

---

## 왜 Pylon인가

AI 코딩 에이전트를 여러 저장소·브랜치에서 동시에 돌리다 보면 이런 일이 생깁니다.

- 어느 터미널의 에이전트가 **아직 돌고 있고**, 어느 쪽이 **내 입력을 기다리는지** 알 수 없습니다.
- 브랜치마다 작업 폴더(Git Worktree)를 따로 만들고 오가는 일이 번거롭습니다.
- Claude Code, Codex, Antigravity가 각자 다른 곳에 세션을 남겨서 한눈에 보기 어렵습니다.

Pylon은 이 모두를 **한 화면**(GUI) 또는 **터미널 하나**(TUI)에 모아, 상태를 보고 바로 이어서 작업하게 해 줍니다.

---

## 실행 화면

| Desktop GUI (WPF + WebView2) | Terminal TUI (`pylon`) |
| :---: | :---: |
| <img src="docs/assets/pylon-gui.png" alt="Pylon Desktop GUI" width="480"> | <img src="docs/assets/pylon-tui.png" alt="Pylon Terminal TUI" width="480"> |
| 프로젝트·워크트리 트리, 에이전트 상태 보드, 분할 터미널, 파일/Git 인스펙터, 플러그인 패널 | 같은 작업공간·워크트리와 에이전트 상태(`RUN` / `WAIT`)를 키보드(`Ctrl+B`)로 전환 |

---

## 주요 기능

- **멀티 프로젝트 · Git Worktree 관리**: 여러 저장소와 브랜치별 워크트리를 그룹으로 묶고, 변경 파일·Diff·커밋 히스토리를 바로 확인합니다.
- **멀티 에이전트 세션 추적**: 훅(Hook) 연동을 통해 Claude, Codex, Antigravity 등의 실행 중(`RUN`) · 응답 대기(`WAIT`) 상태를 실시간으로 표시합니다.
- **GUI & TUI 공유 워크스페이스**: 데스크톱 앱과 `pylon` TUI가 동일한 `~/.pylon/` 상태와 터미널 데몬을 공유합니다.
- **유연한 타일 레이아웃**: 터미널·코드/마크다운 뷰어·Git Diff·Work Graph를 분할하거나 별도 창으로 팝아웃할 수 있습니다.
- **플러그인 생태계**: 입력 대기 큐, PR 신호등, 저장소 감시(`repo-watch`), 작업별 사용량, 지침·안전 점검 등 카드형 플러그인을 지원합니다.

---

## 요구 사항

| 항목 | 내용 |
| --- | --- |
| OS | Windows 10 / 11 (64비트) |
| 런타임 | 설치 파일에 포함 (소스 빌드 시 .NET 10 SDK) |
| WebView2 | Microsoft Edge WebView2 Runtime (Windows 11에는 기본 포함) |
| Git | Git for Windows (워크트리 기능에 필요) |
| 에이전트 | Claude Code, Codex CLI, Antigravity CLI 중 사용할 것 (선택) |

---

## 설치 후 처음 시작하기

### 1. 설치 (Windows)
[GitHub Releases](https://github.com/lukewire129/pylon/releases)에서 `Pylon-AllInOne-Setup-*.exe`를 내려받아 실행합니다.

- 설치 유형: **전체 설치**(데스크톱 앱 + CLI/TUI) 또는 **사용자 선택 설치**(둘 중 하나만)
- CLI를 설치하면 `pylon` 명령이 사용자 PATH에 등록됩니다. 설치 직후 **새 터미널**을 열어야 인식됩니다.
- 설치 마지막 화면의 "Pylon 데스크톱 앱 실행"을 체크하면 바로 앱이 열립니다.

### 2. 에이전트 훅 연결
Claude Code · Codex CLI · Antigravity CLI · Grok Build CLI의 실행 상태(`RUN` / `WAIT`)를 추적하려면 훅을 한 번 설치합니다.

```powershell
pylon install all     # 또는 claude / codex / agy / grok 개별 지정
pylon status          # 설치 상태 확인
```

### 3. 실행
- **GUI**: 시작 메뉴 또는 `%LOCALAPPDATA%\Pylon\current\Pylon.exe`
- **TUI**: 터미널에서 `pylon`

### 4. 첫 작업 공간 만들기
1. GUI에서 프로젝트(Git 저장소 폴더)를 추가하면 브랜치별 워크트리가 트리에 나타납니다.
2. 워크트리에서 터미널을 열고 `claude` · `codex` · `agy` · `grok` 를 실행합니다. Pylon 터미널에서 실행한 세션이 상태 보드에 표시됩니다.
3. GUI와 TUI는 같은 `~/.pylon/` 상태를 공유하므로 어느 쪽에서든 이어서 작업할 수 있습니다.

> 훅이나 데이터 위치 등 자세한 내용은 [에이전트 훅](docs/agent-hooks.md), [데이터 폴더 구조](docs/data-layout.md)를 참고하세요.

### 소스에서 빌드 및 실행 (.NET 10)

```powershell
dotnet build Pylon.sln
dotnet test Pylon.sln

dotnet run --project src/Pylon        # 데스크톱 GUI
dotnet run --project src/Pylon.Cli    # 터미널 TUI
dotnet run --project src/Pylon.Cli -- install all   # 에이전트 훅 설치
```

---

## 문제 해결

**설치했는데 `pylon` 명령을 찾을 수 없어요.**
설치가 사용자 PATH에 등록한 뒤에는 새 터미널을 열어야 합니다. 그래도 안 되면 CLI 설치 항목이 선택되었는지 확인하세요.

**에이전트 상태가 `RUN` / `WAIT`로 바뀌지 않아요.**
`pylon status`로 훅 설치 여부를 확인하고, 없으면 `pylon install all`을 실행하세요. 에이전트는 **Pylon 터미널 안에서** 실행해야 추적됩니다. 자세한 동작은 [에이전트 훅](docs/agent-hooks.md)을 참고하세요.

**GUI가 빈 화면으로 뜹니다.**
WebView2 Runtime이 없을 수 있습니다. [Microsoft에서 설치](https://developer.microsoft.com/microsoft-edge/webview2/)한 뒤 다시 실행하세요.

**상태·설정 파일은 어디에 있나요?**
`~/.pylon/` 아래에 있습니다. [데이터 폴더 구조](docs/data-layout.md)를 참고하세요.

---

## 플러그인 신뢰 모델

플러그인은 샌드박스 없는 별도 Node 프로세스로, 현재 사용자 권한으로 실행됩니다. 외부 저장소 플러그인을 설치하는 것은 그 코드를 내 코드와 같은 수준으로 신뢰한다는 뜻이므로, 설치 전에 출처와 코드를 확인하세요.

Pylon은 다음 최소선을 기술적으로 적용합니다.

- **설치·업데이트 전 신뢰 확인**: 카탈로그에서 설치·업데이트 시 출처와 사용자 권한 실행 경고를 확인합니다.
- **환경 변수 화이트리스트**: 부모 환경을 통째로 상속하지 않고 실행에 필요한 최소 변수만 전달하며, `PYLON_API_TOKEN`은 넘기지 않습니다.
- **로컬 API·파이프 제어 경로 차단**: 로컬 HTTP API는 읽기 전용이며, 훅 Named Pipe(`pylon-hooks`)는 에이전트 상태 보고 전용으로만 동작하고 워크트리 생성·삭제나 작업공간 추가 요청은 받지 않습니다. Named Pipe에는 현재 사용자와 `SYSTEM`만 접근할 수 있는 Windows SDDL 권한을 적용합니다.

OS 수준의 파일 읽기·명령 실행 격리는 아니므로, Pylon 본체 제어는 .NET 코어만 한다는 경계 원칙과 함께 외부 플러그인 출처 검토가 여전히 필요합니다.

---

## 문서

**Pylon 쓰기**

| 문서 | 내용 |
| --- | --- |
| [에이전트 훅](docs/agent-hooks.md) | `pylon install`, 세션 추적, 크로스-에이전트 컨텍스트 |
| [자동화](docs/bot-automation.md) | 독립·비서봇·작업공간 자동화 예약 실행 및 `pylon scratch` CLI |
| [데이터 · 워크트리 폴더 구조](docs/data-layout.md) | `~/.pylon/` 레이아웃, 작업 폴더명 규칙 |

**플러그인**

| 문서 | 내용 |
| --- | --- |
| [플러그인](docs/plugins/README.md) | **여기부터.** 설치와 사용, 경계 규칙, 어떤 문서를 볼지 안내 |
| [플러그인 만들기](docs/plugins/authoring.md) | 작은 예제부터 배포까지 순서대로 |
| [플러그인 API](docs/plugins/api.md) | 되는 기능과 안 되는 기능, 파일 · 메시지 · 알림 형식 찾아보기 |

**Pylon 고치기**

| 문서 | 내용 |
| --- | --- |
| [프로젝트 구조](docs/architecture.md) | Core / 앱 / CLI / 테스트 구성 |
| [빌드 · 테스트 · 실행](docs/development.md) | 개발 명령어 |

---

## 라이선스

[MIT](LICENSE) © 2026 lukewire129

### 서드파티 라이선스

| 패키지 | 라이선스 |
| --- | --- |
| [AvalonEdit](https://github.com/icsharpcode/AvalonEdit) | MIT |
| [WPF-UI](https://github.com/lepoco/wpfui) | MIT |
| [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet) | MIT |
| [Velopack](https://github.com/velopack/velopack) | MIT |
| Microsoft.Extensions.Hosting | MIT |
| [DiffPlex](https://github.com/mmanela/diffplex) | Apache-2.0 |
| [Markdig](https://github.com/xoofx/markdig) | BSD-2-Clause |
| Microsoft.Web.WebView2 | Microsoft WebView2 SDK 라이선스 |
