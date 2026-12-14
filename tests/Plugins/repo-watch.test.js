'use strict';
// Run: node --test tests/Plugins
const test = require('node:test');
const assert = require('node:assert/strict');
const lib = require('../../plugins/repo-watch/lib.js');

test('parseRepos keeps owner/repo lines, dedups, and rejects flag-like or malformed input', () => {
  const { repos, invalid } = lib.parseRepos('a/b\n  c/d \n\na/b\n--repo/x\nnot a repo\ngroup/sub/proj\n-R/x');
  assert.deepEqual(repos, ['a/b', 'c/d', 'group/sub/proj']);
  assert.deepEqual(invalid, ['--repo/x', 'not a repo', '-R/x']);
  assert.deepEqual(lib.parseRepos(['x/y', ' ']).repos, ['x/y']);
  assert.deepEqual(lib.parseRepos(undefined), { repos: [], invalid: [] });
});

test('parseSources: prefixes pick the server, unprefixed lines use the default host', () => {
  const lines = 'a/b\ngh:c/d\ngl:g/p\ngl@git.example.com:team/x\ngh@ghe.corp.com:o/r\nGitHub:E/f\ngl:g/p\nbad line\ngl@-evil:g/p\nzz:a/b';
  const { repos, invalid } = lib.parseSources(lines, { host: 'github', gitlabHost: '' });
  assert.deepEqual(repos.map((r) => [r.host, r.hostName, r.repo]), [
    ['github', 'github.com', 'a/b'],
    ['github', 'github.com', 'c/d'],
    ['gitlab', 'gitlab.com', 'g/p'],
    ['gitlab', 'git.example.com', 'team/x'],
    ['github', 'ghe.corp.com', 'o/r'],
    ['github', 'github.com', 'E/f'],
  ]);
  assert.deepEqual(invalid, ['bad line', 'gl@-evil:g/p', 'zz:a/b']);
  assert.ok(repos.every((r) => r.key === r.repo));
});

test('parseSources: default host gitlab uses the configured address; "both" defaults unprefixed lines to GitHub', () => {
  assert.deepEqual(lib.parseSources('g/p', { host: 'gitlab', gitlabHost: ' Git.Example.com ' }).repos[0],
    { host: 'gitlab', hostName: 'git.example.com', repo: 'g/p', key: 'g/p' });
  assert.equal(lib.parseSources('a/b', { host: 'both' }).repos[0].host, 'github');
  assert.equal(lib.parseSources('gl:a/b', { host: 'both' }).repos[0].hostName, 'gitlab.com');
});

test('parseSources: the same path on two servers gets a host-qualified key so ids stay unique', () => {
  const { repos } = lib.parseSources('gh:team/app\ngl:team/app\nsolo/one', { host: 'both' });
  assert.deepEqual(repos.map((r) => r.key), ['github.com:team/app', 'gitlab.com:team/app', 'solo/one']);
  const a = lib.normalize('github', 'issue', 'team/app', { number: 1 }, repos[0].key, repos[0].hostName);
  const b = lib.normalize('gitlab', 'issue', 'team/app', { iid: 1 }, repos[1].key, repos[1].hostName);
  assert.notEqual(a.id, b.id);
  assert.equal(b.hostName, 'gitlab.com');
});

test('sourcesFromConfig: each source is its own server; the legacy flat config still works', () => {
  const { repos, invalid } = lib.sourcesFromConfig({
    sources: [
      { kind: 'github', host: '', repos: ['a/b', 'a/b', 'bad line'] },
      { kind: 'gitlab', host: ' Git.Example.com ', repos: ['team/app'] },
      { kind: 'github', host: 'ghe.corp.com', repos: ['team/app'] },
      { kind: 'gitlab', host: '-evil', repos: ['x/y'] },
    ],
  });
  assert.deepEqual(repos.map((r) => [r.host, r.hostName, r.repo, r.key]), [
    ['github', 'github.com', 'a/b', 'a/b'],
    ['gitlab', 'git.example.com', 'team/app', 'git.example.com:team/app'],
    ['github', 'ghe.corp.com', 'team/app', 'ghe.corp.com:team/app'],
  ]);
  assert.deepEqual(invalid, ['bad line', '서버 주소: -evil']);

  const legacy = lib.sourcesFromConfig({ host: 'gitlab', gitlabHost: 'git.example.com', repos: ['g/p'] });
  assert.deepEqual(legacy.repos.map((r) => [r.host, r.hostName, r.repo]), [['gitlab', 'git.example.com', 'g/p']]);
  assert.deepEqual(lib.sourcesFromConfig(null).repos, []);
});

