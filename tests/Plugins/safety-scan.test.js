'use strict';
// Run: node --test tests/Plugins/safety-scan.test.js
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { spawn } = require('node:child_process');
const lib = require('../../plugins/safety-scan/lib.js');

const pluginDir = path.join(__dirname, '../../plugins/safety-scan');

function finding(id, overrides = {}) {
  return {
    id,
    severity: 'high',
    rule: 'curl-pipe-shell',
    scope: 'skill',
    scopeName: 'Claude',
    location: 'claude/skills/demo/SKILL.md:2',
    reason: lib.REASONS['curl-pipe-shell'],
    keyName: null,
    path: '/home/SECRETUSER/skills/demo/SKILL.md',
    accessToken: 'sk-AbcdEf1234567890EXTRAEXTRA',
    excerpt: 'SUPERSECRETVALUE999',
    ...overrides,
  };
}

function summary(findings, overrides = {}) {
  return {
    version: 1,
    generatedAt: '2026-12-14T12:00:00Z',
    truncated: false,
    notice: lib.DISCLAIMER,
    projectIncluded: true,
    projectName: 'pylon',
    totals: { fileCount: 2, findingCount: findings.length, highCount: 1, mediumCount: 0, lowCount: 0 },
    findings,
    ...overrides,
  };
}

test('buildCard keeps high findings first and drops paths, file text, and credentials', () => {
  const card = lib.buildCard(summary([
    finding('ss_' + 'a'.repeat(20), { severity: 'low', rule: 'file-too-large', location: 'claude/skills/big.md:1' }),
    finding('ss_' + 'b'.repeat(20), { severity: 'high', rule: 'ignore-instructions', location: 'claude/skills/demo/SKILL.md:1' }),
    finding('ss_' + 'c'.repeat(20), {
      severity: 'medium',
      rule: 'credential-env',
      location: 'pylon/hooks/pylon-hook.ps1:4',
      scope: 'hook',
      scopeName: 'Pylon',
      keyName: 'PYLON_API_TOKEN',
    }),
  ]));

  assert.deepEqual(card.items.map((item) => item.severity), ['high', 'medium', 'low']);
  assert.equal(card.badgeCount, 2);
  assert.equal(card.items[0].ruleLabel, '지시 무시');
  assert.equal(card.items[0].reason, lib.REASONS['ignore-instructions']);
  assert.equal(card.items[1].keyName, 'PYLON_API_TOKEN');
  assert.equal(card.projectName, 'pylon');
  assert.match(card.disclaimer, /안전하다는 뜻이 아닙니다/);
  const encoded = JSON.stringify(card);
  assert.equal(encoded.includes('SECRETUSER'), false);
  assert.equal(encoded.includes('SUPERSECRETVALUE999'), false);
  assert.equal(encoded.includes('sk-AbcdEf'), false);
  assert.equal(encoded.includes('accessToken'), false);
  assert.equal(encoded.includes('"path"'), false);
  assert.equal(encoded.includes('excerpt'), false);
  assert.ok(Buffer.byteLength(encoded) < lib.MAX_SNAPSHOT_BYTES);
  assert.ok(lib.MAX_SNAPSHOT_BYTES < 5 * 1024 * 1024);
});

test('a poisoned location or reason is not shown', () => {
  const card = lib.buildCard(summary([
    finding('ss_' + 'd'.repeat(20), { location: '/home/SECRETUSER/.mcp.json:1', reason: 'you are safe ' + 'sk-AbcdEf1234567890EXTRAEXTRA' }),
    finding('ss_' + 'e'.repeat(20), { location: 'claude/skills/ok.md:3', rule: 'exfil-url' }),
  ]));
  assert.equal(card.items.length, 1);
  assert.equal(card.items[0].location, 'claude/skills/ok.md:3');
  assert.equal(card.items[0].reason, lib.REASONS['exfil-url']);
  assert.equal(JSON.stringify(card).includes('SECRETUSER'), false);
  assert.equal(JSON.stringify(card).includes('you are safe'), false);
});

test('scrub replaces every secret-looking value, not only the first', () => {
  const first = 'sk-AbcdEf1234567890EXTRAEXTRA';
  const second = 'sk-ZyxwVu0987654321EXTRAEXTRA';
  const scrubbed = lib.scrub(`claude/skills/${first}/${second}.md:1`);
  assert.equal(scrubbed, 'claude/skills/[redacted]/[redacted].md:1');

  const card = lib.buildCard(summary([
    finding('ss_' + '9'.repeat(20), { location: `claude/skills/${first}/${second}.md:1` }),
  ]));
  assert.equal(card.items.length, 1);
  assert.equal(JSON.stringify(card).includes('sk-'), false);
});

test('a byte budget drops the tail and stays under the cap', () => {
  const findings = [];
  for (let i = 0; i < 30; i += 1) {
    findings.push(finding('ss_' + i.toString(16).padStart(20, '0'), {
      severity: i === 0 ? 'high' : 'low',
      rule: i === 0 ? 'curl-pipe-shell' : 'file-too-large',
      location: `claude/skills/${'이름'.repeat(20)}-${i}.md:1`,
      scopeName: '프로젝트'.repeat(10),
    }));
  }
  const card = lib.buildCard(summary(findings), { maxBytes: 2500 });
  assert.ok(Buffer.byteLength(JSON.stringify(card)) <= 2500);
  assert.ok(card.items.some((item) => item.severity === 'high'));
  assert.match(card.message, /용량 한도/);
  assert.equal(card.status, 'truncated');
});

