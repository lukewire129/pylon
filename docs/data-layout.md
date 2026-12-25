# 데이터 · 워크트리 폴더 구조 (`~/.pylon/`)

```text
C:\Users\<사용자>\.pylon\
├── state.json                       # 앱 상태
├── automations\                     # 독립 자동화 정의(.md), 실행 이력(.runs\), 독립 메모리(.memory\)
├── automations.json                 # 자동화 승인·마지막 실행 기록
├── automation-runtime.json          # 백그라운드 코어가 쓰는 실행·승인 대기 상태
├── automation-approvals.json        # 사용자 승인을 기다리는 자동화
├── automation-usage.json            # 하루 실행·토큰 사용량
├── background.json                  # 로그인 자동 시작(기본 꺼짐)과 사용 상한
├── daily-memory-cleanup.json        # 고정 비서봇 매일 기억 정리의 마지막 실행 기록
├── plugin-cards.json                # 플러그인 카드 자리 (창 / 고정 패널)
├── bots\                            # 봇 하네스 문서
├── hooks\pylon-hook.ps1             # 에이전트 훅 릴레이 스크립트
├── contexts\<worktree-id>.md        # 워크트리별 크로스-에이전트 컨텍스트 스냅샷
└── works\<작업폴더>\<프로젝트>\<워크트리>\
```

플러그인 관련 경로(`plugins/`, `plugin-data/`)는 [플러그인](plugins/README.md)을 참고하세요.

## 작업 폴더명 규칙

- 허용: 영문(`a-z`, `A-Z`), 숫자(`0-9`), `-`, `_`
- 차단: 한글, 공백, 특수문자, Windows 예약어
- 비워두면 `yyyyMMddHHmmssfff`(년월일시분초밀리초 3자리)로 자동 생성됩니다.
