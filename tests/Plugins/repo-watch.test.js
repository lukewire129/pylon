'use strict';
// Run: node --test tests/Plugins
const test = require('node:test');
const assert = require('node:assert/strict');
const lib = require('../../src/Pylon/Assets/plugins/repo-watch/lib.js');

test('parseRepos keeps owner/repo lines, dedups, and rejects flag-like or malformed input', () => {
  const { repos, invalid } = lib.parseRepos('a/b\n  c/d \n\na/b\n--repo/x\nnot a repo\ngroup/sub/proj\n-R/x');
  assert.deepEqual(repos, ['a/b', 'c/d', 'group/sub/proj']);
  assert.deepEqual(invalid, ['--repo/x', 'not a repo', '-R/x']);
  assert.deepEqual(lib.parseRepos(['x/y', ' ']).repos, ['x/y']);
  assert.deepEqual(lib.parseRepos(undefined), { repos: [], invalid: [] });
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
  });
  assert.deepEqual(pr, {
    id: 'a/b#7', repo: 'a/b', kind: 'pr', number: 7, title: 'Fix', body: 'Details here', author: 'kim', labels: ['bug'],
    url: 'https://github.com/a/b/pull/7', createdAt: '2026-01-01T00:00:00Z', updatedAt: '2026-01-02T00:00:00Z',
    draft: true, branch: 'fix', fromFork: true, ci: 'failure', review: 'changes',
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
    head_pipeline: { status: 'running' },
  });
  assert.equal(mr.id, 'g/p#!3');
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
