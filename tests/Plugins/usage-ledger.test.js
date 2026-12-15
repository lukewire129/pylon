'use strict';
// Run: node --test tests/Plugins/usage-ledger.test.js
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { spawn } = require('node:child_process');
const lib = require('../../plugins/usage-ledger/lib.js');

const pluginDir = path.join(__dirname, '../../plugins/usage-ledger');

const id = (fill) => 'ul_' + fill.repeat(20);

function session(overrides = {}) {
  return {
    agent: 'claude',
    inputCount: 1000,
    outputCount: 250,
    cacheReadCount: null,
    cacheCreateCount: null,
    totalCount: 1250,
    turnCount: 2,
    subagentCount: 0,
    lastAt: '2026-12-14T10:00:00Z',
    path: '/home/SECRETUSER/repo/session.jsonl',
    accessToken: 'must-not-leak',
    estimatedCost: 45.61,
    ...overrides,
  };
}

function place(placeId, overrides = {}) {
  const sessions = overrides.sessions || [session()];
  return {
    id: placeId,
    place: 'pylon',
    agents: ['claude'],
    inputCount: 1000,
    outputCount: 250,
    cacheReadCount: null,
    cacheCreateCount: null,
    totalCount: 1250,
    turnCount: 2,
    sessionCount: sessions.length,
    dayCounts: [1250, 0, 0, 0, 0, 0, 0],
    spike: false,
    cacheHeavy: false,
    lastAt: '2026-12-14T10:00:00Z',
    sessions,
    path: '/home/SECRETUSER/wt',
    projectId: 'proj-must-not-leak',
    ...overrides,
  };
}

function day(date, total) {
  return { date, inputCount: total, outputCount: 0, totalCount: total };
}

function summary(places, overrides = {}) {
  return {
    version: 2,
    generatedAt: '2026-12-16T12:00:00Z',
    timeZoneId: 'UTC',
    weekStart: '2026-12-14',
    truncated: false,
    usageAvailable: true,
    costAvailable: false,
    totals: {
      inputCount: 1000,
      outputCount: 250,
      cacheReadCount: null,
      cacheCreateCount: null,
      totalCount: 1250,
      turnCount: 2,
      sessionCount: places.length,
      placeCount: places.length,
      untimedCount: 0,
    },
    pace: { available: true, countsPerHour: 21 },
    spike: { available: false, medianCount: null, comparedCount: places.filter((row) => row.id).length },
    cache: { readCount: null },
    days: [
      day('2026-12-14', 1250),
      day('2026-12-15', 0),
      day('2026-12-16', 0),
      day('2026-12-17', 0),
      day('2026-12-18', 0),
      day('2026-12-19', 0),
      day('2026-12-20', 0),
    ],
    quotas: [],
    places,
    ...overrides,
  };
}

