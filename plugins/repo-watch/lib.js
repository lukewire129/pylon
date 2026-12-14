'use strict';
// Pure helpers of the repo-watch plugin (no I/O) so they can be tested without gh/glab.

const REPO_RE = /^[A-Za-z0-9_.-]+(\/[A-Za-z0-9_.-]+)+$/;
const MAX_ITEMS_PER_KIND = 100;
const MAX_BODY_CHARS = 6000;
const DEFAULT_KINDS = 'all';
const DEFAULT_INTERVAL_SEC = 240;
const MIN_INTERVAL_SEC = 60;
const VALID_KINDS = new Set(['all', 'pr', 'issue']);

function normalizeKinds(value, fallback = DEFAULT_KINDS) {
  const s = typeof value === 'string' ? value.trim().toLowerCase() : '';
  return VALID_KINDS.has(s) ? s : fallback;
}

function normalizeInterval(value, fallback = DEFAULT_INTERVAL_SEC) {
  const n = Number(value);
  return Number.isFinite(n) && n > 0 ? Math.max(MIN_INTERVAL_SEC, Math.round(n)) : fallback;
}

function parseRepoSettings(raw) {
  if (!raw) return {};
  if (typeof raw === 'string') {
    try {
      const parsed = JSON.parse(raw);
      return parsed && typeof parsed === 'object' && !Array.isArray(parsed) ? parsed : {};
    } catch {
      return {};
    }
  }
  return typeof raw === 'object' && !Array.isArray(raw) ? raw : {};
}

/** Newest issues and PRs written to items.json across every repo. One repo's full fetch (100 + 100) still fits. */
const MAX_ITEMS_TOTAL = 200;

/**
 * UTF-8 budget for the compact items.json this module serializes.
 * Pylon will not render a file over 5 MiB (PluginItemsLimits.MaxFileBytes). One repository of 200 full
 * Korean bodies is about 3.5 MiB and must still fit; three repositories were about 10.6 MiB and must not.
 * Four mebibytes stays a full mebibyte under that cap.
 */
const MAX_SNAPSHOT_BYTES = 4 * 1024 * 1024;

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

const SOURCE_RE = /^(gh|github|gl|gitlab)(?:@([A-Za-z0-9][A-Za-z0-9.-]*))?:(.+)$/i;

/**
 * One "repos" line -> a source. A line is `path`, or `<prefix>[@host]:path`:
 *   gh:owner/repo                     GitHub (github.com)
 *   gh@ghe.example.com:owner/repo     GitHub Enterprise
 *   gl:group/project                  GitLab (the configured GitLab address, else gitlab.com)
 *   gl@git.example.com:group/project  another GitLab server
 * A line without prefix uses the default host ("host" setting; "both" means GitHub).
 * Returns { repos: [{ host, hostName, repo, key }], invalid }. `key` is the path, or `hostName:path` when two
 * sources share the same path, so ids and the card's repo filter stay unique.
 */
function parseSources(input, defaults = {}) {
  const lines = Array.isArray(input) ? input : String(input ?? '').split(/\r?\n/);
  const defaultHost = defaults.host === 'gitlab' ? 'gitlab' : 'github';
  const defaultGitlabHost = String(defaults.gitlabHost || '').trim() || 'gitlab.com';
  const sources = [];
  const invalid = [];
  for (const raw of lines) {
    const line = String(raw).trim();
    if (!line) continue;
    let host = defaultHost;
    let explicitHost = '';
    let repo = line;
    const m = SOURCE_RE.exec(line);
    if (m) {
      host = /^g(h|ithub)$/i.test(m[1]) ? 'github' : 'gitlab';
      explicitHost = m[2] || '';
      repo = m[3].trim();
    }
    if (!REPO_RE.test(repo) || repo.startsWith('-') || explicitHost.startsWith('-')) {
      invalid.push(line);
      continue;
    }
    const hostName = (explicitHost || (host === 'gitlab' ? defaultGitlabHost : 'github.com')).toLowerCase();
    sources.push({ host, hostName, repo, key: repo });
  }
  return { repos: finalizeSources(sources), invalid };
}

const HOST_RE = /^[A-Za-z0-9][A-Za-z0-9.-]*$/;

/**
 * Sources of the settings: config.sources = [{ kind: "github"|"gitlab", host: "" | "ghe.example.com", repos: ["a/b"], repoSettings: '{"a/b":{"kinds":"pr","interval":120}}' }].
 * A config from before sources existed ({ host, gitlabHost, repos }) still works through parseSources.
 * Returns { repos: [{ host, hostName, repo, key, kinds, intervalSec }], invalid }; `key` is the path, or `hostName:path` when two sources share a path.
 */
