# 플러그인 API

플러그인이 Pylon에서 쓸 수 있는 기능과 형식을 찾아보는 문서입니다. 처음 만든다면 [플러그인 만들기](authoring.md)부터 보세요. 해도 되는 일의 경계는 [플러그인](README.md#경계-규칙)에 있습니다.

## 무엇을 할 수 있나

| 하고 싶은 일 | 쓰는 것 | 설명 |
| --- | --- | --- |
| 뒤에서 계속 돌기 | `run` | [실행 환경](#실행-환경) |
| 화면 보여 주기 (창 / 고정 패널) | `card` + `items.json` | [카드 페이지](#카드-페이지-windowpylon) |
| 사이드바에 숫자 띄우기 | `items.json`의 `badgeCount` | [items.json](#itemsjson) |
| Pylon 알림과 Windows 알림 | `items.json`의 `notifications` | [알림](#알림) |
| 설정 폼 받기 | `config` | [만들기 5장](authoring.md#5-설정) |
| 설정을 카드 안에서 편집 | `hidden` + `config-get` / `config-save` | [요청](#요청-send) |
| 목록에서 고르게 하기 | `discover` | [만들기 6장](authoring.md#6-필요-도구와-목록에서-고르기) |
| `gh` / `glab` 설치·로그인 확인 | `requires.tools` | [만들기 6장](authoring.md#6-필요-도구와-목록에서-고르기) |
| 이슈·PR로 에이전트 시작 제안 | `start-agent` | [만들기 8장](authoring.md#8-카드에서-에이전트-시작) |
| 웹 주소 열기 | `pylon.open(url)` | `http`, `https`만 |

**아직 안 되는 것**

- 터미널 입력, 워크트리 만들기·지우기, git 명령을 Pylon에 시키기. 예외는 사용자가 확인하는 `start-agent`뿐입니다.
- Pylon의 프로젝트·워크트리·에이전트 상태 읽기. 플러그인에 주는 API가 없습니다.
- 카드를 특정 프로젝트에 묶기. 카드는 모든 프로젝트 공용이고, 지금 어느 프로젝트를 보는지 알 수 없습니다.
- 카드를 스스로 열거나 자리(창 / 패널)를 정하기. 사용자만 합니다.
- 카드 페이지에서 플러그인 프로그램으로 직접 메시지 보내기. 설정 저장(`config-save`)으로 값을 넘기는 길만 있습니다.

## 실행 환경

| 환경변수 | `run` | `discover` | 값 |
| --- | --- | --- | --- |
| `PYLON_PLUGIN_ID` | ○ | ○ | 플러그인 `id` |
| `PYLON_PLUGIN_DIR` | ○ | ○ | 플러그인 폴더 (작업 폴더) |
| `PYLON_PLUGIN_DATA_DIR` | ○ | ○ | `~/.pylon/plugin-data/<id>/` |
| `PYLON_PLUGIN_CONFIG` | | ○ | 저장 전 폼 값 (JSON 객체, 값은 모두 문자열) |

부모 프로세스의 환경변수는 그대로 넘어가지 않습니다. 운영에 필요한 값과 `gh`/`glab` 로그인 값만 복사하고, 위 `PYLON_PLUGIN_*`를 더합니다.

데이터 폴더의 파일:

| 파일 | 쓰는 쪽 | 내용 |
| --- | --- | --- |
| `config.json` | Pylon | 저장한 설정. 저장한 적이 없으면 없습니다. |
| `items.json` | 플러그인 | 카드, 배지, 알림, 에이전트 시작이 모두 이 파일을 읽습니다. |
| `notified.json` | Pylon | 이미 알린 항목. 건드리지 마세요. |

## items.json

최상위는 객체입니다. Pylon이 뜻을 아는 항목은 아래뿐이고, 나머지는 카드 페이지에 그대로 전달됩니다.

| 항목 | 형식 | 쓰임 |
| --- | --- | --- |
| `badgeCount` | 정수 | 사이드바 숫자. 없으면 0, 100 이상은 `99+`. |
| `notifications` | 배열 | [알림](#알림) |
| `items` | 배열 | `start-agent`가 `id`로 찾는 목록. `notifications`가 없으면 알림도 여기서 만듭니다. |
| `host`, `hostName` | 문자열 | `items`에 값이 없을 때 쓰는 기본 서버 |

## 알림

`items.json`에 `notifications`를 쓰면 Pylon이 종 모양 알림 목록에 넣고 Windows 알림을 띄웁니다. 플러그인이 켜져 있을 때만 읽습니다.

```json
{
  "badgeCount": 1,
  "notifications": [
    {
      "id": "build-1042-failed",
      "title": "빌드 1042가 실패했습니다",
      "subtitle": "main · 3분 전",
      "kindLabel": "빌드",
      "itemId": "build-1042",
      "createdAt": "2026-12-15T04:00:00Z"
    }
  ]
}
```

| 항목 | 필수 | 내용 |
| --- | --- | --- |
| `id` | 예 | 중복을 막는 열쇠. 같은 `id`는 다시 쓰거나 앱을 다시 켜도 한 번만 알립니다(플러그인마다 최근 2000개 기억). |
| `title` | 예 | 제목 |
| `subtitle` | | 둘째 줄. 없으면 `body`를 씁니다. |
| `kind` | | `pr`(`mr`), `issue`, `comment`. 그 밖은 일반 알림입니다. |
| `kindLabel` | | 종류 글자. 없으면 `kind`에 맞는 글자나 플러그인 이름. |
| `itemId` | | 알림을 눌렀을 때 카드에 전달할 항목 `id` |
| `createdAt` | | ISO 8601. 24시간이 지났으면 알리지 않습니다. 없으면 지금으로 봅니다. |

- 알림을 누르면 카드가 마지막에 둔 자리(창 / 패널)에서 열리고, 페이지에 `{ type: 'focus-item', id: itemId }`가 갑니다.
- 한 번에 여러 개가 생기면 Windows 알림은 3개까지 따로 띄우고 나머지는 묶습니다. 알림 목록은 최근 100개를 둡니다.
- `notifications` 배열이 있으면(비어 있어도) `items`에서는 알림을 만들지 않습니다.

**`items`로 알리기**: `notifications`가 없을 때, `items`의 행에 아래 값이 있으면 알림이 됩니다.

| 값 | 알림 |
| --- | --- |
| `firstSeenAt` (24시간 안) | 새 항목 |
| `newComments`(1 이상)와 `newCommentAt` (24시간 안) | 새 댓글 |

**사용자가 알림을 조절하게 하기**: `config`에 아래 `key`를 선언하면 Pylon이 그 값을 따릅니다. 선언하지 않으면 모두 켜진 것으로 봅니다.

| `key` | `type` | 내용 |
| --- | --- | --- |
| `notifyPr`, `notifyIssue`, `notifyComment` | `boolean` | 종류별로 켜고 끄기. 일반 알림은 끌 수 없습니다. |
| `notifyToast` | `boolean` | 끄면 알림 목록에만 남고 Windows 알림은 뜨지 않습니다. |
| `quietHoursStart`, `quietHoursEnd` | `string` | `HH:mm`. 그 사이에는 Windows 알림을 띄우지 않습니다. 자정을 넘겨도 됩니다(`22:00`~`08:00`). |

## 카드 페이지 (`window.pylon`)

| 함수 | 내용 |
| --- | --- |
| `pylon.onData(cb)` | `items.json` 전체를 받습니다. 바뀔 때마다, 그리고 이미 받은 값이 있으면 등록하는 순간에도 부릅니다. |
| `pylon.onMessage(cb)` | 데이터 말고 Pylon이 보내는 모든 메시지를 받습니다. |
| `pylon.send(msg)` | 요청을 보냅니다. |
| `pylon.open(url)` | 기본 브라우저로 엽니다. |

### 요청 (`send`)

| `type` | 함께 보내는 값 | 답 |
| --- | --- | --- |
| `config-get` | | `config` |
| `config-save` | `key`, `value` | `config-saved`, 이어서 `config` |
| `discover` | `id`(문자열), `values` | `discover-result` |
| `start-agent` | `id` | 시작했거나 못 했을 때 `notice`. 사용자가 취소하면 답이 없습니다. |
| `reload` | | 페이지를 새로 불러옵니다. |

모르는 `type`과 잘못된 메시지는 답 없이 무시합니다.

### 받는 메시지 (`onMessage`)

| `type` | 값 |
| --- | --- |
| `config` | `config`: `hidden` 항목의 현재 값 `{ <키>: 값 }`. 저장한 값이 없으면 `null`. |
| `config-saved` | `ok`, `errors`(`{ <키>: 문구 }`), `message` |
| `discover-result` | `id`, `ok`, `options`(`[{ value, label, group }]`), `message` |
| `notice` | `level`(`info` / `warn` / `error`), `text` |
| `focus-item` | `id`. 사용자가 이 항목의 알림을 눌렀습니다. 그 행으로 스크롤하고 강조하세요. |

```js
window.pylon.onMessage(function (m) {
  if (m.type === 'focus-item') {
    var row = document.querySelector('[data-id="' + CSS.escape(m.id) + '"]');
    if (row) row.scrollIntoView({ block: 'center' });
  }
});
```

### 화면 환경

- 테마는 주소의 `?theme=dark|light`로 옵니다. 테마를 바꾸면 페이지를 새로 불러옵니다.
- 사용자가 카드를 창과 고정 패널 사이에서 옮기면 새로 불러옵니다. 저장하지 않은 입력은 사라지니 오래 들고 있지 마세요.
- 창은 480px 이상, 고정 패널은 240~520px입니다.
- 패널에서 다른 카드나 `파일·Git` 탭을 볼 때도 페이지는 살아 있고 데이터도 계속 받습니다.
- `F5`와 `Ctrl+R`은 Pylon이 새로 고침으로 씁니다. 창에서는 포커스가 페이지 밖에 있을 때 `Esc`로 닫힙니다.

## 한도

| 대상 | 한도 |
| --- | --- |
| `items.json` 카드 표시 | 5MB |
| `items.json` 배지·알림·에이전트 시작 | 32MB |
| `config-save` 값 | JSON 64K자 |
| `discover` | 60초, 출력 2MB, 2000개 |
| `discover` 요청의 `values` | 20개, 각 500자, 문자열만 |
| 로그 | 최근 500줄 |
| 배포 폴더 | 파일 200개, 24MB (파일당 6MB) |

## 내장 플러그인만 쓰는 것

이 저장소의 플러그인 코드를 참고할 때 주의하세요. 아래는 Pylon이 **정해진 플러그인 `id`에만** 열어 둔 것이라 다른 플러그인에서는 동작하지 않습니다.

| 것 | 쓰는 플러그인 |
| --- | --- |
| 데이터 폴더의 `summary.json` (Pylon이 써 주는 요약) | `attention-queue`, `instruction-health`, `pr-traffic`, `safety-scan`, `session-journal`, `usage-ledger`, `worktree-hygiene` |
| `open-queue` | `attention-queue` |
| `open-place` | `session-journal` |
| `open-usage` | `usage-ledger` |
| `open-pr` | `pr-traffic` |
| `open-worktree`, `remove-worktree` | `worktree-hygiene` |
| `fix-instruction` | `instruction-health` |

각 플러그인이 읽는 것은 [기본 플러그인](builtin.md)에 있습니다. 일반 플러그인의 본보기로는 `repo-watch`가 맞습니다.
