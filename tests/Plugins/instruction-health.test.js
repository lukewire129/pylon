'use strict';
// Run: node --test tests/Plugins/instruction-health.test.js
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { spawn } = require('node:child_process');
const lib = require('../../plugins/instruction-health/lib.js');

const pluginDir = path.join(__dirname, '../../plugins/instruction-health');

function file(id, overrides = {}) {
  return {
    id,
    projectId: 'proj-test',
    projectName: 'pylon',
    name: 'AGENTS.md',
    relativePath: 'AGENTS.md',
    estimate: 1200,
    lineCount: 40,
    heaviestLineShare: 12,
    truncatedRead: false,
    path: '/home/SECRETUSER/repo/AGENTS.md',
    text: 'FULL_FILE_BODY_MUST_NOT_LEAK',
    ...overrides,
  };
}

function finding(id, fileId, overrides = {}) {
  return {
    id,
    fileId,
    severity: 'high',
    rule: 'missing-path',
    projectId: 'proj-test',
    projectName: 'pylon',
    name: 'AGENTS.md',
    relativePath: 'AGENTS.md',
    line: 4,
    sharePercent: null,
    evidence: '`src/old/Foo.cs` 경로가 워크트리 안에 없습니다.',
    canFix: true,
    accessToken: 'must-not-leak',
    ...overrides,
  };
}

function summary(files, findings, overrides = {}) {
  return {
    version: 1,
    generatedAt: '2026-12-14T12:00:00Z',
    truncated: false,
    totals: {
      fileCount: files.length,
      findingCount: findings.length,
      estimate: files.reduce((sum, item) => sum + (item.estimate || 0), 0),
    },
    files,
    findings,
    ...overrides,
  };
}

test('buildCard keeps findings and drops paths, bodies, and credentials', () => {
  const doc = 'doc_' + 'a'.repeat(20);
  const card = lib.buildCard(summary(
    [file(doc, { relativePath: 'docs/AGENTS.md', name: 'AGENTS.md' })],
    [
      finding('ins_' + 'b'.repeat(20), doc, { severity: 'warning', rule: 'stale', canFix: true, line: 1, evidence: '오래됨' }),
      finding('ins_' + 'c'.repeat(20), doc, { severity: 'high', rule: 'missing-path', line: 4 }),
      finding('ins_' + 'd'.repeat(20), doc, { severity: 'warning', rule: 'symlink', canFix: false, line: 2, evidence: '링크' }),
    ],
  ));

  assert.deepEqual(card.items.map((item) => item.rule), ['missing-path', 'stale', 'symlink']);
  assert.equal(card.items[0].canFix, true);
  assert.equal(card.items[0].place, 'AGENTS.md:4');
  assert.equal(card.items[2].canFix, false);
  assert.equal(card.badgeCount, 3);
  assert.equal(card.files[0].tokenLabel, '1,200');
  assert.equal(card.totals.tokenLabel, '1,200');
  const encoded = JSON.stringify(card);
  assert.equal(encoded.includes('SECRETUSER'), false);
  assert.equal(encoded.includes('FULL_FILE_BODY'), false);
  assert.equal(encoded.includes('must-not-leak'), false);
  assert.equal(encoded.includes('accessToken'), false);
  assert.equal(encoded.includes('"path"'), false);
  assert.ok(Buffer.byteLength(encoded) < lib.MAX_SNAPSHOT_BYTES);
  assert.ok(lib.MAX_SNAPSHOT_BYTES < 5 * 1024 * 1024);
});

test('a byte budget drops the tail and stays under the cap', () => {
  const doc = 'doc_' + 'e'.repeat(20);
  const findings = [];
  for (let i = 0; i < 30; i += 1) {
    findings.push(finding('ins_' + i.toString(16).padStart(20, '0'), doc, {
      line: i + 1,
      evidence: '근거'.repeat(40) + i,
      severity: i === 0 ? 'high' : 'warning',
      rule: i === 0 ? 'missing-path' : 'stale',
    }));
  }
  const card = lib.buildCard(summary([file(doc)], findings), { maxBytes: 2500 });
  assert.ok(Buffer.byteLength(JSON.stringify(card)) <= 2500);
  assert.equal(card.items[0].severity, 'high');
  assert.match(card.message, /용량 한도/);
  assert.equal(card.status, 'truncated');
});

