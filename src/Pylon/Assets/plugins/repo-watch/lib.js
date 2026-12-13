'use strict';
// Pure helpers of the repo-watch plugin (no I/O) so they can be tested without gh/glab.

const REPO_RE = /^[A-Za-z0-9_.-]+(\/[A-Za-z0-9_.-]+)+$/;
const MAX_ITEMS_PER_KIND = 100;
const MAX_BODY_CHARS = 6000;

/** "a/b\n c/d \n\n" or ["a/b"] -> { repos: ["a/b","c/d"], invalid: [...] }. Rejects anything that is not owner/repo shaped (also blocks "-flag" injection). */
function parseRepos(input) {
  const lines = Array.isArray(input) ? input : String(input ?? '').split(/\r?\n/);
  const repos = [];
  const invalid = [];
  for (const raw of lines) {
    const line = String(raw).trim();
    if (!line) continue;
    if (REPO_RE.test(line) && !line.startsWith('-')) {
      if (!repos.includes(line)) repos.push(line);
    } else {
      invalid.push(line);
    }
  }
  return { repos, invalid };
}

/** Which kinds to fetch for the "kinds" setting. */
function kindsToFetch(kinds) {
  return { pr: kinds !== 'issue', issue: kinds !== 'pr' };
}

function ghArgs(kind, repo) {
  if (kind === 'pr') {
    return ['pr', 'list', '-R', repo, '--state', 'open', '--limit', String(MAX_ITEMS_PER_KIND), '--json',
      'number,title,body,author,labels,url,updatedAt,createdAt,headRefName,isDraft,isCrossRepository,reviewDecision,statusCheckRollup'];
  }
  return ['issue', 'list', '-R', repo, '--state', 'open', '--limit', String(MAX_ITEMS_PER_KIND), '--json',
    'number,title,body,author,labels,url,updatedAt,createdAt'];
}

// glab spells the JSON switch differently: `mr list -F json` but `issue list -O json`.
function glabArgs(kind, repo) {
  if (kind === 'pr') return ['mr', 'list', '-R', repo, '-F', 'json', '-P', String(MAX_ITEMS_PER_KIND)];
  return ['issue', 'list', '-R', repo, '-O', 'json', '-P', String(MAX_ITEMS_PER_KIND)];
}

/** gh statusCheckRollup (CheckRun + StatusContext mix) -> success | failure | pending | none */
function summarizeChecks(rollup) {
  if (!Array.isArray(rollup) || rollup.length === 0) return 'none';
  let pending = false;
  for (const c of rollup) {
    const state = String(c.conclusion || c.state || c.status || '').toUpperCase();
    if (['FAILURE', 'ERROR', 'TIMED_OUT', 'CANCELLED', 'STARTUP_FAILURE', 'ACTION_REQUIRED'].includes(state)) return 'failure';
    if (['PENDING', 'QUEUED', 'IN_PROGRESS', 'WAITING', 'REQUESTED', 'EXPECTED', ''].includes(state)) pending = true;
  }
  return pending ? 'pending' : 'success';
}

function summarizePipeline(status) {
  const s = String(status || '').toLowerCase();
  if (!s) return 'none';
  if (['success', 'passed'].includes(s)) return 'success';
  if (['failed', 'canceled', 'cancelled'].includes(s)) return 'failure';
  if (['skipped', 'manual'].includes(s)) return 'none';
  return 'pending'; // running, pending, created, waiting_for_resource, preparing, scheduled...
}

function reviewFromGh(decision) {
  switch (String(decision || '').toUpperCase()) {
    case 'APPROVED': return 'approved';
    case 'CHANGES_REQUESTED': return 'changes';
    case 'REVIEW_REQUIRED': return 'required';
    default: return 'none';
  }
}

const clip = (text) => {
  const t = String(text || '');
  return t.length > MAX_BODY_CHARS ? t.slice(0, MAX_BODY_CHARS) : t;
};

