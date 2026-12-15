'use strict';
// Pure helpers for the PR traffic-light card. No I/O, no network, no tokens.
// The core writes summary.json. This module only turns that document into items.json.

const path = require('node:path');

const SUPPORTED_VERSION = 1;
const LIGHTS = new Set(['red', 'yellow', 'green']);
const ACTIONS = new Set(['fix', 'none']);
const LIGHT_ORDER = { red: 0, yellow: 1, green: 2 };
const ID_RE = /^pr_[0-9a-f]{20}$/;

/**
 * UTF-8 budget for the compact items.json this module serializes.
 * Pylon will not render a file over 5 MiB (PluginItemsLimits.MaxFileBytes).
 * Four mebibytes stays under that cap.
 */
const MAX_SNAPSHOT_BYTES = 4 * 1024 * 1024;

const LIGHT_LABELS = { red: '빨강', yellow: '노랑', green: '초록' };
const REVIEW_LABELS = {
  approved: '승인',
  changes: '변경 요청',
  required: '리뷰 대기',
  none: '리뷰 없음',
};
const REASON_LABELS = {
  conflict: '충돌',
  'ci-failed': 'CI 실패',
  draft: '초안',
  'ci-pending': 'CI 진행 중',
  changes: '변경 요청',
  'review-wait': '리뷰 대기',
  behind: '베이스보다 뒤처짐',
  blocked: '병합이 막힘',
  unknown: '충돌 여부를 모름',
};

function isSensitiveEnvName(name) {
  return /token|secret|password|credential|authorization|api[-_]?key/i.test(String(name || ''));
}

function isInsideDataDir(dataDir, file) {
  const root = path.resolve(String(dataDir || ''));
  const full = path.resolve(String(file || ''));
  return full === root || full.startsWith(root + path.sep);
}

function ageLabel(iso, nowMs) {
  const then = Date.parse(String(iso || ''));
  if (!Number.isFinite(then)) return '업데이트 시각 없음';
  const days = Math.floor((nowMs - then) / 86400000);
  if (days <= 0) return '오늘';
  if (days === 1) return '1일 전';
  return `${days}일 전`;
}

function redact(text) {
  return String(text || '').replace(/\b(?:ghp_|gho_|ghu_|ghs_|github_pat_|glpat-|xox[baprs]-)[A-Za-z0-9_-]{8,}/g, '[redacted]');
}

function emptyCard(message) {
  return {
    version: SUPPORTED_VERSION,
    badgeCount: 0,
    updatedAt: null,
    status: 'waiting',
    message,
    totals: { prCount: 0, redCount: 0, yellowCount: 0, greenCount: 0, newlyRedCount: 0 },
    items: [],
  };
}

function pickReasons(raw) {
  if (!Array.isArray(raw)) return [];
  const seen = new Set();
  const reasons = [];
  for (const code of raw) {
    if (typeof code !== 'string' || !Object.prototype.hasOwnProperty.call(REASON_LABELS, code) || seen.has(code)) continue;
    seen.add(code);
    reasons.push({ code, label: REASON_LABELS[code] });
  }
  return reasons;
}

function checkText(raw) {
  const names = Array.isArray(raw.failedChecks)
    ? raw.failedChecks.filter((name) => typeof name === 'string' && name && name.length <= 80).slice(0, 8)
    : [];
  if (raw.ci === 'failure') {
    return names.length ? names.map(redact).join(', ') : '실패한 체크 이름을 알지 못함';
  }
  if (raw.ci === 'pending') return 'CI 진행 중';
  if (raw.ci === 'success') return 'CI 통과';
  return 'CI 없음';
}

function conflictLabel(raw) {
  if (raw.conflictKnown === true && raw.conflict === true) return '충돌';
  if (raw.conflictKnown === true && raw.conflict === false) return '충돌 없음';
  return '충돌 미확인';
}