test('cleanPaths drops junk and duplicates', () => {
  assert.deepEqual(lib.cleanPaths(['a/b', ' a/b ', '', null, '-x/y', 'nope', 'g/s/p']), ['a/b', 'g/s/p']);
});

test('kindsToFetch', () => {
  assert.deepEqual(lib.kindsToFetch('all'), { pr: true, issue: true });
  assert.deepEqual(lib.kindsToFetch('pr'), { pr: true, issue: false });
  assert.deepEqual(lib.kindsToFetch('issue'), { pr: false, issue: true });
});

test('glab uses -F for mr list but -O for issue list; gh asks for json fields', () => {
  assert.deepEqual(lib.glabArgs('pr', 'g/p').slice(0, 6), ['mr', 'list', '-R', 'g/p', '-F', 'json']);
  assert.deepEqual(lib.glabArgs('issue', 'g/p').slice(0, 6), ['issue', 'list', '-R', 'g/p', '-O', 'json']);
  assert.ok(lib.ghArgs('pr', 'a/b').join(' ').includes('statusCheckRollup'));
  assert.ok(!lib.ghArgs('issue', 'a/b').join(' ').includes('statusCheckRollup'));
  assert.ok(lib.ghArgs('pr', 'a/b').join(' ').includes('comments'));
  assert.ok(lib.ghArgs('issue', 'a/b').join(' ').includes('comments'));
});

test('summarizeChecks mixes CheckRun and StatusContext', () => {
  assert.equal(lib.summarizeChecks([]), 'none');
  assert.equal(lib.summarizeChecks(null), 'none');
  assert.equal(lib.summarizeChecks([{ conclusion: 'SUCCESS' }, { state: 'SUCCESS' }]), 'success');
  assert.equal(lib.summarizeChecks([{ conclusion: 'SUCCESS' }, { conclusion: 'FAILURE' }]), 'failure');
  assert.equal(lib.summarizeChecks([{ conclusion: 'SUCCESS' }, { status: 'IN_PROGRESS', conclusion: '' }]), 'pending');
  assert.equal(lib.summarizeChecks([{ state: 'PENDING' }]), 'pending');
});

test('summarizePipeline', () => {
  assert.equal(lib.summarizePipeline('success'), 'success');
  assert.equal(lib.summarizePipeline('failed'), 'failure');
  assert.equal(lib.summarizePipeline('running'), 'pending');
  assert.equal(lib.summarizePipeline(undefined), 'none');
});

test('normalize GitHub PR and issue', () => {
  const pr = lib.normalize('github', 'pr', 'a/b', {
    number: 7, title: 'Fix', author: { login: 'kim' }, labels: [{ name: 'bug' }], url: 'https://github.com/a/b/pull/7',
    body: 'Details here', updatedAt: '2026-01-02T00:00:00Z', createdAt: '2026-01-01T00:00:00Z', headRefName: 'fix', isDraft: true,
    isCrossRepository: true, reviewDecision: 'CHANGES_REQUESTED', statusCheckRollup: [{ conclusion: 'FAILURE' }],
    comments: [{ id: 'c1' }, { id: 'c2' }],
  });
  assert.deepEqual(pr, {
    id: 'a/b#7', repo: 'a/b', kind: 'pr', number: 7, host: 'github', hostName: 'github.com', repoKey: 'a/b', title: 'Fix', body: 'Details here', author: 'kim', labels: ['bug'],
    url: 'https://github.com/a/b/pull/7', createdAt: '2026-01-01T00:00:00Z', updatedAt: '2026-01-02T00:00:00Z',
    commentCount: 2, draft: true, branch: 'fix', fromFork: true, ci: 'failure', review: 'changes',
  });
  const issue = lib.normalize('github', 'issue', 'a/b', { number: 9, title: 'Bug', author: null, labels: [], url: 'u', updatedAt: 't' });
  assert.equal(issue.kind, 'issue');
  assert.equal(issue.author, '');
  assert.equal(issue.ci, 'none');
  assert.equal(issue.fromFork, false);
});

