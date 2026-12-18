# 플러그인 만들기

Pylon 플러그인은 **Node 프로그램 하나와, 원하면 카드 페이지 하나**입니다. 프로그램은 뒤에서 돌면서 결과를 JSON 파일로 쓰고, 카드 페이지는 그 파일을 받아 화면에 그립니다. Pylon은 프로그램을 켜고 끄고, 설정 폼을 그리고, 카드를 창이나 패널에 띄워 줍니다.

플러그인이 해도 되는 일과 안 되는 일(경계 규칙)은 [플러그인](README.md#경계-규칙)에 있습니다. 이 문서는 만드는 방법을 순서대로 다룹니다. Pylon이 지원하는 기능과 메시지·파일 형식을 찾아보려면 [플러그인 API](api.md)를 보세요.

## 1. 가장 작은 플러그인

폴더 하나에 파일 세 개면 됩니다. 폴더 이름이 곧 플러그인 `id`입니다.

```text
hello\
├── plugin.json      # 플러그인 선언
├── main.js          # 뒤에서 도는 프로그램
└── ui\index.html    # 카드 페이지 (없어도 됨)
```

**plugin.json**

```json
{
  "pylon": 1,
  "id": "hello",
  "name": "헬로",
  "version": "0.1.0",
  "description": "1분마다 시각을 카드에 보여 주는 가장 작은 플러그인입니다.",
  "requires": { "node": ">=22" },
  "run": { "command": "node", "args": ["main.js"] },
  "card": { "title": "헬로", "entry": "ui/index.html" },
  "config": [
    { "key": "greeting", "label": "인사말", "type": "string", "default": "안녕하세요" }
  ]
}
```

**main.js**

```js
'use strict';
const fs = require('node:fs');
const path = require('node:path');

const dataDir = process.env.PYLON_PLUGIN_DATA_DIR || path.join(__dirname, '.data');
const CONFIG_FILE = path.join(dataDir, 'config.json');
const ITEMS_FILE = path.join(dataDir, 'items.json');

function readConfig() {
  try {
    return JSON.parse(fs.readFileSync(CONFIG_FILE, 'utf8'));
  } catch {
    return {}; // 아직 저장한 적이 없으면 파일이 없습니다. plugin.json의 default는 직접 채워야 합니다.
  }
}

// 카드가 읽는 도중에 반쯤 쓴 파일을 보지 않도록, 임시 파일에 쓰고 이름을 바꿉니다.
function writeJsonAtomic(file, value) {
  fs.mkdirSync(path.dirname(file), { recursive: true });
  const tmp = `${file}.${process.pid}.tmp`;
  fs.writeFileSync(tmp, JSON.stringify(value));
  fs.renameSync(tmp, file);
}

function publish() {
  const greeting = readConfig().greeting || '안녕하세요';
  const now = new Date();
  writeJsonAtomic(ITEMS_FILE, {
    updatedAt: now.toISOString(),
    badgeCount: 0, // 사이드바 플러그인 줄의 숫자
    items: [{ id: 'now', title: `${greeting}, 지금은 ${now.toLocaleTimeString()} 입니다.` }]
  });
  console.log(`[${now.toISOString()}] published`); // stdout/stderr는 Pylon의 플러그인 로그에 나옵니다.
}

publish();
const timer = setInterval(publish, 60_000);

// Pylon이 죽으면 stdin이 닫힙니다. 그때 혼자 남지 않도록 스스로 끝냅니다.
const stop = () => { clearInterval(timer); process.exit(0); };
process.stdin.resume();
process.stdin.on('end', stop);
process.on('SIGTERM', stop);
process.on('SIGINT', stop);
```

**ui/index.html**

```html
<!DOCTYPE html>
<html lang="ko">
<head>
<meta charset="utf-8">
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; img-src data:;">
<title>헬로</title>
<style>
  :root { --bg: #11141a; --text: #e6e9ef; }
  :root[data-theme="light"] { --bg: #f6f7f9; --text: #1d2330; }
  body { background: var(--bg); color: var(--text); font: 13px/1.45 "Segoe UI", "Malgun Gothic", sans-serif; padding: 16px; }
</style>
</head>
<body>
<div id="list">기다리는 중…</div>
<script>
(function () {
  // Pylon이 주소에 ?theme=dark 또는 ?theme=light 를 붙여 줍니다.
  var theme = new URLSearchParams(location.search).get('theme');
  document.documentElement.dataset.theme = theme === 'light' ? 'light' : 'dark';

  // items.json이 바뀔 때마다 그 내용 전체가 그대로 들어옵니다.
  window.pylon.onData(function (data) {
    var list = document.getElementById('list');
    list.textContent = '';
    (data.items || []).forEach(function (item) {
      var row = document.createElement('div');
      row.textContent = item.title; // innerHTML로 넣지 마세요. 밖에서 온 글이 섞일 수 있습니다.
      list.appendChild(row);
    });
  });
})();
</script>
</body>
</html>
```

## 2. 내 PC에서 돌려 보기

1. 폴더를 `C:\Users\<사용자>\.pylon\plugins\hello\`에 둡니다. 폴더 이름과 `plugin.json`의 `id`가 같아야 합니다.
2. Pylon에서 사이드바 플러그인 줄의 아이콘으로 카탈로그를 열고 `새로고침`을 누릅니다. 목록에 `헬로`가 나옵니다.
3. 켭니다. 팝업의 `로그`에 `[pylon] 시작됨`과 `main.js`가 찍은 줄이 보이면 돌고 있는 것입니다.
4. `카드 열기`로 카드 창을 엽니다. 페이지를 고친 뒤에는 카드 창에서 `F5`(또는 `Ctrl+R`)로 다시 불러옵니다.
5. `main.js`를 고쳤으면 껐다 켭니다.

알아 둘 것:

- 직접 만든 폴더는 카탈로그의 `제거`로 지워지지 않고, `업데이트`도 뜨지 않습니다.
- `plugin.json`이 잘못되면 켤 수 없고, 그 플러그인의 상태에 어느 항목이 틀렸는지 문구로 나옵니다.
- 계산 부분은 `lib.js`처럼 따로 떼어 두면 Pylon 없이 `node --test`로 시험할 수 있습니다. 이 저장소의 플러그인은 `tests/Plugins`에 그렇게 되어 있습니다.
- Pylon 저장소 안에서 개발한다면: Debug 빌드는 저장소의 `plugins/<id>`가 설치된 폴더보다 새로우면 시작할 때 설치된 쪽으로 복사합니다. 이미 설치된 플러그인만 해당합니다.

## 3. plugin.json 항목

| 항목 | 필수 | 내용 |
| --- | --- | --- |
| `pylon` | 배포 시 | `1`. Pylon 플러그인이라는 표식이자 형식 버전입니다. 없으면 카탈로그에 나오지 않습니다(내 PC의 폴더는 없어도 돕니다). 이 Pylon이 아는 것보다 큰 숫자면 거절합니다. |
| `id` | 예 | 영문 소문자, 숫자, `-`. 40자 이하. 폴더 이름과 같아야 합니다. |
| `name` | | 화면에 보이는 이름. 없으면 `id`. |
| `version` | | 보여 주기용 문자열. 업데이트 여부는 버전이 아니라 파일 내용으로 판단합니다. |
| `description` | | 카탈로그 카드와 팝업의 설명. |
| `run` | 예 | `{ "command": "node", "args": ["main.js"] }`. `command`는 `node`만 됩니다. `args[0]`은 플러그인 폴더 안의 스크립트여야 합니다. |
| `requires.node` | | 필요한 Node 주 버전. 기본 22. |
| `requires.tools` | | 필요한 명령줄 도구. `gh`, `glab`만 됩니다. [6장](#6-필요-도구와-목록에서-고르기) 참고. |
| `card` | | `{ "title": "...", "entry": "ui/index.html" }`. 카드 페이지. 없으면 카드 없는 플러그인입니다. |
| `config` | | 설정 항목 목록. [5장](#5-설정) 참고. |
| `discover` | | `{ "entry": "discover.js" }`. `목록에서 고르기`용 스크립트. [6장](#6-필요-도구와-목록에서-고르기) 참고. |
| `image` | | 카탈로그 그림. 폴더 안의 png/jpg/gif/bmp. 없으면 이름 첫 글자 타일이 나옵니다. |

주석(`//`)과 끝 쉼표는 허용됩니다. 모르는 항목은 무시됩니다.

## 4. 프로그램 (`run`)

**Pylon이 주는 것**

| 환경변수 | 값 |
| --- | --- |
| `PYLON_PLUGIN_ID` | 플러그인 `id` |
| `PYLON_PLUGIN_DIR` | 플러그인 폴더 (작업 폴더도 여기입니다) |
| `PYLON_PLUGIN_DATA_DIR` | 이 플러그인의 데이터 폴더 `~/.pylon/plugin-data/<id>/` |

그 밖의 환경변수는 Pylon 프로세스 전체를 물려받지 않습니다. `PATH`, 사용자 폴더, 임시 폴더, 프록시·인증서, `gh`/`glab` 로그인에 필요한 값만 넘어갑니다. `PYLON_API_TOKEN` 같은 Pylon 토큰은 넣지 않습니다.

**데이터 폴더의 파일**

| 파일 | 쓰는 쪽 | 내용 |
| --- | --- | --- |
| `config.json` | Pylon | 사용자가 저장한 설정. 저장한 적이 없으면 없습니다. |
| `items.json` | 플러그인 | 카드와 사이드바 숫자에 쓰이는 결과. |
| 그 밖 | 플러그인 | 캐시 등 자유. 이 폴더 밖에는 쓰지 마세요. |

**`items.json` 규칙**

- 최상위는 JSON 객체여야 합니다. 안의 모양은 플러그인 마음대로이고, 카드 페이지가 그대로 받습니다.
- `badgeCount`(정수)가 있으면 사이드바 플러그인 줄에 숫자로 나옵니다. Pylon이 3초마다 읽습니다.
- 5MB를 넘으면 카드에 표시하지 않고 안내 문구를 띄웁니다. 목록을 줄여서 쓰세요.
- 반드시 임시 파일에 쓴 뒤 이름을 바꾸세요(위 `writeJsonAtomic`). 카드 창은 2초마다 파일이 바뀌었는지 봅니다.

**켜지고 꺼지는 규칙**

- 켤 때 `node <args>`로 시작합니다. 설정을 저장하면 다시 시작합니다.
- 끌 때는 프로세스를 그대로 종료시킵니다. 끝날 때 꼭 해야 하는 일을 두지 마세요.
- stdout과 stderr는 팝업의 `로그`에 나옵니다(최근 500줄).
- 스스로 죽으면 1초, 2초, 4초 뒤에 다시 시작합니다. 30초를 못 버티고 죽는 일이 연달아 3번을 넘으면 멈추고, 사용자가 껐다 켜야 다시 시도합니다.

## 5. 설정

`config`에 항목을 선언하면 Pylon이 팝업의 설정 페이지에 폼을 그리고, 저장하면 `config.json`에 씁니다.

```json
"config": [
  { "key": "mode", "label": "방식", "type": "select", "options": ["fast", "full"], "default": "fast", "required": true },
  { "key": "intervalSec", "label": "확인 간격(초)", "type": "number", "default": 240, "min": 60 },
  { "key": "paths", "label": "살펴볼 경로", "type": "lines", "description": "한 줄에 하나" },
  { "key": "token_note", "label": "메모", "type": "string", "showWhen": { "mode": "full" } }
]
```

| 항목 속성 | 내용 |
| --- | --- |
| `key` | 영문으로 시작, 영문·숫자·`_`, 40자 이하. `config.json`의 키가 됩니다. |
| `type` | `string`(기본), `number`, `select`, `boolean`, `lines`, `list` |
| `label`, `description` | 폼에 보이는 이름과 설명 |
| `default` | 폼의 처음 값 |
| `options` | `select`의 선택지 (필수) |
| `min` | `number`의 최솟값 |
| `required` | `true`면 비워 둘 수 없고, 비어 있으면 플러그인을 켤 수 없습니다. |
| `showWhen` | `{ "다른키": "값" }`. 그 항목이 그 값일 때만 보입니다. |
| `picker` | `lines`에서 `목록에서 고르기` 버튼을 켭니다. `discover`가 있어야 합니다. |
| `hidden` | 폼에 나오지 않고 카드 페이지가 직접 편집합니다. |

`config.json`에 저장되는 모양: `string`·`select`는 문자열, `number`는 숫자, `boolean`은 `true`/`false`, `lines`는 문자열 배열, `list`는 객체 배열입니다.

**하위 항목 목록 (`list`)**: 사용자가 항목을 추가·삭제하는 목록입니다.

```json
{
  "key": "sources", "label": "서버", "type": "list",
  "itemTitle": "{kind} {host}", "addLabel": "서버 추가",
  "fields": [
    { "key": "kind", "label": "종류", "type": "select", "options": ["github", "gitlab"], "default": "github" },
    { "key": "host", "label": "서버 주소", "type": "string" }
  ]
}
```

`fields` 안에는 `list`를 다시 넣을 수 없습니다. `itemTitle`의 `{키}`는 그 항목의 값으로 바뀝니다.

**카드가 직접 관리하는 설정 (`hidden`)**: 설정 화면을 카드 안에 두고 싶을 때 씁니다. `hidden`으로 선언한 항목만 카드에서 바꿀 수 있고, 사용자가 설정 폼을 저장해도 그 값은 그대로입니다. 값은 64KB까지입니다. 주고받는 메시지는 [7장](#7-카드-페이지)에 있습니다.

## 6. 필요 도구와 목록에서 고르기

**필요 도구**: 플러그인이 `gh`나 `glab`을 부른다면 선언해 두세요. Pylon이 설치와 로그인(`auth status`)을 확인해서, 안 되어 있으면 켜기 전에 알려 줍니다.

```json
"requires": {
  "tools": [
    { "name": "gh" },
    { "name": "glab", "when": { "kind": "gitlab" }, "hostConfigKey": "host" }
  ]
}
```

- `when`: 그 설정값일 때만 필요합니다.
- `hostConfigKey`: 로그인을 확인할 서버 주소가 든 설정 키.
- `eachIn`: `list` 설정의 키. 항목마다 따로 확인합니다.

**목록에서 고르기**: `lines` 항목에 `"picker": true`를 주고 루트에 `"discover": { "entry": "discover.js" }`를 두면 버튼이 생깁니다. 누를 때마다 Pylon이 `node discover.js`를 한 번 실행합니다.

- 입력: 환경변수 `PYLON_PLUGIN_CONFIG`에 저장 전 폼 값이 JSON으로 들어옵니다. `list` 항목 안의 picker면 그 항목의 값만 들어옵니다.
- 출력: stdout에 JSON 한 덩어리.

```json
{ "options": [{ "value": "owner/repo", "label": "owner/repo", "group": "owner" }], "warnings": [], "error": null }
```

- 사용자가 체크박스로 골라 적용하면 목록에 있는 항목만 줄에 더하거나 빼고, 손으로 쓴 다른 줄은 그대로 둡니다.
- 한도: 60초, 2MB, 2000개.

## 7. 카드 페이지

카드는 WebView2에서 열립니다. 처음에는 별도 창이고, 사용자가 오른쪽 고정 패널로 옮길 수 있습니다. 패널은 폭이 240~520px이니 좁은 폭에서도 읽히게 만드세요(`@media (max-width: 560px)`). 자리를 옮기거나 테마를 바꾸면 페이지를 새로 불러옵니다. 페이지가 쓸 수 있는 것은 `window.pylon` 하나입니다.

| 함수 | 내용 |
| --- | --- |
| `pylon.onData(cb)` | `items.json`이 바뀔 때마다 그 내용 전체로 `cb(data)`를 부릅니다. 등록하는 순간 마지막 값으로도 한 번 부릅니다. |
| `pylon.onMessage(cb)` | Pylon의 답과 알림을 받습니다. |
| `pylon.send(msg)` | Pylon에 요청을 보냅니다. |
| `pylon.open(url)` | 웹 주소를 기본 브라우저로 엽니다. |

**보낼 수 있는 요청과 답**

| `send` | `onMessage`로 오는 답 |
| --- | --- |
| `{ type: 'config-get' }` | `{ type: 'config', config: { <키>: 값 } }` (`hidden` 항목만) |
| `{ type: 'config-save', key, value }` | `{ type: 'config-saved', ok, errors, message }`. 성공하면 플러그인이 다시 시작됩니다. |
| `{ type: 'discover', id, values }` | `{ type: 'discover-result', id, ok, options, message }`. `values`는 문자열만, 각 500자. |
| `{ type: 'start-agent', id }` | `{ type: 'notice', level, text }`. [8장](#8-카드에서-에이전트-시작) 참고. |

`notice`의 `level`은 `info`, `warn`, `error` 중 하나입니다. 사용자가 알림을 누르면 요청하지 않아도 `{ type: 'focus-item', id }`가 옵니다. 알림을 보내는 법은 [플러그인 API](api.md#알림)에 있습니다.

**제약**

- 페이지는 자기 플러그인 폴더의 파일만 불러올 수 있습니다. 다른 주소로 이동하려 하면 막고 브라우저로 엽니다.
- 외부 네트워크는 쓰지 않습니다. 필요한 데이터는 프로그램이 가져와 `items.json`에 넣으세요. 위 예시처럼 `Content-Security-Policy`를 `default-src 'none'`으로 두는 것을 권합니다.
- Pylon 토큰이나 사용자 파일에는 접근할 수 없습니다.
- 밖에서 온 글(이슈 제목, 본문 등)은 `textContent`로 넣으세요.
- 주소의 `?theme=dark|light`로 테마를 맞춥니다.

## 8. 카드에서 에이전트 시작

이슈나 PR/MR을 보여 주는 플러그인은 카드에서 "이걸로 에이전트 시작"을 요청할 수 있습니다. 카드는 **항목 id만** 보내고, 나머지는 Pylon이 `items.json`에서 다시 읽습니다. 그 뒤 Pylon이 등록된 작업공간 중 그 저장소를 찾고, 만들 브랜치·워크트리와 에이전트에게 넘길 내용을 미리보기로 보여 준 다음, 사용자가 확인해야 시작합니다. 자동으로 시작하지는 않습니다.

```js
window.pylon.send({ type: 'start-agent', id: item.id });
```

이때 `items.json`은 이런 모양이어야 합니다.

```json
{
  "host": "github",
  "hostName": "github.com",
  "items": [
    {
      "id": "owner/repo#12",
      "kind": "pr",
      "repo": "owner/repo",
      "number": 12,
      "title": "제목",
      "author": "작성자",
      "labels": ["bug"],
      "url": "https://github.com/owner/repo/pull/12",
      "body": "본문",
      "branch": "feature/x",
      "draft": false,
      "fromFork": false,
      "ci": "success",
      "review": "approved"
    }
  ]
}
```

- 꼭 있어야 하는 것: `id`, `repo`, `number`(1 이상), 그리고 `host`(`github` 또는 `gitlab`)와 `hostName`. `host`와 `hostName`은 파일 맨 위에 한 번 두거나 항목마다 둘 수 있고, 항목의 값이 우선합니다.
- `kind`가 `pr`이면 PR/MR, 그 밖은 이슈로 봅니다.
- 지금은 이슈와 PR/MR만 됩니다. 다른 종류의 항목으로 에이전트를 시작하는 길은 아직 없습니다.

## 9. 배포

git 저장소의 `plugins/<id>/`에 폴더를 그대로 올리면 됩니다.

```text
my-plugins\              # 저장소
└── plugins\
    ├── hello\plugin.json ...
    └── another\plugin.json ...
```

- `plugin.json`에 `"pylon": 1`이 있어야 카탈로그에 나옵니다.
- 폴더당 파일 200개, 24MB(파일당 6MB) 이하입니다. `.pylon-source.json`이라는 이름과 폴더 밖을 가리키는 경로는 무시됩니다.
- 사용자는 카탈로그의 `소스 관리`에 저장소 주소를 추가합니다. `https://github.com/owner/repo`, GitLab·Enterprise 주소, `#브랜치`, 그리고 브라우저의 폴더 링크(`…/tree/<브랜치>/<폴더>`)가 됩니다. 폴더 링크면 그 폴더 아래의 `plugins`를 읽습니다. 브랜치 이름에 `/`가 있으면 `https://…/owner/repo?dir=<폴더>#<브랜치>`로 적습니다.
- 목록과 내려받기는 사용자의 `gh` / `glab` 로그인으로 하므로 private 저장소도 됩니다.
- 저장소의 파일이 바뀌면 설치한 사용자에게 `업데이트`가 뜨고, 누를 때만 적용됩니다. 켜기/끄기, 설정, 데이터는 유지됩니다.

소스를 추가한다는 것은 그 저장소의 코드를 사용자 PC에서 실행한다는 뜻입니다. 설명란에 무엇을 읽고 무엇을 부르는지 적어 두세요.

## 10. 올리기 전 확인

- [ ] 폴더 이름과 `id`가 같다.
- [ ] `"pylon": 1`이 있다.
- [ ] `config.json`이 없을 때도 돈다(처음 켰을 때).
- [ ] `items.json`을 임시 파일에 쓰고 이름을 바꾼다. 5MB를 넘지 않는다.
- [ ] 데이터 폴더 밖에 쓰지 않는다.
- [ ] 카드가 밖에서 온 글을 `textContent`로 넣는다.
- [ ] 다크·라이트 테마에서 모두 읽힌다.
- [ ] 네트워크나 도구가 실패해도 죽지 않고, 실패했다는 것을 `items.json`에 담아 카드에 보여 준다.
