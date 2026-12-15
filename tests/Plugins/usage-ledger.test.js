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

function session(id, overrides = {}) {
  return {
    id,
    agent: 'claude',
    place: 'pylon',
    inputCount: 1000,
    outputCount: 250,
    cacheReadCount: null,
    cacheCreateCount: null,
    totalCount: 1250,
    turnCount: 2,
    spike: false,
    cacheHeavy: false,
    lastAt: '2026-12-14T10:00:00Z',
    path: '/home/SECRETUSER/repo/session.jsonl',
    accessToken: 'must-not-leak',
    estimatedCost: 45.61,
    ...overrides,
  };
}

function day(date, total) {
  return { date, inputCount: total, outputCount: 0, totalCount: total };
}

function summary(sessions, overrides = {}) {
  return {
    version: 1,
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
      sessionCount: sessions.length,
      untimedCount: 0,
    },
    pace: { available: true, countsPerHour: 21 },
    spike: { available: false, medianCount: null },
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
    sessions,
    ...overrides,
  };
}

test('buildCard keeps counts, drops paths and prices, and says cost is unavailable', () => {
  const card = lib.buildCard(summary([
    session('ul_' + 'a'.repeat(20), { totalCount: 100, inputCount: 80, outputCount: 20 }),
    session('ul_' + 'b'.repeat(20), { agent: 'codex', place: 'pylon', totalCount: 4000, inputCount: 3000, outputCount: 1000, spike: true, cacheReadCount: 90000, cacheHeavy: true }),
    session('not-an-id', { totalCount: 9 }),
  ], {
    totals: {
      inputCount: 3080,
      outputCount: 1020,
      cacheReadCount: null,
      cacheCreateCount: null,
      totalCount: 4100,
      turnCount: 4,
      sessionCount: 2,
      untimedCount: 65,
    },
    spike: { available: false, medianCount: null },
    quotas: [
      { agent: 'claude', fiveHourPercent: null, sevenDayPercent: null, fiveHourExhausts: false, sevenDayExhausts: false },
    ],
  }));

  assert.deepEqual(card.items.map((item) => item.totalCount), [4000, 100]);
  assert.equal(card.items[0].spike, true);
  assert.equal(card.items[0].cacheLabel, '캐시 읽기 90,000');
  assert.equal(card.totals.cacheLabel, '알 수 없음');
  assert.equal(card.costLabel, '추정 비용 없음');
  assert.equal(card.days[0].label, '월');
  assert.equal(card.days[0].height, 100);
  assert.equal(card.quotas[0].fiveHourLabel.includes('모릅니다'), true);
  assert.match(card.message, /날짜를 나누지 못한/);
  assert.match(card.message, /급증은 표시하지 않습니다/);
  const encoded = JSON.stringify(card);
  assert.equal(encoded.includes('SECRETUSER'), false);
  assert.equal(encoded.includes('must-not-leak'), false);
  assert.equal(encoded.includes('accessToken'), false);
  assert.equal(encoded.includes('estimatedCost'), false);
  assert.equal(encoded.includes('45.61'), false);
  assert.equal(encoded.includes('"path"'), false);
  assert.equal(encoded.includes('session.jsonl'), false);
  assert.ok(Buffer.byteLength(encoded) < lib.MAX_SNAPSHOT_BYTES);
  assert.ok(lib.MAX_SNAPSHOT_BYTES < 5 * 1024 * 1024);
});

test('unavailable usage and a missing summary each get their own message', () => {
  assert.match(lib.buildCard(null).message, /기다리는 중/);
  assert.equal(lib.buildCard(null).costLabel, '추정 비용 없음');
  assert.match(lib.buildCard({ unreadable: true }).message, /읽지 못했습니다/);
  assert.match(lib.buildCard({ version: 2, sessions: [], days: [] }).message, /읽지 못하는 요약/);
  const missing = lib.buildCard(summary([], { usageAvailable: false, totals: {
    inputCount: 0, outputCount: 0, cacheReadCount: null, cacheCreateCount: null,
    totalCount: 0, turnCount: 0, sessionCount: 0, untimedCount: 0,
  }, pace: { available: false, countsPerHour: null } }));
  assert.equal(missing.status, 'unavailable');
  assert.match(missing.message, /읽지 못했습니다/);
  assert.equal(missing.quotaMessage, '한도 정보를 아직 받지 못했습니다.');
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
  const sessions = [];
  for (let i = 0; i < 20; i += 1) {
    sessions.push(session('ul_' + i.toString(16).padStart(20, '0'), {
      place: '프로젝트'.repeat(12) + i,
      totalCount: 1000 - i,
      inputCount: 1000 - i,
      outputCount: 0,
    }));
  }
  const full = lib.buildCard(summary(sessions));
  const fullBytes = Buffer.byteLength(JSON.stringify(full));
  const budget = Math.floor(fullBytes * 0.6);
  const card = lib.buildCard(summary(sessions), { maxBytes: budget });
  assert.ok(Buffer.byteLength(JSON.stringify(card)) <= budget);
  assert.ok(card.items.length > 0);
  assert.ok(card.items.length < full.items.length);
  assert.match(card.message, /용량 한도/);
  assert.equal(card.status, 'truncated');
});

test('a place that looks like a path is not shown', () => {
  const card = lib.buildCard(summary([
    session('ul_' + 'c'.repeat(20), { place: '/home/SECRETUSER/pylon' }),
  ]));
  assert.equal(card.items[0].place, '알 수 없는 작업');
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
});

test('main.js writes only items.json from the summary', async () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'usage-ledger-plugin-'));
  const summaryPath = path.join(dir, 'summary.json');
  fs.writeFileSync(summaryPath, JSON.stringify(summary([
    session('ul_' + 'e'.repeat(20), { path: '/home/SECRETUSER/wt', accessToken: 'must-not-leak' }),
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
    assert.equal(card.items[0].id, 'ul_' + 'e'.repeat(20));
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