test('normalize GitLab MR and issue', () => {
  const mr = lib.normalize('gitlab', 'pr', 'g/p', {
    iid: 3, title: 'MR', author: { username: 'lee' }, labels: ['x', 'y'], web_url: 'https://gl/g/p/-/merge_requests/3',
    updated_at: 'u', created_at: 'c', draft: true, source_branch: 'feat', source_project_id: 2, target_project_id: 1,
    head_pipeline: { status: 'running' }, user_notes_count: 5,
  });
  assert.equal(mr.id, 'g/p#!3');
  assert.equal(mr.commentCount, 5);
  assert.equal(mr.fromFork, true);
  assert.equal(mr.ci, 'pending');
  assert.equal(mr.draft, true);
  assert.deepEqual(mr.labels, ['x', 'y']);
  const issue = lib.normalize('gitlab', 'issue', 'g/p', { iid: 4, title: 'I', author: { username: 'lee' }, labels: [], web_url: 'w', updated_at: 'u' });
  assert.equal(issue.id, 'g/p#4');
});

test('applySeen: first run is a baseline (nothing new), later runs flag only unseen ids', () => {
  const a = { id: 'a/b#1' };
  const first = lib.applySeen([a], null, '2026-01-01T00:00:00Z');
  assert.equal(a.firstSeenAt, null);
  assert.equal(first.initialized, true);

  const b = { id: 'a/b#2' };
  const a2 = { id: 'a/b#1' };
  const second = lib.applySeen([a2, b], first, '2026-01-02T00:00:00Z');
  assert.equal(a2.firstSeenAt, null);
  assert.equal(b.firstSeenAt, '2026-01-02T00:00:00Z');

  const b2 = { id: 'a/b#2' };
  lib.applySeen([b2], second, '2026-01-03T00:00:00Z');
  assert.equal(b2.firstSeenAt, '2026-01-02T00:00:00Z'); // stays at first sighting
});

test('buildSnapshot status and ordering', () => {
  const ok = { repo: 'a/b', ok: true, items: [{ updatedAt: '2026-01-01' }, { updatedAt: '2026-01-03' }] };
  const bad = { repo: 'c/d', ok: false, error: 'boom', stale: false, items: [] };
  const base = { host: 'github', intervalSec: 300, nowIso: 'now' };

  assert.equal(lib.buildSnapshot({ ...base, repoResults: [] }).status, 'waiting');
  const partial = lib.buildSnapshot({ ...base, repoResults: [ok, bad] });
  assert.equal(partial.status, 'partial');
  assert.deepEqual(partial.items.map((i) => i.updatedAt), ['2026-01-03', '2026-01-01']);
  assert.equal(lib.buildSnapshot({ ...base, repoResults: [bad] }).status, 'error');
  assert.equal(lib.buildSnapshot({ ...base, repoResults: [ok] }).status, 'ok');
  assert.equal(partial.repos[1].error, 'boom');
});

test('bodies are clipped, GitLab uses description, and hostName tells Pylon which server to match', () => {
  const long = 'x'.repeat(lib.MAX_BODY_CHARS + 500);
  assert.equal(lib.normalize('github', 'issue', 'a/b', { number: 1, body: long }).body.length, lib.MAX_BODY_CHARS);
  assert.equal(lib.normalize('gitlab', 'issue', 'g/p', { iid: 2, description: 'desc' }).body, 'desc');
  assert.equal(lib.normalize('github', 'issue', 'a/b', { number: 3 }).body, '');

  assert.equal(lib.hostNameFor('github', 'ignored'), 'github.com');
  assert.equal(lib.hostNameFor('gitlab', ' git.example.com '), 'git.example.com');
  assert.equal(lib.hostNameFor('gitlab', ''), 'gitlab.com');
  const snap = lib.buildSnapshot({ host: 'gitlab', hostName: 'git.example.com', intervalSec: 60, repoResults: [], nowIso: 'n' });
  assert.equal(snap.hostName, 'git.example.com');
  assert.equal(snap.badgeCount, 0);
});

