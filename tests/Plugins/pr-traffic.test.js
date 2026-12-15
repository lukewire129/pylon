'use strict';
// Run: node --test tests/Plugins/pr-traffic.test.js
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { spawn } = require('node:child_process');
const lib = require('../../plugins/pr-traffic/lib.js');

const pluginDir = path.join(__dirname, '../../plugins/pr-traffic');
const NOW = Date.parse('2026-12-14T12:00:00Z');

function row(id, overrides = {}) {
  return {
    id,
    projectId: 'proj-abcd1234',
    projectName: 'pylon',
    host: 'github',
    hostName: 'github.com',
    repo: 'acme/app',
    number: 9,
    title: 'signal',
    url: 'https://github.com/acme/app/pull/9',
    author: 'me',
    branch: 'feature',
    draft: false,
    fromFork: false,
    ci: 'failure',
    failedChecks: ['build'],
    review: 'changes',
    conflict: true,
    conflictKnown: true,
    mergeState: 'dirty',
    light: 'red',
    reasons: ['conflict', 'ci-failed', 'changes'],
    newlyRed: true,
    action: 'fix',
    worktreeId: 'wt-abcd1234',
    updatedAt: '2026-12-11T09:00:00Z',
    note: 'do not copy this note',
    path: '/home/SECRETUSER/repo',
    accessToken: 'must-not-leak',
    ...overrides,
  };
}

function summary(pullRequests, overrides = {}) {
  return {
    version: 1,
    generatedAt: '2026-12-14T12:00:00Z',
    truncated: false,
    status: 'ok',
    message: '',
    totals: { prCount: pullRequests.length, redCount: 1, yellowCount: 0, greenCount: 0, newlyRedCount: 1 },
    repos: [{ repo: 'acme/app', host: 'github', ok: true, error: null }],
    pullRequests,
    ...overrides,
  };
}

test('buildCard sorts red and newly failed first and drops urls notes and credentials', () => {
  const red = 'pr_' + 'a'.repeat(20);
  const yellow = 'pr_' + 'b'.repeat(20);
  const green = 'pr_' + 'c'.repeat(20);
  const card = lib.buildCard(summary([
    row(green, { light: 'green', action: 'none', ci: 'success', failedChecks: [], review: 'approved', conflict: false, reasons: [], newlyRed: false, number: 3, title: 'ready', updatedAt: '2026-12-14T11:00:00Z' }),
    row(yellow, { light: 'yellow', action: 'none', ci: 'pending', failedChecks: [], review: 'required', conflict: false, conflictKnown: true, reasons: ['ci-pending', 'review-wait'], newlyRed: false, number: 2, title: 'waiting', updatedAt: '2026-12-14T10:00:00Z' }),
    row(red, { title: 'fix ghp_abcdefghijklmnop', number: 9 }),
  ]), { nowMs: NOW });

  assert.deepEqual(card.items.map((item) => item.number), [9, 2, 3]);
  assert.equal(card.badgeCount, 1);
  assert.equal(card.totals.redCount, 1);
  assert.equal(card.items[0].canPropose, true);
  assert.equal(card.items[0].actionLabel, 'CI 수정 시작');
  assert.equal(card.items[0].newlyRed, true);
  assert.equal(card.items[1].canPropose, false);
  assert.equal(card.items[0].checkText, 'build');
  assert.equal(card.items[0].reviewLabel, '변경 요청');
  assert.equal(card.items[0].conflictLabel, '충돌');
  assert.equal(card.items[0].worktreeLinked, true);
  assert.equal(card.items[0].ageLabel, '3일 전');
  assert.equal(card.items[0].title.includes('ghp_'), false);
  assert.match(card.items[0].title, /\[redacted\]/);
  const encoded = JSON.stringify(card);
  assert.equal(encoded.includes('SECRETUSER'), false);
  assert.equal(encoded.includes('must-not-leak'), false);
  assert.equal(encoded.includes('accessToken'), false);
  assert.equal(encoded.includes('do not copy this note'), false);
  assert.equal(encoded.includes('https://'), false);
  assert.equal(encoded.includes('"url"'), false);
  assert.equal(encoded.includes('"path"'), false);
  assert.ok(Buffer.byteLength(encoded) < lib.MAX_SNAPSHOT_BYTES);
  assert.ok(lib.MAX_SNAPSHOT_BYTES < 5 * 1024 * 1024);
});