function pickItem(raw, nowMs) {
  if (!raw || typeof raw.id !== 'string' || !ID_RE.test(raw.id)) return null;
  if (!LIGHTS.has(raw.light) || !ACTIONS.has(raw.action)) return null;
  if (typeof raw.repo !== 'string' || !raw.repo || raw.repo.includes('..') || raw.repo.startsWith('-')) return null;
  if (!Number.isInteger(raw.number) || raw.number <= 0) return null;
  const title = redact(typeof raw.title === 'string' ? raw.title : '').slice(0, 200);
  const reasons = pickReasons(raw.reasons);
  const review = Object.prototype.hasOwnProperty.call(REVIEW_LABELS, raw.review) ? raw.review : 'none';
  const action = raw.action;
  const light = raw.light;
  return {
    id: raw.id,
    repo: raw.repo,
    number: raw.number,
    title: title || '제목 없음',
    line: `${raw.repo}#${raw.number}`,
    light,
    lightLabel: LIGHT_LABELS[light],
    newlyRed: raw.newlyRed === true && light === 'red',
    checkText: checkText(raw),
    review,
    reviewLabel: REVIEW_LABELS[review],
    conflictLabel: conflictLabel(raw),
    draft: raw.draft === true,
    fromFork: raw.fromFork === true,
    worktreeLinked: typeof raw.worktreeId === 'string' && /^[A-Za-z0-9][A-Za-z0-9_-]{0,40}$/.test(raw.worktreeId),
    hostLabel: raw.host === 'gitlab' ? 'GitLab' : 'GitHub',
    updatedAt: typeof raw.updatedAt === 'string' ? raw.updatedAt : null,
    ageLabel: ageLabel(raw.updatedAt, nowMs),
    reasons,
    reasonText: reasons.map((reason) => reason.label).join(' · '),
    action,
    actionLabel: action === 'fix' ? 'CI 수정 시작' : '',
    canPropose: action === 'fix' && light === 'red',
  };
}

function limitCard(card, maxBytes) {
  const budget = maxBytes > 0 ? maxBytes : MAX_SNAPSHOT_BYTES;
  let items = card.items;
  let dropped = 0;
  while (items.length > 0 && Buffer.byteLength(JSON.stringify({ ...card, items })) > budget) {
    items = items.slice(0, -1);
    dropped += 1;
  }
  if (dropped === 0) return card;
  const note = `용량 한도로 ${items.length}개만 표시합니다 (${dropped}개 생략).`;
  return recount({
    ...card,
    items,
    status: 'truncated',
    message: card.message ? `${card.message} ${note}` : note,
  });
}

function recount(card) {
  const redCount = card.items.filter((item) => item.light === 'red').length;
  const yellowCount = card.items.filter((item) => item.light === 'yellow').length;
  const greenCount = card.items.filter((item) => item.light === 'green').length;
  const newlyRedCount = card.items.filter((item) => item.newlyRed).length;
  return {
    ...card,
    // The badge is "newly failed and not dealt with yet". The core decides when a row stops being that;
    // a red row the user has already opened no longer counts.
    badgeCount: newlyRedCount,
    totals: {
      prCount: card.items.length,
      redCount,
      yellowCount,
      greenCount,
      newlyRedCount,
    },
  };
}

/**
 * Card payload for items.json. Unknown fields (urls, notes, paths, tokens) are dropped.
 * The card sends only item.id back. Starting an agent is the core's job.
 * @param {object|null} summary
 * @param {{ nowMs?: number, maxBytes?: number }} [options]
 */
function buildCard(summary, options = {}) {
  const nowMs = typeof options.nowMs === 'number' ? options.nowMs : Date.now();
  if (summary == null) return emptyCard('PR 요약을 기다리는 중입니다.');
  if (summary.unreadable) return emptyCard('요약을 읽지 못했습니다.');
  if (summary.version !== SUPPORTED_VERSION || !Array.isArray(summary.pullRequests)) {
    return emptyCard('이 플러그인이 읽지 못하는 요약 형식입니다.');
  }

  const items = summary.pullRequests.map((row) => pickItem(row, nowMs)).filter(Boolean).sort((a, b) => {
    if (a.newlyRed !== b.newlyRed) return a.newlyRed ? -1 : 1;
    const byLight = LIGHT_ORDER[a.light] - LIGHT_ORDER[b.light];
    if (byLight !== 0) return byLight;
    return String(b.updatedAt || '').localeCompare(String(a.updatedAt || ''));
  });
  let message = typeof summary.message === 'string' ? summary.message : '';
  if (!message && items.length === 0) message = '열린 PR이 없습니다.';
  const card = recount({
    version: SUPPORTED_VERSION,
    badgeCount: 0,
    updatedAt: typeof summary.generatedAt === 'string' ? summary.generatedAt : null,
    status: items.length === 0 ? 'empty' : summary.truncated ? 'truncated' : (summary.status || 'ok'),
    message,
    totals: { prCount: 0, redCount: 0, yellowCount: 0, greenCount: 0, newlyRedCount: 0 },
    items,
  });
  return limitCard(card, options.maxBytes || MAX_SNAPSHOT_BYTES);
}

module.exports = {
  SUPPORTED_VERSION,
  MAX_SNAPSHOT_BYTES,
  REASON_LABELS,
  isSensitiveEnvName,
  isInsideDataDir,
  ageLabel,
  redact,
  buildCard,
};
