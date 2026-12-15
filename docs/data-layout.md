# 데이터 · 워크트리 폴더 구조 (`~/.pylon/`)

```text
C:\Users\<사용자>\.pylon\
├── state.json                       # 앱 상태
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
