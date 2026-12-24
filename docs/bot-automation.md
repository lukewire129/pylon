# 자동화

정해진 때에 에이전트 CLI(`claude -p`, `codex exec -`, `agy -p`)를 **혼자 한 번 실행**하거나, 지정한 **작업공간의 새 터미널**에서 에이전트를 시작하는 기능입니다.

자동화는 비서봇(고정 낙서장)과 독립된 `~/.pylon/automations/`에 저장되며, 필요에 따라 **독립 실행 / 비서봇 컨텍스트 / 작업공간 터미널** 중 하나를 실행 대상으로 선택할 수 있습니다. 이전 대화 세션을 이어받지는 않습니다.

## 만들기

`~/.pylon/automations\<이름>.md`가 자동화 하나입니다. 사이드바의 `자동화` 섹션 `+` 버튼으로 직접 만들거나, 비서봇과 대화하면서 "매일 9시에 …해 줘" / "pylon 작업공간에서 평일 18시에 …해 줘"처럼 프롬프트로 요청할 수 있습니다.

```text
---
schedule: daily 09:00
permission: edit
agent: claude
---
어제 남긴 메모를 훑어보고 오늘 할 일을 세 줄로 정리해 `MEMORY.md`에 적어 줘.
```

| 머리말 | 값 | 적지 않으면 |
| --- | --- | --- |
| `schedule` | `daily 09:00`, `weekdays 09:00`, `weekends 10:00`, `mon,wed,fri 18:30`, `every 30m`, `every 2h`, `manual` | `manual` (직접 실행할 때만) |
| `permission` | `read`, `edit`, `full` | `edit` |
| `agent` | `claude`, `codex`, `agy` | 연결된 비서봇의 에이전트(없으면 `claude`) |
| `bot` | 특정 비서봇(고정 낙서장) 폴더의 전체 경로 (`SOUL.md`·`MEMORY.md` 컨텍스트 사용, `workspace`와 동시 사용 불가) | 없음 |
| `workspace` | 등록된 작업공간 폴더의 전체 경로 (새 터미널을 열어 에이전트 시작) | 없음 |
| `timeout` | `10m`, `1h` 꼴. 1분에서 60분 | `10m` |
| `missed` | `catch-up`(기본), `skip` | `catch-up` |
| `check` | 실행 폴더 안 상대 경로의 확인 스크립트. 종료 코드 0일 때만 에이전트를 깨움 | 없음 |
| `max-runs` | 하루 최대 실행 횟수 (1–100) | 없음 |

- 간격은 5분 이상이어야 합니다.
- 파일 이름은 한글, 영문 대소문자, 숫자, 공백, `-`, `_` 등을 쓸 수 있습니다(60자 이하, 파일명 금지 문자와 앞뒤 `.`, Windows 예약어 제외).
- `bot`과 `workspace`를 둘 다 생략하면 `~/.pylon/automations\.memory\<이름>\` 폴더에서 독립 실행합니다.
- 머리말에 모르는 항목이 있거나 본문이 비면 쓸 수 없는 자동화로 표시되고 실행되지 않습니다.

## 기존 봇 자동화 자동 이관

이전 버전에서 고정 낙서장 폴더(`<봇폴더>\automations\*.md`)에 만들어 둔 자동화는 Pylon 앱·백그라운드 코어 시작 시(또는 `pylon automation migrate` 실행 시) `~/.pylon/automations\`로 자동 이관됩니다.

- 기존 승인 상태(`automations.json`), 미루기 설정, 4주 실행 이력(`.runs\<이름>\`)이 그대로 승계되므로 다시 승인할 필요가 없습니다.
- 봇 폴더에서 돌던 자동화는 `bot:`과 `agent:`가 자동 기록되어 이전과 똑같이 그 비서봇의 `SOUL.md`·`MEMORY.md`로 실행되고, 작업공간 자동화는 `workspace:`와 `agent:`만 유지해 봇 종속이 해제됩니다.
- 서로 다른 봇에 같은 이름의 자동화가 있으면 `<봇이름>-<자동화이름>`으로 충돌 없이 이관됩니다.

## 권한

혼자 도는 동안에는 권한을 물어볼 사람이 없으므로, 무엇까지 해도 되는지를 미리 정합니다.

| 값 | 할 수 있는 일 | 실행 옵션 (Claude / Codex / Antigravity) |
| --- | --- | --- |
| `read` | 읽고 답하기만. 파일을 고치지 않고, 명령과 보조 에이전트도 쓰지 않습니다. | `--disallowedTools ...` / `--sandbox read-only` / `--mode plan` |
| `edit` | 실행 폴더의 파일을 고칠 수 있습니다(메모리 포함). | `--permission-mode acceptEdits` / `--sandbox workspace-write` / `--mode accept-edits` |
| `full` | 확인 없이 모든 작업. | `--dangerously-skip-permissions` / `--dangerously-bypass-approvals-and-sandbox` / `--dangerously-skip-permissions` |

`full`은 에이전트가 이 PC에서 무엇이든 할 수 있다는 뜻입니다. 꼭 필요한 자동화에만 쓰세요.

## 승인

자동화는 **사용자가 켠 것만** 실행됩니다.

- 새 자동화 파일이 생기면 Pylon이 언제, 어떤 권한으로, 무엇을 하는지 보여 주고 켤지 묻습니다.
- 파일이 조금이라도 바뀌면(할 일, 일정, 권한, 대상, 에이전트) 꺼지고 다시 묻습니다.
- "아니요"라고 답한 내용은 다시 묻지 않습니다. 나중에 켜려면 편집 창의 `켜기…`를 씁니다.
- 승인 기록은 `~/.pylon/automations.json`에 둡니다.

## 실행 및 CLI

- 스케줄과 실행은 백그라운드 코어(터미널 데몬)만 담당합니다. GUI와 TUI는 상태·로그·승인 대기만 읽습니다.
- GUI를 닫아도 코어가 켜져 있으면 승인된 자동화가 계속 실행됩니다.
- 30초마다 때가 된 것이 있는지 확인하며, 결정적인 게이트(승인, 일정, 잠금, 상한, `check`)를 먼저 통과한 뒤 에이전트를 깨웁니다.
- CLI 명령:
  - `pylon automation status` — 백그라운드 코어 상태와 오늘 사용량 확인
  - `pylon automation list [--json]` — 전체 자동화 목록 조회
  - `pylon automation run <이름>` — 즉시 1회 실행
  - `pylon automation logs <이름>` — 최근 실행 이력 조회
  - `pylon automation approvals` / `approve <이름|키>` / `decline <이름|키>` — 승인 대기 처리
  - `pylon automation migrate` — 구버전 봇 자동화 수동 이관
  - `pylon scratch list|new|pin|unpin|remove` — 낙서장 및 고정 비서봇 관리

## 관리와 실행 이력 보기

사이드바의 독립 `자동화` 섹션에서 전체 자동화를 한눈에 관리합니다.

- 헤더의 `+` 버튼으로 새 자동화를 만들고, 자동화를 클릭하면 **4주(28일) 단위 실행 이력 탭**이 열립니다.
- 우클릭 메뉴나 이력 탭 상단에서 `지금 실행`, `미루기…`, `편집…`, `삭제`를 바로 실행할 수 있습니다.
- 실행 이력 요약은 `~/.pylon/automations\.runs\<이름>\history.jsonl`에, 실행별 상세 기록은 `~/.pylon/automations\.runs\<이름>\<날짜-시각>.md`(최근 60개 유지)에 남습니다.
