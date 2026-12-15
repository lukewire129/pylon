# Pylon

WPF + WebView2 기반 멀티 프로젝트 Git Worktree · 에이전트 세션 오케스트레이션 데스크톱 워크벤치.

## 빠른 시작

```powershell
dotnet build Pylon.sln
dotnet test Pylon.sln
dotnet run --project src/Pylon
```

에이전트 훅 설치: `dotnet run --project src/Pylon.Cli -- install all`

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