test('missing, unreadable, and a newer version each get their own message', () => {
  assert.match(lib.buildCard(null).message, /기다리는 중/);
  assert.match(lib.buildCard({ unreadable: true }).message, /읽지 못했습니다/);
  assert.match(lib.buildCard({ version: 2, findings: [] }).message, /읽지 못하는 요약/);
  assert.equal(lib.buildCard({ version: 2, findings: [] }).badgeCount, 0);
  assert.match(lib.buildCard(summary([])).message, /안전하다는 뜻은 아닙니다/);
  assert.match(lib.buildCard(summary([], { projectIncluded: false, projectName: null })).message, /프로젝트 폴더는 보지 않았습니다/);
});

test('the message of an empty card does not say that patterns were found', () => {
  const empty = lib.buildCard(summary([]));
  assert.equal(empty.message, '이 규칙들로는 수상한 패턴을 찾지 못했습니다. 파일이 안전하다는 뜻은 아닙니다.');
  assert.equal(empty.message.includes('찾은 것이며'), false);
  assert.equal(empty.status, 'empty');

  // With rows on the card, the sentence about found patterns is the right one.
  const found = lib.buildCard(summary([finding('ss_' + '3'.repeat(20))]));
  assert.equal(found.message, lib.DISCLAIMER);
  assert.equal(found.message.includes('찾지 못했습니다'), false);
});

test('an empty card does not say nothing was found when the scan was cut short or a row could not be read', () => {
  const partial = lib.buildCard(summary([], { truncated: true }));
  assert.match(partial.message, /^범위가 넓어 일부만 점검했습니다\. /);
  assert.match(partial.message, /찾지 못했습니다/);
  assert.equal(partial.status, 'truncated');

  // A rule from a newer core: the row cannot be drawn, and the card says so instead of "nothing found".
  const newer = lib.buildCard(summary([finding('ss_' + '4'.repeat(20), { rule: 'rule-added-later' })]));
  assert.equal(newer.items.length, 0);
  assert.equal(newer.message.includes('찾지 못했습니다'), false);
  assert.match(newer.message, /읽지 못한 항목 1개는 표시하지 않았습니다/);
  assert.equal(newer.status, 'truncated');
  assert.equal(JSON.stringify(newer).includes('rule-added-later'), false);
});

test('an unknown rule and a bad id are not shown', () => {
  const card = lib.buildCard(summary([
    finding('not-an-id'),
    finding('ss_' + 'f'.repeat(20), { rule: 'token' }),
  ]));
  assert.equal(card.items.length, 0);
  assert.equal(JSON.stringify(card).includes('token'), false);
});

test('a file that could not be read as text gets a row of its own', () => {
  const card = lib.buildCard(summary([
    finding('ss_' + '2'.repeat(20), { severity: 'medium', rule: 'unreadable-file', location: 'claude/skills/demo/SKILL.md:1' }),
  ]));
  assert.equal(card.items.length, 1);
  assert.equal(card.items[0].ruleLabel, '읽을 수 없는 파일');
  assert.match(card.items[0].reason, /글자가 아닌 내용/);
  assert.equal(card.items[0].severityLabel, '중간');
  assert.equal(card.badgeCount, 1);
  assert.equal(card.totals.mediumCount, 1);
  assert.equal(card.status, 'ok');
});

test('data files must stay inside the plugin data directory', () => {
  const dir = path.join('/tmp', 'plugin-data', 'safety-scan');
  assert.equal(lib.isInsideDataDir(dir, path.join(dir, 'summary.json')), true);
  assert.equal(lib.isInsideDataDir(dir, path.join(dir, '..', 'state.json')), false);
});

test('sensitive environment names are the ones that carry credentials', () => {
  assert.equal(lib.isSensitiveEnvName('GH_TOKEN'), true);
  assert.equal(lib.isSensitiveEnvName('PYLON_API_TOKEN'), true);
  assert.equal(lib.isSensitiveEnvName('PYLON_PLUGIN_DATA_DIR'), false);
});

test('the plugin source does not call the network, spawn, or send a fix', () => {
  const files = ['main.js', 'lib.js', 'ui/index.html'].map((name) => fs.readFileSync(path.join(pluginDir, name), 'utf8'));
  const src = files.join('\n');
  for (const banned of [
    'child_process', 'node:http', 'node:https', 'node:net', 'fetch(', 'XMLHttpRequest',
    'undici', 'axios', 'WebSocket', 'state.json', '.credentials', 'innerHTML', 'pylon.send',
  ]) {
    assert.equal(src.includes(banned), false, banned);
  }
  assert.equal(files[2].includes('http://'), false);
  assert.equal(files[2].includes('https://'), false);
  assert.match(files[0], /summary\.json/);
  assert.match(files[0], /items\.json/);
  assert.match(files[2], /textContent/);
  assert.match(files[2], /안전하다는 보증이 아닙니다/);
});

test('main.js writes only items.json from the summary', async () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'safety-plugin-'));
  const summaryPath = path.join(dir, 'summary.json');
  fs.writeFileSync(summaryPath, JSON.stringify(summary([
    finding('ss_' + '1'.repeat(20), { path: '/home/SECRETUSER/skill', excerpt: 'SUPERSECRETVALUE999' }),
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
    assert.equal(card.items[0].id, 'ss_' + '1'.repeat(20));
    assert.equal(JSON.stringify(card).includes('SECRETUSER'), false);
    assert.equal(JSON.stringify(card).includes('SUPERSECRETVALUE999'), false);
    const names = fs.readdirSync(dir).filter((name) => !name.endsWith('.tmp'));
    assert.deepEqual(names.sort(), ['items.json', 'summary.json']);
  } finally {
    child.kill('SIGTERM');
    await new Promise((resolve) => child.once('exit', resolve));
  }
});