test('buildCard makes one row per place, drops paths and prices, and says cost is unavailable', () => {
  const card = lib.buildCard(summary([
    place(id('a'), { totalCount: 100, inputCount: 80, outputCount: 20 }),
    place(id('b'), {
      place: 'pylon · fix-a',
      agents: ['claude', 'codex'],
      totalCount: 400000,
      inputCount: 300000,
      outputCount: 100000,
      cacheReadCount: 60000000,
      cacheCreateCount: 700000,
      sessionCount: 14,
      dayCounts: [100000, 300000, 0, 0, 0, 0, 0],
      spike: true,
      cacheHeavy: true,
      sessions: [
        session({ agent: 'codex', totalCount: 1000, inputCount: 900, outputCount: 100 }),
        session({ totalCount: 399000, inputCount: 299100, outputCount: 99900, cacheReadCount: 60000000, subagentCount: 3 }),
        session({ agent: 'not-an-agent', totalCount: 5 }),
      ],
    }),
    // Usage that matched no registered place: no id, so nothing to open and never a mark.
    place(null, { place: 'made-up name', totalCount: 900000, inputCount: 900000, outputCount: 0, spike: true, cacheHeavy: true }),
    place('not-an-id', { totalCount: 9 }),
  ], {
    totals: {
      inputCount: 1200080,
      outputCount: 100020,
      cacheReadCount: null,
      cacheCreateCount: null,
      totalCount: 1300100,
      turnCount: 4,
      sessionCount: 16,
      placeCount: 3,
      untimedCount: 65,
    },
    spike: { available: true, medianCount: 50000, comparedCount: 5 },
    cache: { readCount: 100000000 },
    quotas: [
      { agent: 'claude', fiveHourPercent: null, sevenDayPercent: null, fiveHourExhausts: false, sevenDayExhausts: false },
    ],
  }));

  assert.deepEqual(card.items.map((item) => item.totalCount), [900000, 400000, 100]);
  const [unmatched, marked, quiet] = card.items;
  assert.equal(unmatched.id, null);
  assert.equal(unmatched.place, '알 수 없는 작업');
  assert.equal(unmatched.spike, false);
  assert.equal(unmatched.cacheHeavy, false);
  assert.deepEqual(unmatched.notes, []);

  assert.equal(marked.id, id('b'));
  assert.equal(marked.place, 'pylon · fix-a');
  assert.equal(marked.agentLabel, 'claude · codex');
  assert.equal(marked.sessionLabel, '세션 14개');
  assert.equal(marked.cacheLabel, '캐시 읽기 60,000,000');
  assert.equal(marked.spike, true);
  assert.equal(marked.cacheHeavy, true);
  // Each mark says what it was measured against.
  assert.equal(marked.notes[0], '이번 주 사용량의 31%를 썼습니다 · 등록된 작업 중앙값의 8배');
  assert.equal(marked.notes[1], '보낸 입력의 98%가 캐시 다시 읽기입니다 · 이번 주 캐시 읽기의 60%');
  // Sessions sit inside the place, largest first, with no id of their own.
  assert.deepEqual(marked.sessions.map((row) => row.totalLabel), ['399,000', '1,000']);
  assert.equal(marked.sessions[0].subagentLabel, '하위 에이전트 3개 포함');
  assert.equal(marked.sessions[0].lastAt, '2026-12-14T10:00:00Z');
  assert.equal(marked.sessions[1].cacheLabel, '캐시 알 수 없음');
  assert.equal('id' in marked.sessions[0], false);
  assert.equal(marked.moreSessions, 12);
  assert.deepEqual(marked.days.map((bar) => bar.label), ['월', '화', '수', '목', '금', '토', '일']);
  assert.deepEqual(marked.days.slice(0, 3).map((bar) => bar.height), [33, 100, 0]);

  assert.deepEqual(quiet.notes, []);
  assert.equal(quiet.moreSessions, 0);

  // The sidebar badge counts marked rows only.
  assert.equal(card.badgeCount, 1);
  assert.equal(card.totals.cacheLabel, '알 수 없음');
  assert.equal(card.costLabel, '추정 비용 없음');
  assert.equal(card.days[0].label, '월');
  assert.equal(card.days[0].height, 100);
  assert.equal(card.quotas[0].fiveHourLabel.includes('모릅니다'), true);
  assert.match(card.message, /날짜를 나누지 못한/);
  const encoded = JSON.stringify(card);
  assert.equal(encoded.includes('SECRETUSER'), false);
  assert.equal(encoded.includes('must-not-leak'), false);
  assert.equal(encoded.includes('accessToken'), false);
  assert.equal(encoded.includes('projectId'), false);
  assert.equal(encoded.includes('estimatedCost'), false);
  assert.equal(encoded.includes('45.61'), false);
  assert.equal(encoded.includes('"path"'), false);
  assert.equal(encoded.includes('session.jsonl'), false);
  assert.equal(encoded.includes('made-up name'), false);
  assert.ok(Buffer.byteLength(encoded) < lib.MAX_SNAPSHOT_BYTES);
  assert.ok(lib.MAX_SNAPSHOT_BYTES < 5 * 1024 * 1024);
});