function sourcesFromConfig(config) {
  const cfg = config || {};
  const fallbackKinds = normalizeKinds(cfg.kinds, DEFAULT_KINDS);
  const fallbackInterval = normalizeInterval(cfg.interval, DEFAULT_INTERVAL_SEC);
  if (!Array.isArray(cfg.sources)) {
    const legacy = parseSources(cfg.repos, cfg);
    return {
      repos: legacy.repos.map((s) => ({ ...s, kinds: fallbackKinds, intervalSec: fallbackInterval })),
      invalid: legacy.invalid,
    };
  }

  const found = [];
  const invalid = [];
  for (const item of cfg.sources) {
    if (!item || typeof item !== 'object') continue;
    const host = item.kind === 'gitlab' ? 'gitlab' : 'github';
    const typed = String(item.host ?? '').trim().toLowerCase();
    if (typed && (!HOST_RE.test(typed) || typed.startsWith('-'))) {
      invalid.push(`서버 주소: ${typed}`);
      continue;
    }
    const hostName = typed || (host === 'gitlab' ? 'gitlab.com' : 'github.com');
    const lines = Array.isArray(item.repos) ? item.repos : String(item.repos ?? '').split(/\r?\n/);
    const { repos, invalid: bad } = parseRepos(lines);
    const settingsMap = parseRepoSettings(item.repoSettings);
    invalid.push(...bad);
    for (const repo of repos) {
      const opts = settingsMap[repo] && typeof settingsMap[repo] === 'object' ? settingsMap[repo] : {};
      const kinds = normalizeKinds(opts.kinds, fallbackKinds);
      const intervalSec = normalizeInterval(opts.interval, fallbackInterval);
      found.push({ host, hostName, repo, key: repo, kinds, intervalSec });
    }
  }
  return { repos: finalizeSources(found), invalid };
}

/**
 * Decides which repos are due to be polled at `nowMs` and how long to wait after polling them.
 * `schedule` maps `source.key` -> `{ nextCheckAt, kinds, intervalSec }`.
 */
function planPoll(repos, schedule, nowMs) {
  const activeKeys = new Set(repos.map((r) => r.key));
  for (const key of schedule.keys()) {
    if (!activeKeys.has(key)) schedule.delete(key);
  }
  const due = [];
  for (const source of repos) {
    const entry = schedule.get(source.key);
    const configChanged = !entry || entry.kinds !== source.kinds || entry.intervalSec !== source.intervalSec;
    if (configChanged || entry.nextCheckAt <= nowMs) {
      due.push(source);
    }
  }
  return due;
}

function nextWaitMs(repos, schedule, nowMs) {
  if (repos.length === 0) return DEFAULT_INTERVAL_SEC * 1000;
  let earliest = Infinity;
  for (const source of repos) {
    const entry = schedule.get(source.key);
    const dueAt = entry ? entry.nextCheckAt : nowMs;
    if (dueAt < earliest) earliest = dueAt;
  }
  if (!Number.isFinite(earliest)) return DEFAULT_INTERVAL_SEC * 1000;
  return Math.max(1000, earliest - nowMs);
}

/** Drops duplicates (same kind, server and path) and gives colliding paths a host-qualified key. */
function finalizeSources(list) {
  const sources = [];
  for (const s of list) {
    if (!sources.some((x) => x.host === s.host && x.hostName === s.hostName && x.repo === s.repo)) sources.push({ ...s });
  }
  const counts = new Map();
  for (const s of sources) counts.set(s.repo, (counts.get(s.repo) || 0) + 1);
  for (const s of sources) if (counts.get(s.repo) > 1) s.key = `${s.hostName}:${s.repo}`;
  return sources;
}

/** Keeps only owner/repo shaped paths, once each, in the given order (discovery output is untrusted text). */
function cleanPaths(paths) {
  const seen = new Set();
  const result = [];
  for (const raw of paths) {
    const path = String(raw ?? '').trim();
    if (path && REPO_RE.test(path) && !path.startsWith('-') && !seen.has(path)) {
      seen.add(path);
      result.push(path);
    }
  }
  return result;
}

/** Which kinds to fetch for the "kinds" setting. */
function kindsToFetch(kinds) {
  return { pr: kinds !== 'issue', issue: kinds !== 'pr' };
}

