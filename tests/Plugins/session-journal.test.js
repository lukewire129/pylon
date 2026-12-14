'use strict';
// Run: node --test tests/Plugins/*.test.js
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const lib = require('../../src/Pylon/Assets/plugins/session-journal/lib.js');

const pluginDir = path.join(__dirname, '../../src/Pylon/Assets/plugins/session-journal');

function summary(overrides = {}) {
  return {
    version: 1,
    generatedAt: '2026-12-15T08:00:00+09:00',
    day: '2026-12-14',
    timeZoneId: 'Korea Standard Time',
    truncated: false,
    counts: { done: 1, unfinished: 1, waiting: 1 },
    quotas: [],
    sessions: [
      session('s:done', 'done', 'completed', '2026-12-14T11:00:00+09:00', 'Shipped the fix'),
      session('s:left', 'unfinished', 'running', '2026-12-14T16:00:00+09:00', 'Still editing'),
      session('s:ask', 'waiting', 'waiting', '2026-12-14T18:00:00+09:00', 'Which file should I edit?'),
    ],
    ...overrides,
  };
}

function session(id, state, status, at, text) {
  return {
    id,
    sessionId: id.slice(2),
    worktreeId: 'wt-1',
    projectId: 'proj-1',
    placeName: 'feat-briefing',
    projectName: 'pylon',
    agent: 'claude',
    state,
    status,
    summary: text,
    startedAt: '2026-12-14T09:00:00+09:00',
    lastActivityAt: at,
    completedAt: state === 'done' ? at : null,
    token: 'must-not-leak',
  };
}

test('buildCard orders waiting, then unfinished, then done, and badges the open ones', () => {
  const card = lib.buildCard(summary());
  assert.deepEqual(card.items.map((item) => item.id), ['s:ask', 's:left', 's:done']);
  assert.equal(card.badgeCount, 2);
  assert.deepEqual(card.counts, { done: 1, unfinished: 1, waiting: 1 });
  assert.equal(card.status, 'ok');
  assert.equal(card.dayLabel, '2026년 12월 14일');
  assert.equal(card.items[0].title, 'Which file should I edit?');
});

test('buildCard drops worktree ids and credential fields from the card payload', () => {
  const card = lib.buildCard(summary());
  const encoded = JSON.stringify(card);
  assert.equal(encoded.includes('must-not-leak'), false);
  assert.equal(encoded.includes('worktreeId'), false);
  assert.equal(encoded.includes('wt-1'), false);
  assert.equal(encoded.includes('token'), false);
  assert.equal(card.items[0].id, 's:ask');
});

test('empty day is a briefing with nothing to open', () => {
  const card = lib.buildCard(summary({
    sessions: [],
    counts: { done: 0, unfinished: 0, waiting: 0 },
  }));
  assert.equal(card.status, 'empty');
  assert.equal(card.badgeCount, 0);
  assert.equal(card.items.length, 0);
  assert.match(card.message, /어제 기록된 세션이 없습니다/);
});

test('missing summary, unreadable summary, and a newer version each get their own message', () => {
  assert.match(lib.buildCard(null).message, /기다리는 중/);
  assert.match(lib.buildCard({ unreadable: true }).message, /읽지 못했습니다/);
  assert.match(lib.buildCard({ version: 2, sessions: [] }).message, /읽지 못하는 요약/);
  assert.equal(lib.buildCard({ version: 2, sessions: [] }).badgeCount, 0);
});

test('quotas keep percents and plan name, and drop anything else', () => {
  const card = lib.buildCard(summary({
    sessions: [],
    quotas: [{
      agent: 'Claude Code',
      fiveHourPercent: 42.2,
      sevenDayPercent: 80,
      fiveHourResetsAt: '2026-12-15T12:00:00+09:00',
      sevenDayResetsAt: null,
      planName: 'Pro',
      accessToken: 'secret-value',
    }],
  }));
  assert.equal(card.quotas.length, 1);
  assert.equal(card.quotas[0].fiveHourPercent, 42);
  assert.equal(card.quotas[0].sevenDayPercent, 80);
  assert.equal(card.quotas[0].planName, 'Pro');
  assert.equal(JSON.stringify(card.quotas).includes('secret-value'), false);
  assert.equal(JSON.stringify(card.quotas).includes('accessToken'), false);
  assert.equal(lib.quotaLabel(card.quotas[0]), 'Claude Code (Pro) · 5시간 42% · 7일 80%');
});

test('a percent outside 0-100 is not shown as a number', () => {
  const card = lib.buildCard(summary({
    quotas: [{ agent: 'Codex', fiveHourPercent: 150, sevenDayPercent: -1, planName: '' }],
  }));
  assert.equal(card.quotas[0].fiveHourPercent, null);
  assert.equal(card.quotas[0].sevenDayPercent, null);
});

test('truncated summaries say so, and unknown session states are skipped', () => {
  const card = lib.buildCard(summary({
    truncated: true,
    sessions: [session('s:nope', 'blocked', 'running', '2026-12-14T12:00:00+09:00', 'nope')],
  }));
  assert.equal(card.items.length, 0);
  assert.match(lib.buildCard(summary({ truncated: true })).message, /일부만/);
});

test('data files must stay inside the plugin data directory', () => {
  const dir = path.join('/tmp', 'plugin-data', 'session-journal');
  assert.equal(lib.isInsideDataDir(dir, path.join(dir, 'summary.json')), true);
  assert.equal(lib.isInsideDataDir(dir, path.join(dir, '..', 'state.json')), false);
  assert.equal(lib.isInsideDataDir(dir, path.join(dir, '..', '..', '.claude', '.credentials.json')), false);
});

test('sensitive environment names are the ones that carry credentials', () => {
  assert.equal(lib.isSensitiveEnvName('PYLON_API_TOKEN'), true);
  assert.equal(lib.isSensitiveEnvName('ANTHROPIC_API_KEY'), true);
  assert.equal(lib.isSensitiveEnvName('GITHUB_TOKEN'), true);
  assert.equal(lib.isSensitiveEnvName('PATH'), false);
  assert.equal(lib.isSensitiveEnvName('PYLON_PLUGIN_DATA_DIR'), false);
  assert.equal(lib.isSensitiveEnvName('HOME'), false);
});

test('the plugin source does not call the network or read Pylon internals', () => {
  const files = ['main.js', 'lib.js', 'ui/index.html'].map((name) => fs.readFileSync(path.join(pluginDir, name), 'utf8'));
  const src = files.join('\n');
  for (const banned of [
    'child_process', 'node:http', 'node:https', 'node:net', 'fetch(', 'XMLHttpRequest',
    'undici', 'axios', 'WebSocket', 'state.json', '.credentials', 'PYLON_API_TOKEN', 'runtime.json',
  ]) {
    assert.equal(src.includes(banned), false, banned);
  }
  assert.equal(files[2].includes('http://'), false);
  assert.equal(files[2].includes('https://'), false);
  assert.match(files[0], /summary\.json/);
  assert.match(files[0], /items\.json/);
  assert.match(files[0], /isSensitiveEnvName/);
  assert.match(files[2], /open-place/);
});