test('a week with no marked place has an empty badge, and too few places says so', () => {
  const card = lib.buildCard(summary([
    place(id('a')),
    place(id('b'), { totalCount: 900, inputCount: 900, outputCount: 0 }),
    place(null, { totalCount: 800, inputCount: 800, outputCount: 0 }),
  ]));
  assert.equal(card.status, 'ok');
  assert.equal(card.badgeCount, 0);
  assert.equal(card.items.length, 3);
  assert.equal(card.message, '등록된 작업이 2곳뿐이라 급증은 비교하지 않습니다.');

  // Nothing registered was used: there is nothing to compare, and nothing to say about it.
  assert.equal(lib.buildCard(summary([place(null)])).message, '');
});

test('a grok quota and a grok session are drawn like the other agents', () => {
  const card = lib.buildCard(summary([
    place(id('a'), {
      agents: ['claude', 'grok'],
      sessions: [session({ agent: 'grok', totalCount: 900, inputCount: 800, outputCount: 100 }), session({ totalCount: 350, inputCount: 200, outputCount: 150 })],
    }),
  ], {
    quotas: [{
      agent: 'grok',
      fiveHourPercent: 12,
      sevenDayPercent: 30,
      fiveHourResetsAt: '2026-12-16T15:00:00+00:00',
      sevenDayResetsAt: null,
      planName: 'SuperGrok',
      fiveHourDepletesAt: null,
      sevenDayDepletesAt: null,
      fiveHourExhausts: false,
      sevenDayExhausts: false,
    }],
  }));
  assert.equal(card.quotas.length, 1);
  assert.equal(card.quotas[0].agent, 'grok');
  assert.match(card.quotas[0].fiveHourLabel, /^5시간 12%/);
  assert.match(card.quotas[0].sevenDayLabel, /^7일 30%/);
  assert.equal(card.items[0].agentLabel, 'claude · grok');
  assert.deepEqual(card.items[0].sessions.map((row) => row.agent), ['grok', 'claude']);
});

test('a place lists at most ten sessions and says how many are left out', () => {
  const sessions = [];
  for (let i = 0; i < 15; i += 1) sessions.push(session({ totalCount: 100 + i, inputCount: 100 + i, outputCount: 0 }));
  const card = lib.buildCard(summary([place(id('a'), { sessions, sessionCount: 40 })]));
  assert.equal(card.items[0].sessions.length, 10);
  assert.equal(card.items[0].sessions[0].totalLabel, '114');
  assert.equal(card.items[0].sessionCount, 40);
  assert.equal(card.items[0].moreSessions, 30);
});

test('a summary in an older or a newer format is not drawn, and each gets its own message', () => {
  // What the app wrote before places: a flat list of sessions, with marks on nearly every row.
  const older = lib.buildCard({
    version: 1,
    days: [],
    totals: { inputCount: 5, outputCount: 5, totalCount: 10, sessionCount: 1, untimedCount: 0 },
    sessions: [{ id: id('a'), agent: 'claude', place: 'pylon', inputCount: 5, outputCount: 5, totalCount: 10, spike: true, cacheHeavy: true }],
  });
  assert.equal(older.status, 'unsupported');
  assert.match(older.message, /이전 형식/);
  assert.match(older.message, /Pylon을 업데이트/);
  assert.equal(older.items.length, 0);
  assert.equal(older.badgeCount, 0);
  assert.equal(older.totals.totalCount, 0);

  const newer = lib.buildCard(summary([place(id('a'), { spike: true })], { version: 3 }));
  assert.equal(newer.status, 'unsupported');
  assert.match(newer.message, /새 형식/);
  assert.match(newer.message, /플러그인을 업데이트/);
  assert.equal(newer.items.length, 0);
  assert.equal(newer.badgeCount, 0);

  assert.match(lib.buildCard({ places: [], days: [] }).message, /읽지 못하는 요약/);
  assert.match(lib.buildCard({ version: '2', places: [], days: [] }).message, /읽지 못하는 요약/);
  assert.match(lib.buildCard({ version: 2, days: [] }).message, /읽지 못하는 요약/);
  assert.equal(lib.SUPPORTED_VERSION, 2);
});