function ghArgs(kind, repo) {
  if (kind === 'pr') {
    return ['pr', 'list', '-R', repo, '--state', 'open', '--limit', String(MAX_ITEMS_PER_KIND), '--json',
      'number,title,body,author,labels,url,updatedAt,createdAt,headRefName,isDraft,isCrossRepository,reviewDecision,statusCheckRollup,comments'];
  }
  return ['issue', 'list', '-R', repo, '--state', 'open', '--limit', String(MAX_ITEMS_PER_KIND), '--json',
    'number,title,body,author,labels,url,updatedAt,createdAt,comments'];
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

const countComments = (raw) => {
  if (Array.isArray(raw)) return raw.length;
  const n = Number(raw);
  return Number.isFinite(n) && n > 0 ? Math.floor(n) : 0;
};

function normalize(host, kind, repo, raw, key = repo, hostName = hostNameFor(host, '')) {
  const where = { host, hostName, repoKey: key };
  if (host === 'gitlab') {
    const number = raw.iid;
    return {
      id: `${key}#${kind === 'pr' ? '!' : ''}${number}`,
      repo, kind, number, ...where,
      title: raw.title || '',
      body: clip(raw.description),
      author: (raw.author && (raw.author.username || raw.author.name)) || '',
      labels: labelNames(raw.labels),
      url: raw.web_url || '',
      createdAt: raw.created_at || '',
      updatedAt: raw.updated_at || raw.created_at || '',
      commentCount: countComments(raw.user_notes_count),
      draft: kind === 'pr' ? Boolean(raw.draft || raw.work_in_progress) : false,
      branch: kind === 'pr' ? raw.source_branch || '' : '',
      fromFork: kind === 'pr' ? Boolean(raw.source_project_id && raw.target_project_id && raw.source_project_id !== raw.target_project_id) : false,
      ci: kind === 'pr' ? summarizePipeline(raw.head_pipeline && raw.head_pipeline.status) : 'none',
      review: 'none',
    };
  }
  const isPr = kind === 'pr';
  return {
    id: `${key}#${raw.number}`,
    repo, kind, number: raw.number, ...where,
    title: raw.title || '',
    body: clip(raw.body),
    author: (raw.author && raw.author.login) || '',
    labels: labelNames(raw.labels),
    url: raw.url || '',
    createdAt: raw.createdAt || '',
    updatedAt: raw.updatedAt || raw.createdAt || '',
    commentCount: countComments(raw.comments),
    draft: isPr ? Boolean(raw.isDraft) : false,
    branch: isPr ? raw.headRefName || '' : '',
    fromFork: isPr ? Boolean(raw.isCrossRepository) : false,
    ci: isPr ? summarizeChecks(raw.statusCheckRollup) : 'none',
    review: isPr ? reviewFromGh(raw.reviewDecision) : 'none',
  };
}

const NEW_COMMENT_WINDOW_MS = 24 * 3600 * 1000;

/** Marks which items or comments appeared since the previous run. The first run only records a baseline (nothing is "new"). */
function applySeen(items, seen, nowIso) {
  const initialized = Boolean(seen && seen.initialized);
  const known = (seen && seen.items) || {};
  const knownComments = (seen && seen.comments) || {};
  const nowMs = Date.parse(nowIso);
  const next = {};
  const nextComments = {};
  for (const item of items) {
    const prior = known[item.id];
    next[item.id] = prior || (initialized ? nowIso : 'baseline');
    item.firstSeenAt = next[item.id] === 'baseline' ? null : next[item.id];

    const currentCount = countComments(item.commentCount);
    const prevComment = knownComments[item.id];
    if (!initialized || !prior || !prevComment || typeof prevComment !== 'object') {
      nextComments[item.id] = { count: currentCount, newCount: 0, lastNewAt: null };
      item.newComments = 0;
      item.newCommentAt = null;
      continue;
    }

    const prevCount = countComments(prevComment.count);
    const delta = currentCount - prevCount;
    let newCount = 0;
    let lastNewAt = null;
    if (delta > 0) {
      newCount = countComments(prevComment.newCount) + delta;
      lastNewAt = nowIso;
    } else if (delta === 0 && countComments(prevComment.newCount) > 0 && prevComment.lastNewAt) {
      const prevMs = Date.parse(prevComment.lastNewAt);
      if (Number.isFinite(nowMs) && Number.isFinite(prevMs) && nowMs - prevMs < NEW_COMMENT_WINDOW_MS) {
        newCount = countComments(prevComment.newCount);
        lastNewAt = prevComment.lastNewAt;
      }
    }
    nextComments[item.id] = { count: currentCount, newCount, lastNewAt };
    item.newComments = newCount;
    item.newCommentAt = lastNewAt;
  }
  return { initialized: true, items: next, comments: nextComments };
}

function sortItems(items) {
  return [...items].sort((a, b) => String(b.updatedAt).localeCompare(String(a.updatedAt)));
}

/** Server name Pylon matches git remotes against: github.com, or the configured / default GitLab host. */
function hostNameFor(host, gitlabHost) {
  if (host === 'gitlab') return String(gitlabHost || '').trim() || 'gitlab.com';
  return 'github.com';
}

/** items.json is compact. Indentation alone does not cause the 5 MiB failure, but it adds needless bytes on top of Korean bodies. */
function serializeSnapshot(snapshot) {
  return JSON.stringify(snapshot);
}

function omissionNote(kept, omitted) {
  return `용량 한도로 최신 ${kept}개만 표시합니다 (${omitted}개 생략).`;
}

function withOmission(message, kept, total) {
  const omitted = total - kept;
  if (omitted <= 0) return message || '';
  const note = omissionNote(kept, omitted);
  return message ? `${message} ${note}` : note;
}

function assembleSnapshot(meta, items) {
  // Identity, not item.repo: callers may hand us rows that have not been normalized yet.
  const kept = new Set(items);
  const failed = meta.repoResults.filter((r) => !r.ok);
  const repoResults = meta.repoResults;
  return {
    schema: 1,
    updatedAt: meta.nowIso,
    status: repoResults.length === 0 ? 'waiting' : failed.length === repoResults.length ? 'error' : failed.length ? 'partial' : 'ok',
    message: meta.message,
    badgeCount: items.filter((i) => Boolean(i.firstSeenAt) || (i.newComments || 0) > 0).length,
    host: meta.host,
    hostName: meta.hostName || hostNameFor(meta.host, ''),
    intervalSec: meta.intervalSec,
    repos: repoResults.map((r) => ({
      repo: r.repo,
      ok: r.ok,
      error: r.error || null,
      stale: Boolean(r.stale),
      count: r.items.reduce((n, item) => n + (kept.has(item) ? 1 : 0), 0),
      ...(r.kinds ? { kinds: r.kinds } : {}),
      ...(r.intervalSec ? { intervalSec: r.intervalSec } : {}),
      ...(r.checkedAt ? { checkedAt: r.checkedAt } : {}),
    })),
    items,
  };
}

/**
 * Keeps the newest rows that fit both the row cap and the byte budget.
 * The byte check serializes the snapshot we would actually write, omission note included,
 * so the note itself cannot push the file over the budget.
 */
function limitSnapshot(sorted, meta) {
  const total = sorted.length;
  const capped = sorted.slice(0, MAX_ITEMS_TOTAL);
  const snapshotFor = (count) => assembleSnapshot(
    { ...meta, message: withOmission(meta.message, count, total) },
    capped.slice(0, count),
  );

  if (Buffer.byteLength(serializeSnapshot(snapshotFor(capped.length)), 'utf8') <= MAX_SNAPSHOT_BYTES) {
    return snapshotFor(capped.length);
  }

  let low = 0;
  let high = capped.length;
  while (low < high) {
    const mid = Math.ceil((low + high) / 2);
    const bytes = Buffer.byteLength(serializeSnapshot(snapshotFor(mid)), 'utf8');
    if (bytes <= MAX_SNAPSHOT_BYTES) low = mid;
    else high = mid - 1;
  }
  return snapshotFor(low);
}

function buildSnapshot({ host, hostName, intervalSec, repoResults, nowIso, message }) {
  const sorted = sortItems(repoResults.flatMap((r) => r.items));
  return limitSnapshot(sorted, { host, hostName, intervalSec, repoResults, nowIso, message });
}

module.exports = {
  parseRepos, parseSources, sourcesFromConfig, cleanPaths, kindsToFetch, ghArgs, glabArgs, summarizeChecks, summarizePipeline,
  reviewFromGh, normalize, applySeen, sortItems, buildSnapshot, hostNameFor, serializeSnapshot,
  normalizeKinds, normalizeInterval, parseRepoSettings, planPoll, nextWaitMs,
  MAX_ITEMS_PER_KIND, MAX_BODY_CHARS, MAX_ITEMS_TOTAL, MAX_SNAPSHOT_BYTES,
  DEFAULT_KINDS, DEFAULT_INTERVAL_SEC, MIN_INTERVAL_SEC,
};
