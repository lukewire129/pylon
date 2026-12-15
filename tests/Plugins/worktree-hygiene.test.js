'use strict';
// Run: node --test tests/Plugins/worktree-hygiene.test.js
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { spawn } = require('node:child_process');
const lib = require('../../plugins/worktree-hygiene/lib.js');

const pluginDir = path.join(__dirname, '../../plugins/worktree-hygiene');
const NOW = Date.parse('2026-12-14T12:00:00Z');

function row(id, overrides = {}) {
  return {
    id,
    projectId: 'proj-test',
    projectName: 'pylon',
    branch: 'feature',
    grade: 'safe',
    action: 'remove',
    reasons: [],
    isMain: false,
    folderMissing: false,
    locked: false,
    isOpen: false,
    isRunning: false,
    uncommittedCount: 0,
    unpushedCount: 0,
    merged: true,
    baseBranch: 'main',
    sizeBytes: 2048,
    sizeMeasuredAt: '2026-12-14T09:00:00Z',
    lastActivityAt: '2026-12-11T09:00:00Z',
    path: '/home/SECRETUSER/repo',
    accessToken: 'must-not-leak',
    ...overrides,
  };
}

function summary(worktrees, overrides = {}) {
  return {
    version: 1,
    generatedAt: '2026-12-14T12:00:00Z',
    truncated: false,
    totals: {
      worktreeCount: worktrees.length,
      candidateCount: worktrees.filter((item) => item.action === 'remove' || item.action === 'prune').length,
      reclaimableBytes: worktrees.filter((item) => item.action === 'remove').reduce((sum, item) => sum + (item.sizeBytes || 0), 0),
    },
    worktrees,
    ...overrides,
  };
}

test('a worktree git no longer lists is offered as a leftover to clean', () => {
  const card = lib.buildCard(summary([
    row('wt_' + 'd'.repeat(20), { grade: 'caution', action: 'prune', reasons: ['unlisted'], branch: 'ghost', sizeBytes: 0 }),
  ]), { nowMs: NOW });

  assert.equal(card.items[0].canPropose, true);
  assert.equal(card.items[0].actionLabel, '남은 항목 정리');
  assert.equal(card.items[0].reasonText, 'Git 목록에 없음');
});

test('buildCard keeps candidates first and drops paths and credentials', () => {
  const card = lib.buildCard(summary([
    row('wt_' + 'a'.repeat(20), { grade: 'blocked', action: 'none', reasons: ['dirty'], branch: 'dirty', sizeBytes: 9 }),
    row('wt_' + 'b'.repeat(20), { grade: 'safe', action: 'remove', branch: 'merged', sizeBytes: 4096 }),
    row('wt_' + 'c'.repeat(20), { grade: 'caution', action: 'prune', reasons: ['missing'], branch: 'gone', sizeBytes: 0 }),
  ]), { nowMs: NOW });

  assert.deepEqual(card.items.map((item) => item.branch), ['merged', 'gone', 'dirty']);
  assert.equal(card.badgeCount, 2);
  assert.equal(card.items[0].canPropose, true);
  assert.equal(card.items[0].actionLabel, '정리 제안');
  assert.equal(card.items[1].actionLabel, '등록만 정리');
  assert.equal(card.items[2].canPropose, false);
  assert.equal(card.items[2].reasonText, '정리할 수 없는 이유: 커밋하지 않은 변경');
  assert.equal(card.items[0].ageLabel, '3일 전');
  const encoded = JSON.stringify(card);
  assert.equal(encoded.includes('SECRETUSER'), false);
  assert.equal(encoded.includes('must-not-leak'), false);
  assert.equal(encoded.includes('accessToken'), false);
  assert.equal(encoded.includes('"path"'), false);
  assert.ok(Buffer.byteLength(encoded) < lib.MAX_SNAPSHOT_BYTES);
  assert.ok(lib.MAX_SNAPSHOT_BYTES < 5 * 1024 * 1024);
});