test('buildSnapshot computes badgeCount from items with firstSeenAt', () => {
  const snap = lib.buildSnapshot({
    host: 'github',
    intervalSec: 300,
    nowIso: 'now',
    repoResults: [
      {
        repo: 'a/b',
        ok: true,
        items: [
          { id: 'a/b#1', updatedAt: '2026-01-01', firstSeenAt: null },
          { id: 'a/b#2', updatedAt: '2026-01-02', firstSeenAt: '2026-01-02T00:00:00Z' },
          { id: 'a/b#3', updatedAt: '2026-01-03', firstSeenAt: '2026-01-03T00:00:00Z' },
        ],
      },
    ],
  });
  assert.equal(snap.badgeCount, 2);
});

const MIB = 1024 * 1024;

/** The items.json shape main.js used to write: pretty-printed, no row cap. */
function legacyPrettyBytes(repoResults) {
  const items = repoResults.flatMap((r) => r.items);
  const doc = {
    schema: 1,
    updatedAt: '2026-06-01T00:00:00Z',
    status: 'ok',
    message: '',
    badgeCount: items.filter((i) => i.firstSeenAt).length,
    host: 'github',
    hostName: 'github.com',
    intervalSec: 300,
    repos: repoResults.map((r) => ({ repo: r.repo, ok: true, error: null, stale: false, count: r.items.length })),
    items,
  };
  return Buffer.byteLength(JSON.stringify(doc, null, 2), 'utf8');
}

function koreanBody() {
  return '가'.repeat(lib.MAX_BODY_CHARS);
}

/** 100 open PRs + 100 open issues, each with a full Korean body. This is the file that blew the 5MB cap. */
function koreanRepo(name, stamps) {
  const items = [];
  const push = (kind, number, title, author) => {
    stamps.n += 1;
    const minute = stamps.n % 60;
    const hour = Math.floor(stamps.n / 60);
    const updatedAt = `2026-06-01T${String(hour).padStart(2, '0')}:${String(minute).padStart(2, '0')}:00Z`;
    const item = lib.normalize('github', kind, name, {
      number,
      title,
      body: koreanBody(),
      author: { login: author },
      labels: [{ name: kind === 'pr' ? 'bug' : 'docs' }],
      url: `https://github.com/${name}/${kind === 'pr' ? 'pull' : 'issues'}/${number}`,
      updatedAt,
      createdAt: '2026-01-01T00:00:00Z',
      headRefName: 'feature',
      isDraft: false,
      isCrossRepository: false,
      reviewDecision: 'APPROVED',
      statusCheckRollup: [{ conclusion: 'SUCCESS' }],
    });
    item.firstSeenAt = null;
    items.push(item);
  };
  for (let n = 1; n <= 100; n++) push('pr', n, `풀리퀘스트 ${n}`, 'kim');
  for (let n = 1; n <= 100; n++) push('issue', 1000 + n, `이슈 ${n}`, 'lee');
  return { repo: name, ok: true, items };
}

test('three repos of Korean bodies stay under the items.json budget', () => {
  const stamps = { n: 0 };
  const repoResults = ['org/repo-1', 'org/repo-2', 'org/repo-3'].map((name) => koreanRepo(name, stamps));
  const onePretty = legacyPrettyBytes([repoResults[0]]);
  const threePretty = legacyPrettyBytes(repoResults);
  // Review measured about 3.53MB for one repo and about 10.58MB for three. Same shape: 100 PRs + 100 issues, 6000 Hangul, indented JSON.
  assert.ok(Math.abs(onePretty / MIB - 3.53) < 0.05, `one repo pretty ${onePretty} bytes`);
  assert.ok(onePretty < 5 * MIB, 'one repo used to fit under the card cap');
  assert.ok(Math.abs(threePretty / MIB - 10.59) < 0.1, `three repos pretty ${threePretty} bytes`);
  assert.ok(threePretty > 5 * MIB, 'three repos used to exceed the card cap');

  const oldest = repoResults[0].items[0];
  const newest = repoResults[2].items[repoResults[2].items.length - 1];
  oldest.firstSeenAt = '2026-01-01T00:00:00Z';
  newest.firstSeenAt = '2026-06-02T00:00:00Z';
  const sourceLengths = repoResults.map((r) => r.items.length);

  const snap = lib.buildSnapshot({
    host: 'github', intervalSec: 300, nowIso: '2026-06-02T00:00:00Z', repoResults,
  });
  const text = lib.serializeSnapshot(snap);
  const bytes = Buffer.byteLength(text, 'utf8');

  assert.equal(text.includes('\n'), false);
  assert.equal(text, JSON.stringify(snap));
  assert.ok(bytes <= lib.MAX_SNAPSHOT_BYTES, `wrote ${bytes} bytes`);
  assert.ok(bytes < 5 * MIB);
  assert.ok(bytes * 2 < threePretty, 'the file the plugin writes is well under the old 10.59MB output');
  assert.equal(snap.items.length, lib.MAX_ITEMS_TOTAL);
  assert.equal(snap.items[0].id, newest.id);
  assert.equal(snap.items.some((i) => i.id === oldest.id), false);
  assert.equal(snap.badgeCount, 1);
  assert.equal(snap.message, `용량 한도로 최신 ${lib.MAX_ITEMS_TOTAL}개만 표시합니다 (${600 - lib.MAX_ITEMS_TOTAL}개 생략).`);
  assert.equal(snap.repos.reduce((n, r) => n + r.count, 0), snap.items.length);
  assert.deepEqual(repoResults.map((r) => r.items.length), sourceLengths);
});