test('unavailable usage and a missing summary each get their own message', () => {
  assert.match(lib.buildCard(null).message, /기다리는 중/);
  assert.equal(lib.buildCard(null).costLabel, '추정 비용 없음');
  assert.match(lib.buildCard({ unreadable: true }).message, /읽지 못했습니다/);
  const missing = lib.buildCard(summary([], { usageAvailable: false, totals: {
    inputCount: 0, outputCount: 0, cacheReadCount: null, cacheCreateCount: null,
    totalCount: 0, turnCount: 0, sessionCount: 0, placeCount: 0, untimedCount: 0,
  }, pace: { available: false, countsPerHour: null } }));
  assert.equal(missing.status, 'unavailable');
  assert.match(missing.message, /읽지 못했습니다/);
  assert.equal(missing.quotaMessage, '한도 정보를 아직 받지 못했습니다.');

  // Two different reasons a week is partly shown.
  const many = lib.buildCard(summary([place(id('a'))], { truncated: true, totals: {
    inputCount: 5000, outputCount: 0, cacheReadCount: null, cacheCreateCount: null,
    totalCount: 5000, turnCount: 9, sessionCount: 30, placeCount: 25, untimedCount: 0,
  } }));
  assert.equal(many.status, 'truncated');
  assert.match(many.message, /사용량이 큰 1곳만/);
  const partial = lib.buildCard(summary([place(id('a'))], { truncated: true }));
  assert.match(partial.message, /일부만 읽었습니다/);
});

test('a quota is called safe only when its reset time is known and still ahead', () => {
  const quota = (overrides) => ({
    agent: 'claude',
    fiveHourPercent: 50,
    sevenDayPercent: 10,
    fiveHourResetsAt: null,
    sevenDayResetsAt: null,
    planName: null,
    fiveHourDepletesAt: null,
    sevenDayDepletesAt: null,
    fiveHourExhausts: false,
    sevenDayExhausts: false,
    ...overrides,
  });
  const labels = (row) => lib.buildCard(summary([], { quotas: [row] })).quotas[0];

  // No reset time: the core could not project anything, so the pace is unknown.
  const unknown = labels(quota());
  assert.equal(unknown.fiveHourLabel, '5시간 50% · 소진 시점을 계산할 수 없습니다');
  assert.equal(unknown.sevenDayLabel, '7일 10% · 소진 시점을 계산할 수 없습니다');

  // The reset had already passed when the summary was made: the percent is stale.
  const stale = labels(quota({ fiveHourResetsAt: '2026-12-16T11:00:00+00:00' }));
  assert.match(stale.fiveHourLabel, /계산할 수 없습니다/);

  // Reset ahead, and the core found no depletion before it.
  const safe = labels(quota({ sevenDayResetsAt: '2026-12-19T12:00:00.1234567+00:00' }));
  assert.match(safe.sevenDayLabel, /닿지 않을 속도/);

  const hot = labels(quota({
    fiveHourResetsAt: '2026-12-16T14:30:00+00:00',
    fiveHourDepletesAt: '2026-12-16T14:00:00+00:00',
    fiveHourExhausts: true,
  }));
  assert.match(hot.fiveHourLabel, /닿을 수 있음/);
});

test('a byte budget drops the tail and stays under the cap', () => {
  const places = [];
  for (let i = 0; i < 20; i += 1) {
    places.push(place('ul_' + i.toString(16).padStart(20, '0'), {
      place: '프로젝트'.repeat(12) + i,
      totalCount: 1000 - i,
      inputCount: 1000 - i,
      outputCount: 0,
      spike: i >= 18,
    }));
  }
  const full = lib.buildCard(summary(places));
  assert.equal(full.badgeCount, 2);
  const fullBytes = Buffer.byteLength(JSON.stringify(full));
  const budget = Math.floor(fullBytes * 0.6);
  const card = lib.buildCard(summary(places), { maxBytes: budget });
  assert.ok(Buffer.byteLength(JSON.stringify(card)) <= budget);
  assert.ok(card.items.length > 0);
  assert.ok(card.items.length < full.items.length);
  assert.match(card.message, /용량 한도/);
  assert.equal(card.status, 'truncated');
  // The dropped rows were the marked ones, and the badge does not count rows that are not shown.
  assert.equal(card.badgeCount, 0);
});