test('a row that cannot be cleaned says why, and what frees it only when that is all it takes', () => {
  const blocked = (reasons, facts = {}) => lib.buildCard(summary([
    row('wt_' + 'e'.repeat(20), { grade: 'blocked', action: 'none', reasons, ...facts }),
  ]), { nowMs: NOW }).items[0];

  const inUse = blocked(['running', 'open'], { isOpen: true, isRunning: true });
  assert.equal(inUse.canPropose, false);
  assert.match(inUse.reasonText, /^정리할 수 없는 이유: 에이전트 실행 중 · 열려 있는 작업\. 에이전트를 끝내고/);

  // Closing the terminal would not be enough for these, so the row must not promise it.
  for (const facts of [{ uncommittedCount: 2 }, { uncommittedCount: null }, { unpushedCount: 1 }, { merged: false }, { isMain: true }]) {
    assert.doesNotMatch(blocked(['open'], facts).reasonText, /닫으면 정리할 수 있습니다/);
  }
  assert.doesNotMatch(blocked(['open', 'dirty']).reasonText, /닫으면 정리할 수 있습니다/);
  assert.equal(blocked([]).reasonText, '지금은 정리할 수 없습니다.');
});

test('a row can be opened unless its folder is gone', () => {
  const card = lib.buildCard(summary([
    row('wt_' + '1'.repeat(20), { branch: 'clean' }),
    row('wt_' + '2'.repeat(20), { branch: 'busy', grade: 'blocked', action: 'none', reasons: ['running', 'open'] }),
    row('wt_' + '3'.repeat(20), { branch: 'gone', grade: 'caution', action: 'prune', reasons: ['missing'] }),
    row('wt_' + '4'.repeat(20), { branch: 'ghost', grade: 'caution', action: 'prune', reasons: ['unlisted'] }),
  ]), { nowMs: NOW });

  const canOpen = Object.fromEntries(card.items.map((item) => [item.branch, item.canOpen]));
  assert.deepEqual(canOpen, { clean: true, busy: true, gone: false, ghost: false });
});

test('a byte budget drops the tail and stays under the cap', () => {
  const worktrees = [];
  for (let i = 0; i < 30; i += 1) {
    worktrees.push(row('wt_' + i.toString(16).padStart(20, '0'), {
      branch: '브랜치'.repeat(40) + i,
      projectName: '프로젝트'.repeat(20),
      grade: i === 0 ? 'safe' : 'blocked',
      action: i === 0 ? 'remove' : 'none',
      reasons: i === 0 ? [] : ['dirty'],
    }));
  }
  const card = lib.buildCard(summary(worktrees), { nowMs: NOW, maxBytes: 2500 });
  assert.ok(Buffer.byteLength(JSON.stringify(card)) <= 2500);
  assert.ok(card.items.some((item) => item.action === 'remove'));
  assert.match(card.message, /용량 한도/);
  assert.equal(card.status, 'truncated');
});

test('missing, unreadable, and a newer version each get their own message', () => {
  assert.match(lib.buildCard(null).message, /기다리는 중/);
  assert.match(lib.buildCard({ unreadable: true }).message, /읽지 못했습니다/);
  assert.match(lib.buildCard({ version: 2, worktrees: [] }).message, /읽지 못하는 요약/);
  assert.equal(lib.buildCard({ version: 2, worktrees: [] }).badgeCount, 0);
});

test('an unknown reason and a bad id are not shown', () => {
  const card = lib.buildCard(summary([
    row('not-an-id'),
    row('wt_' + 'd'.repeat(20), { reasons: ['token', 'dirty'], grade: 'blocked', action: 'none' }),
  ]), { nowMs: NOW });
  assert.equal(card.items.length, 1);
  assert.deepEqual(card.items[0].reasons.map((reason) => reason.code), ['dirty']);
  assert.equal(JSON.stringify(card).includes('token'), false);
});

test('data files must stay inside the plugin data directory', () => {
  const dir = path.join('/tmp', 'plugin-data', 'worktree-hygiene');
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
  assert.match(files[2], /remove-worktree/);
  assert.match(files[2], /id: item\.id/);
});

test('main.js writes only items.json from the summary', async () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'hygiene-plugin-'));
  const summaryPath = path.join(dir, 'summary.json');
  fs.writeFileSync(summaryPath, JSON.stringify(summary([
    row('wt_' + 'e'.repeat(20), { path: '/home/SECRETUSER/wt' }),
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
    assert.equal(card.items[0].id, 'wt_' + 'e'.repeat(20));
    assert.equal(JSON.stringify(card).includes('SECRETUSER'), false);
    const names = fs.readdirSync(dir).filter((name) => !name.endsWith('.tmp'));
    assert.deepEqual(names.sort(), ['items.json', 'summary.json']);
  } finally {
    child.kill('SIGTERM');
    await new Promise((resolve) => child.once('exit', resolve));
  }
});