const labelNames = (labels) => (Array.isArray(labels) ? labels : []).map((l) => (typeof l === 'string' ? l : l && l.name)).filter(Boolean);

function normalize(host, kind, repo, raw) {
  if (host === 'gitlab') {
    const number = raw.iid;
    return {
      id: `${repo}#${kind === 'pr' ? '!' : ''}${number}`,
      repo, kind, number,
      title: raw.title || '',
      body: clip(raw.description),
      author: (raw.author && (raw.author.username || raw.author.name)) || '',
      labels: labelNames(raw.labels),
      url: raw.web_url || '',
      createdAt: raw.created_at || '',
      updatedAt: raw.updated_at || raw.created_at || '',
      draft: kind === 'pr' ? Boolean(raw.draft || raw.work_in_progress) : false,
      branch: kind === 'pr' ? raw.source_branch || '' : '',
      fromFork: kind === 'pr' ? Boolean(raw.source_project_id && raw.target_project_id && raw.source_project_id !== raw.target_project_id) : false,
      ci: kind === 'pr' ? summarizePipeline(raw.head_pipeline && raw.head_pipeline.status) : 'none',
      review: 'none',
    };
  }
  const isPr = kind === 'pr';
  return {
    id: `${repo}#${raw.number}`,
    repo, kind, number: raw.number,
    title: raw.title || '',
    body: clip(raw.body),
    author: (raw.author && raw.author.login) || '',
    labels: labelNames(raw.labels),
    url: raw.url || '',
    createdAt: raw.createdAt || '',
    updatedAt: raw.updatedAt || raw.createdAt || '',
    draft: isPr ? Boolean(raw.isDraft) : false,
    branch: isPr ? raw.headRefName || '' : '',
    fromFork: isPr ? Boolean(raw.isCrossRepository) : false,
    ci: isPr ? summarizeChecks(raw.statusCheckRollup) : 'none',
    review: isPr ? reviewFromGh(raw.reviewDecision) : 'none',
  };
}

/** Marks which items appeared since the previous run. The first run only records a baseline (nothing is "new"). */
function applySeen(items, seen, nowIso) {
  const initialized = Boolean(seen && seen.initialized);
  const known = (seen && seen.items) || {};
  const next = {};
  for (const item of items) {
    const prior = known[item.id];
    next[item.id] = prior || (initialized ? nowIso : 'baseline');
    item.firstSeenAt = next[item.id] === 'baseline' ? null : next[item.id];
  }
  return { initialized: true, items: next };
}

function sortItems(items) {
  return [...items].sort((a, b) => String(b.updatedAt).localeCompare(String(a.updatedAt)));
}

/** Server name Pylon matches git remotes against: github.com, or the configured / default GitLab host. */
function hostNameFor(host, gitlabHost) {
  if (host === 'gitlab') return String(gitlabHost || '').trim() || 'gitlab.com';
  return 'github.com';
}

function buildSnapshot({ host, hostName, intervalSec, repoResults, nowIso, message }) {
  const items = sortItems(repoResults.flatMap((r) => r.items));
  const failed = repoResults.filter((r) => !r.ok);
  const badgeCount = items.filter((i) => Boolean(i.firstSeenAt)).length;
  return {
    schema: 1,
    updatedAt: nowIso,
    status: repoResults.length === 0 ? 'waiting' : failed.length === repoResults.length ? 'error' : failed.length ? 'partial' : 'ok',
    message: message || '',
    badgeCount,
    host,
    hostName: hostName || hostNameFor(host, ''),
    intervalSec,
    repos: repoResults.map((r) => ({ repo: r.repo, ok: r.ok, error: r.error || null, stale: Boolean(r.stale), count: r.items.length })),
    items,
  };
}

module.exports = {
  parseRepos, kindsToFetch, ghArgs, glabArgs, summarizeChecks, summarizePipeline,
  reviewFromGh, normalize, applySeen, sortItems, buildSnapshot, hostNameFor, MAX_ITEMS_PER_KIND, MAX_BODY_CHARS,
};