test('one repo of Korean bodies still fits without dropping rows', () => {
  const repoResults = [koreanRepo('org/repo-1', { n: 0 })];
  const snap = lib.buildSnapshot({ host: 'github', intervalSec: 300, nowIso: 'n', repoResults });
  const bytes = Buffer.byteLength(lib.serializeSnapshot(snap), 'utf8');
  assert.equal(snap.items.length, 200);
  assert.equal(snap.message, '');
  assert.equal(snap.repos[0].count, 200);
  assert.ok(bytes <= lib.MAX_SNAPSHOT_BYTES, `wrote ${bytes} bytes`);
  assert.ok(bytes < 5 * MIB);
});

test('total item cap keeps the newest rows and recomputes the badge from what remains', () => {
  const items = [];
  for (let n = 1; n <= 250; n++) {
    items.push({
      id: `a/b#${n}`,
      repo: 'a/b',
      kind: 'issue',
      updatedAt: new Date(Date.UTC(2026, 0, 1, 0, 0, n)).toISOString(),
      firstSeenAt: n > 240 ? '2026-02-01T00:00:00Z' : null,
      title: 't',
      body: '',
    });
  }
  const snap = lib.buildSnapshot({
    host: 'github', intervalSec: 300, nowIso: 'n',
    repoResults: [{ repo: 'a/b', ok: true, items }],
  });
  assert.equal(snap.items.length, lib.MAX_ITEMS_TOTAL);
  assert.equal(snap.items[0].id, 'a/b#250');
  assert.equal(snap.items.at(-1).id, 'a/b#51');
  assert.equal(snap.badgeCount, 10);
  assert.equal(snap.repos[0].count, lib.MAX_ITEMS_TOTAL);
  assert.equal(snap.message, `용량 한도로 최신 ${lib.MAX_ITEMS_TOTAL}개만 표시합니다 (50개 생략).`);
  assert.equal(items.length, 250);
});

test('rows that were new but fell off the cap do not keep the badge', () => {
  const items = [];
  for (let n = 1; n <= 250; n++) {
    items.push({
      id: `a/b#${n}`,
      updatedAt: new Date(Date.UTC(2026, 0, 1, 0, 0, n)).toISOString(),
      firstSeenAt: n <= 50 ? '2026-02-01T00:00:00Z' : null,
    });
  }
  const snap = lib.buildSnapshot({
    host: 'github', intervalSec: 300, nowIso: 'n',
    repoResults: [{ repo: 'a/b', ok: true, items }],
  });
  assert.equal(snap.badgeCount, 0);
  assert.equal(snap.items.length, lib.MAX_ITEMS_TOTAL);
});

