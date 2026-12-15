'use strict';
// Run: node --test tests/Plugins/attention-queue.test.js
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { spawn } = require('node:child_process');
const lib = require('../../plugins/attention-queue/lib.js');

const pluginDir = path.join(__dirname, '../../plugins/attention-queue');
const NOW = Date.parse('2026-12-14T12:00:00Z');

function item(id, overrides = {}) {
  return {
    id,
    worktreeId: 'wt-feature',
    projectId: 'proj-1',
    projectName: 'pylon',
    placeName: 'feature',
    agent: 'claude',
    kind: 'input',
    summary: 'Which file?',
    since: '2026-12-14T11:00:00Z',
    path: '/home/SECRETUSER/repo',
    accessToken: 'must-not-leak',
    ...overrides,
  };
}

function summary(items, overrides = {}) {
  const waiting = items.filter((row) => row.kind === 'permission' || row.kind === 'input').length;
  const unseen = items.filter((row) => row.kind === 'unseen').length;
  return {
    version: 1,
    generatedAt: '2026-12-14T12:00:00Z',
    truncated: false,
    counts: { waiting, unseen },
    items,
    ...overrides,
  };
}

test('buildCard sorts the longest wait first and drops paths and credentials', () => {
  const card = lib.buildCard(summary([
    item('s:new', { since: '2026-12-14T11:50:00Z', summary: 'just now', kind: 'input' }),
    item('s:old', { since: '2026-12-14T09:00:00Z', summary: 'hours ago', kind: 'permission', placeName: 'api' }),
    item('s:done', { since: '2026-12-14T08:00:00Z', summary: 'finished', kind: 'unseen', sinceLabel: 'no' }),
  ]), { nowMs: NOW });

  assert.deepEqual(card.items.map((row) => row.id), ['s:done', 's:old', 's:new']);
  assert.equal(card.badgeCount, 2);
  assert.equal(card.counts.waiting, 2);
  assert.equal(card.counts.unseen, 1);
  assert.equal(card.longest.id, 's:old');
  assert.equal(card.longest.kindLabel, '권한 대기');
  assert.equal(card.items[1].kindLabel, '권한 대기');
  assert.equal(card.items[1].elapsedLabel, '3시간');
  assert.equal(card.items[0].kindLabel, '완료·미확인');
  assert.equal(card.items[2].title, 'pylon / feature');
  const encoded = JSON.stringify(card);
  assert.equal(encoded.includes('SECRETUSER'), false);
  assert.equal(encoded.includes('must-not-leak'), false);
  assert.equal(encoded.includes('accessToken'), false);
  assert.equal(encoded.includes('worktreeId'), false);
  assert.equal(encoded.includes('"path"'), false);
  assert.ok(Buffer.byteLength(encoded) < lib.MAX_SNAPSHOT_BYTES);
  assert.ok(lib.MAX_SNAPSHOT_BYTES < 5 * 1024 * 1024);
});

test('the badge counts waiting rows and an unseen-only queue stays at zero', () => {
  const card = lib.buildCard(summary([
    item('s:done', { kind: 'unseen', since: '2026-12-14T10:00:00Z' }),
  ]), { nowMs: NOW });
  assert.equal(card.badgeCount, 0);
  assert.equal(card.counts.unseen, 1);
  assert.equal(card.longest, null);
  assert.equal(card.items[0].elapsedLabel, '2시간');
});

test('a byte budget drops the tail and stays under the cap', () => {
  const items = [];
  for (let i = 0; i < 40; i += 1) {
    items.push(item('s:' + String(i).padStart(4, '0'), {
      summary: '요약'.repeat(80),
      placeName: '작업'.repeat(20),
      since: new Date(NOW - (40 - i) * 60000).toISOString(),
    }));
  }
  const card = lib.buildCard(summary(items), { nowMs: NOW, maxBytes: 2500 });
  assert.ok(Buffer.byteLength(JSON.stringify(card)) <= 2500);
  assert.equal(card.items[0].id, 's:0000');
  assert.match(card.message, /용량 한도/);
  assert.equal(card.status, 'truncated');
  assert.equal(card.badgeCount, card.items.length);
});

test('missing, unreadable, and a newer version each get their own message', () => {
  assert.match(lib.buildCard(null).message, /기다리는 중/);
  assert.match(lib.buildCard({ unreadable: true }).message, /읽지 못했습니다/);
  assert.match(lib.buildCard({ version: 2, items: [] }).message, /읽지 못하는 요약/);
  assert.equal(lib.buildCard({ version: 2, items: [] }).badgeCount, 0);
});

test('an unknown kind and a path-shaped id are not shown', () => {
  const card = lib.buildCard(summary([
    item('/home/SECRETUSER/repo'),
    item('s:bad', { kind: 'blocked' }),
    item('../etc/passwd', { kind: 'permission' }),
    item('s:ok', { kind: 'permission' }),
  ]), { nowMs: NOW });
  assert.equal(card.items.length, 1);
  assert.equal(card.items[0].id, 's:ok');
  assert.equal(JSON.stringify(card).includes('SECRETUSER'), false);
  assert.equal(JSON.stringify(card).includes('blocked'), false);
});

test('elapsed labels move from just-now to minutes and days', () => {
  assert.equal(lib.elapsedLabel('2026-12-14T11:59:30Z', NOW), '방금');
  assert.equal(lib.elapsedLabel('2026-12-14T11:40:00Z', NOW), '20분');
  assert.equal(lib.elapsedLabel('2026-12-14T09:10:00Z', NOW), '2시간 50분');
  assert.equal(lib.elapsedLabel('2026-12-12T12:00:00Z', NOW), '2일');
  assert.equal(lib.elapsedLabel(null, NOW), '시각 없음');
});

test('data files must stay inside the plugin data directory', () => {
  const dir = path.join('/tmp', 'plugin-data', 'attention-queue');
  assert.equal(lib.isInsideDataDir(dir, path.join(dir, 'summary.json')), true);
  assert.equal(lib.isInsideDataDir(dir, path.join(dir, '..', 'state.json')), false);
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
    '허용', '거부',
  ]) {
    assert.equal(src.includes(banned), false, banned);
  }
  assert.equal(files[2].includes('http://'), false);
  assert.equal(files[2].includes('https://'), false);
  assert.match(files[0], /summary\.json/);
  assert.match(files[0], /items\.json/);
  assert.match(files[2], /open-queue/);
  assert.match(files[2], /id: item\.id/);
});

test('main.js writes only items.json from the summary', async () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'attention-plugin-'));
  const summaryPath = path.join(dir, 'summary.json');
  fs.writeFileSync(summaryPath, JSON.stringify(summary([
    item('s:live', { path: '/home/SECRETUSER/wt' }),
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
    assert.equal(card.items[0].id, 's:live');
    assert.equal(card.badgeCount, 1);
    assert.equal(JSON.stringify(card).includes('SECRETUSER'), false);
    const names = fs.readdirSync(dir).filter((name) => !name.endsWith('.tmp'));
    assert.deepEqual(names.sort(), ['items.json', 'summary.json']);
  } finally {
    child.kill('SIGTERM');
    await new Promise((resolve) => child.once('exit', resolve));
  }
});