test('the badge counts rows that are still newly failed, not every red row', () => {
  const fresh = 'pr_' + 'a'.repeat(20);
  const dealtWith = 'pr_' + 'b'.repeat(20);
  const card = lib.buildCard(summary([
    row(dealtWith, { number: 8, newlyRed: false }),
    row(fresh, { number: 9 }),
  ]), { nowMs: NOW });
  assert.equal(card.totals.redCount, 2);
  assert.equal(card.totals.newlyRedCount, 1);
  assert.equal(card.badgeCount, 1);
  assert.deepEqual(card.items.map((item) => item.number), [9, 8]);

  // The core cleared the mark (the row was opened, or the card was closed). It is still red, and no longer counted.
  const later = lib.buildCard(summary([
    row(dealtWith, { number: 8, newlyRed: false }),
    row(fresh, { number: 9, newlyRed: false }),
  ]), { nowMs: NOW });
  assert.equal(later.totals.redCount, 2);
  assert.equal(later.badgeCount, 0);
  assert.equal(later.items.some((item) => item.newlyRed), false);
  assert.equal(later.items.every((item) => item.canPropose), true);
});

test('a byte budget drops the tail and stays under the cap', () => {
  const pullRequests = [];
  for (let i = 0; i < 30; i += 1) {
    pullRequests.push(row('pr_' + i.toString(16).padStart(20, '0'), {
      number: i + 1,
      title: '제목'.repeat(40) + i,
      light: i === 0 ? 'red' : 'green',
      action: i === 0 ? 'fix' : 'none',
      newlyRed: i === 0,
      ci: i === 0 ? 'failure' : 'success',
      failedChecks: i === 0 ? ['build'] : [],
      reasons: i === 0 ? ['ci-failed'] : [],
      conflict: false,
      conflictKnown: true,
      updatedAt: '2026-12-14T11:00:00Z',
    }));
  }
  const card = lib.buildCard(summary(pullRequests), { nowMs: NOW, maxBytes: 2500 });
  assert.ok(Buffer.byteLength(JSON.stringify(card)) <= 2500);
  assert.ok(card.items.some((item) => item.canPropose));
  assert.match(card.message, /용량 한도/);
  assert.equal(card.status, 'truncated');
});

test('missing, unreadable, and a newer version each get their own message', () => {
  assert.match(lib.buildCard(null).message, /기다리는 중/);
  assert.match(lib.buildCard({ unreadable: true }).message, /읽지 못했습니다/);
  assert.match(lib.buildCard({ version: 2, pullRequests: [] }).message, /읽지 못하는 요약/);
  assert.equal(lib.buildCard({ version: 2, pullRequests: [] }).badgeCount, 0);
});

test('an unknown reason and a bad id are not shown', () => {
  const card = lib.buildCard(summary([
    row('not-an-id'),
    row('pr_' + 'd'.repeat(20), { reasons: ['token', 'ci-failed'], number: 4 }),
  ]), { nowMs: NOW });
  assert.equal(card.items.length, 1);
  assert.deepEqual(card.items[0].reasons.map((reason) => reason.code), ['ci-failed']);
  assert.equal(JSON.stringify(card).includes('"token"'), false);
});

test('data files must stay inside the plugin data directory', () => {
  const dir = path.join('/tmp', 'plugin-data', 'pr-traffic');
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
  ]) {
    assert.equal(src.includes(banned), false, banned);
  }
  assert.equal(files[2].includes('http://'), false);
  assert.equal(files[2].includes('https://'), false);
  assert.match(files[0], /summary\.json/);
  assert.match(files[0], /items\.json/);
  assert.match(files[2], /start-agent/);
  assert.match(files[2], /open-pr/);
  assert.match(files[2], /id: id/);
  assert.equal(files[2].includes('url:'), false);
});

test('main.js writes only items.json from the summary', async () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'pr-traffic-plugin-'));
  const summaryPath = path.join(dir, 'summary.json');
  fs.writeFileSync(summaryPath, JSON.stringify(summary([
    row('pr_' + 'e'.repeat(20), { path: '/home/SECRETUSER/wt', accessToken: 'nope' }),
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
    assert.equal(card.items[0].id, 'pr_' + 'e'.repeat(20));
    assert.equal(JSON.stringify(card).includes('SECRETUSER'), false);
    assert.equal(JSON.stringify(card).includes('nope'), false);
    const names = fs.readdirSync(dir).filter((name) => !name.endsWith('.tmp'));
    assert.deepEqual(names.sort(), ['items.json', 'summary.json']);
  } finally {
    child.kill('SIGTERM');
    await new Promise((resolve) => child.once('exit', resolve));
  }
});