test('an existing snapshot message is kept when rows are omitted', () => {
  const items = Array.from({ length: 201 }, (_, i) => ({ id: `a/b#${i + 1}`, updatedAt: `2026-01-01T00:00:${String(i).padStart(2, '0')}Z` }));
  const snap = lib.buildSnapshot({
    host: 'github', intervalSec: 300, nowIso: 'n', message: '형식이 올바르지 않아 건너뛴 항목: zz',
    repoResults: [{ repo: 'a/b', ok: true, items }],
  });
  assert.equal(snap.message, `형식이 올바르지 않아 건너뛴 항목: zz 용량 한도로 최신 ${lib.MAX_ITEMS_TOTAL}개만 표시합니다 (1개 생략).`);
});

test('a snapshot that already fits is not annotated', () => {
  const items = [{ id: 'a/b#1', updatedAt: '2026-01-01T00:00:00Z', firstSeenAt: '2026-01-02T00:00:00Z' }];
  const snap = lib.buildSnapshot({
    host: 'github', intervalSec: 300, nowIso: 'n', message: '그대로',
    repoResults: [{ repo: 'a/b', ok: true, items }],
  });
  assert.equal(snap.items.length, 1);
  assert.equal(snap.message, '그대로');
  assert.equal(snap.badgeCount, 1);
  assert.equal(snap.repos[0].count, 1);
});

test('byte budget drops rows even when the count cap still has room', () => {
  const fatTitle = '가'.repeat(20000);
  const items = [];
  for (let n = 1; n <= 80; n++) {
    const item = lib.normalize('github', 'issue', 'a/b', {
      number: n,
      title: '제목',
      body: koreanBody(),
      updatedAt: new Date(Date.UTC(2026, 0, 1, 0, 0, n)).toISOString(),
    });
    item.title = fatTitle;
    item.firstSeenAt = n === 80 ? '2026-06-01T00:00:00Z' : null;
    items.push(item);
  }
  const snap = lib.buildSnapshot({
    host: 'github', intervalSec: 300, nowIso: 'n',
    repoResults: [{ repo: 'a/b', ok: true, items }],
  });
  const bytes = Buffer.byteLength(lib.serializeSnapshot(snap), 'utf8');
  assert.ok(bytes <= lib.MAX_SNAPSHOT_BYTES, `wrote ${bytes} bytes`);
  assert.ok(snap.items.length > 0);
  assert.ok(snap.items.length < items.length);
  assert.ok(snap.items.length < lib.MAX_ITEMS_TOTAL);
  assert.equal(snap.items[0].id, 'a/b#80');
  assert.equal(snap.badgeCount, 1);
  assert.match(snap.message, /생략/);
  assert.equal(items.length, 80);
});

test('sourcesFromConfig applies per-repo kinds and intervalSec with legacy fallback and clamping', () => {
  const { repos } = lib.sourcesFromConfig({
    kinds: 'issue',
    interval: 180,
    sources: [
      {
        kind: 'github',
        host: '',
        repos: ['a/fast', 'a/default', 'a/clamped'],
        repoSettings: JSON.stringify({
          'a/fast': { kinds: 'pr', interval: 90 },
          'a/clamped': { kinds: 'bogus', interval: 10 },
        }),
      },
      {
        kind: 'gitlab',
        host: 'git.example.com',
        repos: ['team/app'],
        repoSettings: '{bad json',
      },
    ],
  });
  assert.deepEqual(
    repos.map((r) => [r.key, r.kinds, r.intervalSec]),
    [
      ['a/fast', 'pr', 90],
      ['a/default', 'issue', 180],
      ['a/clamped', 'issue', 60],
      ['team/app', 'issue', 180],
    ],
  );
});

test('planPoll and nextWaitMs schedule repos independently and re-poll on config changes', () => {
  const repos = [
    { key: 'a/fast', kinds: 'pr', intervalSec: 60 },
    { key: 'a/slow', kinds: 'all', intervalSec: 300 },
  ];
  const schedule = new Map();
  const t0 = 1_000_000;

  assert.deepEqual(lib.planPoll(repos, schedule, t0).map((r) => r.key), ['a/fast', 'a/slow']);
  schedule.set('a/fast', { nextCheckAt: t0 + 60_000, kinds: 'pr', intervalSec: 60 });
  schedule.set('a/slow', { nextCheckAt: t0 + 300_000, kinds: 'all', intervalSec: 300 });
  assert.equal(lib.nextWaitMs(repos, schedule, t0), 60_000);

  // At +60s, only a/fast is due.
  const t1 = t0 + 60_000;
  assert.deepEqual(lib.planPoll(repos, schedule, t1).map((r) => r.key), ['a/fast']);
  schedule.set('a/fast', { nextCheckAt: t1 + 60_000, kinds: 'pr', intervalSec: 60 });
  assert.equal(lib.nextWaitMs(repos, schedule, t1), 60_000);

  // Changing kinds on a/slow makes it immediately due even before +300s.
  const updated = [repos[0], { key: 'a/slow', kinds: 'issue', intervalSec: 300 }];
  assert.deepEqual(lib.planPoll(updated, schedule, t1 + 10_000).map((r) => r.key), ['a/slow']);

  // Removing a/fast cleans up its schedule entry.
  lib.planPoll([updated[1]], schedule, t1 + 10_000);
  assert.equal(schedule.has('a/fast'), false);
});

