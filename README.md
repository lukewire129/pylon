# Pylon

**멀티 프로젝트 Git Worktree · AI 에이전트 세션 오케스트레이션 워크벤치 (Windows GUI + TUI)**

여러 저장소와 Git Worktree에서 동시에 돌아가는 AI 코딩 에이전트(Claude Code, Codex, Antigravity 등)를 한 화면에서 추적·제어하고, 데스크톱 GUI와 터미널 TUI를 오가며 작업을 이어갈 수 있습니다.

---

## 실행 화면

### Desktop GUI (WPF + WebView2)
프로젝트·워크트리 트리, 활성 에이전트 상태 보드, 분할 터미널(xterm.js), 파일/Git 인스펙터와 플러그인 패널을 하나의 창에서 다룹니다.

![Pylon Desktop GUI](docs/assets/pylon-gui.png)

### Terminal TUI (`pylon`)
터미널 환경에서도 동일한 작업공간·워크트리와 에이전트 진행 상태(`RUN` / `WAIT`)를 확인하고 키보드(`Ctrl+B`)만으로 빠르게 전환할 수 있습니다.

![Pylon Terminal TUI](docs/assets/pylon-tui.png)

---

## 주요 기능

- **멀티 프로젝트 · Git Worktree 관리**: 여러 저장소와 브랜치별 워크트리를 그룹으로 묶고, 변경 파일·Diff·커밋 히스토리를 바로 확인합니다.
- **멀티 에이전트 세션 추적**: 훅(Hook) 연동을 통해 Claude, Codex, Antigravity 등의 실행 중(`RUN`) · 응답 대기(`WAIT`) 상태를 실시간으로 표시합니다.
- **GUI & TUI 공유 워크스페이스**: 데스크톱 앱과 `pylon` TUI가 동일한 `~/.pylon/` 상태와 터미널 데몬을 공유합니다.
- **유연한 타일 레이아웃**: 터미널·코드/마크다운 뷰어·Git Diff·Work Graph를 분할하거나 별도 창으로 팝아웃할 수 있습니다.
- **플러그인 생태계**: 입력 대기 큐, PR 신호등, 저장소 감시(`repo-watch`), 작업별 사용량, 지침·안전 점검 등 카드형 플러그인을 지원합니다.

---

## 빠른 시작

### 설치 파일로 시작 (Windows)
[GitHub Releases](https://github.com/lukewire129/pylon/releases)에서 `Pylon-AllInOne-Setup-*.exe`를 내려받아 실행하면 데스크톱 앱과 `pylon` CLI/TUI가 함께 설치됩니다.

### 소스에서 빌드 및 실행 (.NET 10)

```powershell
# 빌드 & 단위 테스트
dotnet build Pylon.sln
dotnet test Pylon.sln

# 데스크톱 GUI 실행
dotnet run --project src/Pylon

# 터미널 TUI 실행
dotnet run --project src/Pylon.Cli
```

에이전트 훅 설치:

```powershell
dotnet run --project src/Pylon.Cli -- install all
```

---

## 문서

**Pylon 쓰기**

| 문서 | 내용 |
| --- | --- |
| [에이전트 훅](docs/agent-hooks.md) | `pylon install`, 세션 추적, 크로스-에이전트 컨텍스트 |
| [봇 자동화](docs/bot-automation.md) | 고정한 낙서(봇)를 정해진 때에 혼자 실행하기 |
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