test('a place that looks like a path is not shown', () => {
  const card = lib.buildCard(summary([
    place(id('c'), { place: '/home/SECRETUSER/pylon' }),
  ]));
  assert.equal(card.items[0].place, '알 수 없는 작업');
  // The name is hidden, but the place is registered and can still be opened.
  assert.equal(card.items[0].id, id('c'));
  assert.equal(JSON.stringify(card).includes('SECRETUSER'), false);
});

test('data files must stay inside the plugin data directory', () => {
  const dir = path.join('/tmp', 'plugin-data', 'usage-ledger');
  assert.equal(lib.isInsideDataDir(dir, path.join(dir, 'summary.json')), true);
  assert.equal(lib.isInsideDataDir(dir, path.join(dir, '..', 'state.json')), false);
  assert.equal(lib.isUsageId('ul_' + 'a'.repeat(20)), true);
  assert.equal(lib.isUsageId('../etc/passwd'), false);
});

test('sensitive environment names are the ones that carry credentials', () => {
  assert.equal(lib.isSensitiveEnvName('GH_TOKEN'), true);
  assert.equal(lib.isSensitiveEnvName('PYLON_PLUGIN_DATA_DIR'), false);
});

test('the plugin source does not call the network or read Pylon internals', () => {
  const files = ['main.js', 'lib.js', 'ui/index.html'].map((name) => fs.readFileSync(path.join(pluginDir, name), 'utf8'));
  const src = files.join('\n');
  for (const banned of [
    'child_process', 'node:http', 'node:https', 'node:net', 'fetch(', 'XMLHttpRequest',
    'undici', 'axios', 'WebSocket', 'state.json', '.credentials', 'gh ', 'glab',
  ]) {
    assert.equal(src.includes(banned), false, banned);
  }
  assert.equal(files[2].includes('http://'), false);
  assert.equal(files[2].includes('https://'), false);
  assert.match(files[0], /summary\.json/);
  assert.match(files[0], /items\.json/);
  assert.match(files[2], /open-usage/);
  assert.match(files[2], /id: item\.id/);
  assert.equal(files[2].includes('accessToken'), false);
  // The page builds rows with textContent, and a place is expanded with a real button.
  assert.equal(files[2].includes('innerHTML'), false);
  assert.equal(files[2].includes('insertAdjacentHTML'), false);
  assert.match(files[2], /el\('button', 'toggle'\)/);
  assert.match(files[2], /aria-expanded/);
  assert.match(files[2], /aria-controls/);
});

test('main.js writes only items.json from the summary', async () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'usage-ledger-plugin-'));
  const summaryPath = path.join(dir, 'summary.json');
  fs.writeFileSync(summaryPath, JSON.stringify(summary([
    place(id('e'), { path: '/home/SECRETUSER/wt', accessToken: 'must-not-leak' }),
  ])));
  const child = spawn(process.execPath, ['main.js'], {
    cwd: pluginDir,
    env: { ...process.env, PYLON_PLUGIN_DATA_DIR: dir, GH_TOKEN: 'nope', PYLON_API_TOKEN: 'nope' },
    stdio: ['pipe', 'pipe', 'pipe'],
  });
  try {
    const itemsPath = path.join(dir, 'items.json');
    const started = Date.now();
    while (!fs.existsSync(itemsPath)) {
      if (Date.now() - started > 5000) throw new Error('items.json was not written');
      await new Promise((resolve) => setTimeout(resolve, 50));
    }
    const card = JSON.parse(fs.readFileSync(itemsPath, 'utf8'));
    assert.equal(card.items.length, 1);
    assert.equal(card.items[0].id, id('e'));
    assert.equal(card.items[0].sessions.length, 1);
    assert.equal(card.version, 2);
    assert.equal(card.costLabel, '추정 비용 없음');
    const encoded = JSON.stringify(card);
    assert.equal(encoded.includes('SECRETUSER'), false);
    assert.equal(encoded.includes('must-not-leak'), false);
    assert.equal(encoded.includes('nope'), false);
    const names = fs.readdirSync(dir).filter((name) => !name.endsWith('.tmp'));
    assert.deepEqual(names.sort(), ['items.json', 'summary.json']);
  } finally {
    child.kill('SIGTERM');
    await new Promise((resolve) => child.once('exit', resolve));
  }
});