test('buildSnapshot preserves per-repo kinds, intervalSec, and checkedAt metadata', () => {
  const snap = lib.buildSnapshot({
    host: 'github',
    intervalSec: 60,
    nowIso: '2026-06-01T00:05:00Z',
    repoResults: [
      { repo: 'a/fast', ok: true, items: [], kinds: 'pr', intervalSec: 60, checkedAt: '2026-06-01T00:05:00Z' },
      { repo: 'a/slow', ok: true, items: [], kinds: 'all', intervalSec: 300, checkedAt: '2026-06-01T00:01:00Z' },
    ],
  });
  assert.deepEqual(snap.repos, [
    { repo: 'a/fast', ok: true, error: null, stale: false, count: 0, kinds: 'pr', intervalSec: 60, checkedAt: '2026-06-01T00:05:00Z' },
    { repo: 'a/slow', ok: true, error: null, stale: false, count: 0, kinds: 'all', intervalSec: 300, checkedAt: '2026-06-01T00:01:00Z' },
  ]);
});

test('applySeen tracks new comments on existing items, expires after 24h, and counts toward badgeCount', () => {
  // Baseline run: 2 existing comments -> nothing new.
  const run1 = [{ id: 'a/b#1', commentCount: 2, updatedAt: '2026-06-01T00:00:00Z' }];
  const s1 = lib.applySeen(run1, null, '2026-06-01T00:00:00Z');
  assert.equal(run1[0].newComments, 0);
  assert.equal(run1[0].newCommentAt, null);

  // One new comment arrives.
  const run2 = [{ id: 'a/b#1', commentCount: 3, updatedAt: '2026-06-01T01:00:00Z' }];
  const s2 = lib.applySeen(run2, s1, '2026-06-01T01:00:00Z');
  assert.equal(run2[0].firstSeenAt, null);
  assert.equal(run2[0].newComments, 1);
  assert.equal(run2[0].newCommentAt, '2026-06-01T01:00:00Z');

  const snap = lib.buildSnapshot({
    host: 'github', intervalSec: 240, nowIso: '2026-06-01T01:00:00Z',
    repoResults: [{ repo: 'a/b', ok: true, items: run2 }],
  });
  assert.equal(snap.badgeCount, 1);

  // Two more comments arrive within 24h -> accumulated to +3.
  const run3 = [{ id: 'a/b#1', commentCount: 5, updatedAt: '2026-06-01T02:00:00Z' }];
  const s3 = lib.applySeen(run3, s2, '2026-06-01T02:00:00Z');
  assert.equal(run3[0].newComments, 3);

  // After 24h with no further comments -> newComments clears.
  const run4 = [{ id: 'a/b#1', commentCount: 5, updatedAt: '2026-06-01T02:00:00Z' }];
  lib.applySeen(run4, s3, '2026-06-02T03:00:00Z');
  assert.equal(run4[0].newComments, 0);
  assert.equal(run4[0].newCommentAt, null);

  // Legacy seen.json without `comments` map -> treated as baseline without false positives.
  const legacySeen = { initialized: true, items: { 'a/b#1': 'baseline' } };
  const runLegacy = [{ id: 'a/b#1', commentCount: 10, updatedAt: '2026-06-01T00:00:00Z' }];
  lib.applySeen(runLegacy, legacySeen, '2026-06-01T01:00:00Z');
  assert.equal(runLegacy[0].newComments, 0);
});