test('missing, unreadable, and a newer version each get their own message', () => {
  assert.match(lib.buildCard(null).message, /기다리는 중/);
  assert.match(lib.buildCard({ unreadable: true }).message, /읽지 못했습니다/);
  assert.match(lib.buildCard({ version: 2, files: [], findings: [] }).message, /읽지 못하는 요약/);
  assert.equal(lib.buildCard({ version: 2, files: [], findings: [] }).badgeCount, 0);
});

test('an unknown rule and a bad id are not shown', () => {
  const doc = 'doc_' + 'f'.repeat(20);
  const card = lib.buildCard(summary(
    [file(doc), file('not-an-id')],
    [finding('not-an-id', doc), finding('ins_' + '1'.repeat(20), doc, { rule: 'token', evidence: 'nope' })],
  ));
  assert.equal(card.files.length, 1);
  assert.equal(card.items.length, 0);
  assert.equal(JSON.stringify(card).includes('nope'), false);
});

test('data files must stay inside the plugin data directory', () => {
  const dir = path.join('/tmp', 'plugin-data', 'instruction-health');
  assert.equal(lib.isInsideDataDir(dir, path.join(dir, 'summary.json')), true);
  assert.equal(lib.isInsideDataDir(dir, path.join(dir, '..', 'state.json')), false);
});

test('sensitive environment names are the ones that carry credentials', () => {
  assert.equal(lib.isSensitiveEnvName('GH_TOKEN'), true);
  assert.equal(lib.isSensitiveEnvName('PYLON_PLUGIN_DATA_DIR'), false);
});

test('the plugin source does not call the network or read Pylon internals', () => {
  const files = ['main.js', 'lib.js', 'ui/index.html'].map((name) => fs.readFileSync(path.join(pluginDir, name), 'utf8'));
  const js = files[0] + '\n' + files[1];
  for (const banned of [
    'child_process', 'node:http', 'node:https', 'node:net', 'fetch(', 'XMLHttpRequest',
    'undici', 'axios', 'WebSocket', 'state.json', '.credentials', 'gh ', 'glab',
  ]) {
    assert.equal(js.includes(banned), false, banned);
  }
  assert.equal(files[2].includes('innerHTML'), false);
  assert.equal(files[2].includes('http://'), false);
  assert.equal(files[2].includes('https://'), false);
  assert.match(files[0], /summary\.json/);
  assert.match(files[0], /items\.json/);
  assert.match(files[2], /fix-instruction/);
  assert.match(files[2], /id: item\.id/);
  assert.match(files[2], /textContent/);
});

test('main.js writes only items.json from the summary', async () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'instruction-plugin-'));
  const doc = 'doc_' + 'a'.repeat(20);
  fs.writeFileSync(path.join(dir, 'summary.json'), JSON.stringify(summary(
    [file(doc, { path: '/home/SECRETUSER/repo/AGENTS.md', text: 'FULL_FILE_BODY' })],
    [finding('ins_' + 'b'.repeat(20), doc)],
  )));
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
    assert.equal(card.items[0].id, 'ins_' + 'b'.repeat(20));
    assert.equal(JSON.stringify(card).includes('SECRETUSER'), false);
    assert.equal(JSON.stringify(card).includes('FULL_FILE_BODY'), false);
    const names = fs.readdirSync(dir).filter((name) => !name.endsWith('.tmp'));
    assert.deepEqual(names.sort(), ['items.json', 'summary.json']);
  } finally {
    child.kill('SIGTERM');
    await new Promise((resolve) => child.once('exit', resolve));
  }
});
