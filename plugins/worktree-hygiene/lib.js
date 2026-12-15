'use strict';
// Pure helpers for the worktree-hygiene card. No I/O, no network, no tokens.
// The core writes summary.json. This module only turns that document into items.json.

const path = require('node:path');

const SUPPORTED_VERSION = 1;
const GRADES = new Set(['safe', 'caution', 'blocked']);
const ACTIONS = new Set(['remove', 'prune', 'none']);
const GRADE_ORDER = { safe: 0, caution: 1, blocked: 2 };
const ACTION_ORDER = { remove: 0, prune: 1, none: 2 };

/**
 * UTF-8 budget for the compact items.json this module serializes.
 * Pylon will not render a file over 5 MiB (PluginItemsLimits.MaxFileBytes).
 * Four mebibytes stays under that cap.
 */
const MAX_SNAPSHOT_BYTES = 4 * 1024 * 1024;

const REASON_LABELS = {
  main: '메인 워크트리',
  locked: '잠긴 워크트리',
  running: '에이전트 실행 중',
  open: '열려 있는 작업',
  missing: '폴더 없음',
  'unknown-status': '변경 여부를 확인하지 못함',
  dirty: '커밋하지 않은 변경',
  unpushed: '푸시하지 않은 커밋',
  'unknown-base': '기준 브랜치를 찾지 못함',
  unmerged: '기본 브랜치에 병합되지 않음',
  unlisted: 'Git 목록에 없음',
};

const GRADE_LABELS = { safe: '안전', caution: '주의', blocked: '위험' };
const ACTION_LABELS = { remove: '정리 제안', prune: '등록만 정리', none: '' };

function isSensitiveEnvName(name) {
  return /token|secret|password|credential|authorization|api[-_]?key/i.test(String(name || ''));
}

function isInsideDataDir(dataDir, file) {
  const root = path.resolve(String(dataDir || ''));
  const full = path.resolve(String(file || ''));
  return full === root || full.startsWith(root + path.sep);
}

function formatBytes(bytes) {
  if (typeof bytes !== 'number' || !Number.isFinite(bytes) || bytes < 0) return '크기 미측정';
  if (bytes < 1024) return `${Math.round(bytes)} B`;
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(bytes < 10 * 1024 ? 1 : 0)} KB`;
  if (bytes < 1024 * 1024 * 1024) return `${(bytes / (1024 * 1024)).toFixed(bytes < 10 * 1024 * 1024 ? 1 : 0)} MB`;
  return `${(bytes / (1024 * 1024 * 1024)).toFixed(2)} GB`;
}

function ageLabel(iso, nowMs) {
  const then = Date.parse(String(iso || ''));
  if (!Number.isFinite(then)) return '활동 시각 없음';
  const days = Math.floor((nowMs - then) / 86400000);
  if (days <= 0) return '오늘';
  if (days === 1) return '1일 전';
  return `${days}일 전`;
}

function emptyCard(message) {
  return {
    version: SUPPORTED_VERSION,
    badgeCount: 0,
    updatedAt: null,
    status: 'waiting',
    message,
    totals: { worktreeCount: 0, candidateCount: 0, reclaimableBytes: 0 },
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

/**
 * Why a row has no clean-up button, in words. A worktree that is only held by a running agent or an open
 * terminal says what frees it; with uncommitted, unpushed or unmerged work left that would not be true.
 */
function blockedText(raw, reasons) {
  if (reasons.length === 0) return '지금은 정리할 수 없습니다.';
  const text = `정리할 수 없는 이유: ${reasons.map((reason) => reason.label).join(' · ')}`;
  const onlyInUse = reasons.every((reason) => reason.code === 'running' || reason.code === 'open')
    && raw.isMain !== true && raw.merged === true && raw.uncommittedCount === 0 && raw.unpushedCount === 0;
  return onlyInUse ? `${text}. 에이전트를 끝내고 터미널을 닫으면 정리할 수 있습니다.` : text;
}

function pickItem(raw, nowMs) {
  if (!raw || typeof raw.id !== 'string' || !/^wt_[0-9a-f]{20}$/.test(raw.id)) return null;
  if (!GRADES.has(raw.grade) || !ACTIONS.has(raw.action)) return null;
  const reasons = pickReasons(raw.reasons);
  const sizeBytes = typeof raw.sizeBytes === 'number' && Number.isFinite(raw.sizeBytes) && raw.sizeBytes >= 0
    ? Math.round(raw.sizeBytes)
    : null;
  const action = raw.action;
  const canPropose = action === 'remove' || action === 'prune';
  return {
    id: raw.id,
    projectName: typeof raw.projectName === 'string' ? raw.projectName : '',
    branch: typeof raw.branch === 'string' ? raw.branch : '',
    grade: raw.grade,
    gradeLabel: GRADE_LABELS[raw.grade],
    action,
    // Git no longer lists it: what is left is Pylon's entry and maybe a leftover folder, not a git registration.
    actionLabel: action === 'prune' && reasons.some((reason) => reason.code === 'unlisted') ? '남은 항목 정리' : ACTION_LABELS[action],
    canPropose,
    // Nothing to open when the folder is gone.
    canOpen: !reasons.some((reason) => reason.code === 'missing' || reason.code === 'unlisted'),
    reasons,
    reasonText: canPropose ? reasons.map((reason) => reason.label).join(' · ') : blockedText(raw, reasons),
    sizeBytes,
    sizeLabel: formatBytes(sizeBytes),
    lastActivityAt: typeof raw.lastActivityAt === 'string' ? raw.lastActivityAt : null,
    ageLabel: ageLabel(raw.lastActivityAt, nowMs),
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
  const badgeCount = items.filter((item) => item.canPropose).length;
  const note = `용량 한도로 ${items.length}개만 표시합니다 (${dropped}개 생략).`;
  return {
    ...card,
    items,
    badgeCount,
    status: 'truncated',
    message: card.message ? `${card.message} ${note}` : note,
  };
}

/**
 * Card payload for items.json. Unknown fields (paths, tokens, anything else) are dropped.
 * The card sends only item.id back. Deleting is the core's job.
 * @param {object|null} summary
 * @param {{ nowMs?: number, maxBytes?: number }} [options]
 */
function buildCard(summary, options = {}) {
  const nowMs = typeof options.nowMs === 'number' ? options.nowMs : Date.now();
  if (summary == null) return emptyCard('워크트리 요약을 기다리는 중입니다.');
  if (summary.unreadable) return emptyCard('요약을 읽지 못했습니다.');
  if (summary.version !== SUPPORTED_VERSION || !Array.isArray(summary.worktrees)) {
    return emptyCard('이 플러그인이 읽지 못하는 요약 형식입니다.');
  }

  const items = summary.worktrees.map((row) => pickItem(row, nowMs)).filter(Boolean).sort((a, b) => {
    const byAction = ACTION_ORDER[a.action] - ACTION_ORDER[b.action];
    if (byAction !== 0) return byAction;
    const byGrade = GRADE_ORDER[a.grade] - GRADE_ORDER[b.grade];
    if (byGrade !== 0) return byGrade;
    return (b.sizeBytes || 0) - (a.sizeBytes || 0);
  });
  const totals = summary.totals && typeof summary.totals === 'object' ? summary.totals : {};
  const worktreeCount = Number.isInteger(totals.worktreeCount) ? totals.worktreeCount : items.length;
  const candidateCount = Number.isInteger(totals.candidateCount)
    ? totals.candidateCount
    : items.filter((item) => item.canPropose).length;
  const reclaimableBytes = typeof totals.reclaimableBytes === 'number' && totals.reclaimableBytes >= 0
    ? totals.reclaimableBytes
    : items.filter((item) => item.action === 'remove').reduce((sum, item) => sum + (item.sizeBytes || 0), 0);
  let message = '';
  if (items.length === 0) message = '표시할 워크트리가 없습니다.';
  else if (summary.truncated) message = '워크트리가 많아 일부만 표시합니다.';
  else if (candidateCount === 0) message = '지금 바로 지워도 되는 워크트리는 없습니다.';

  const card = {
    version: SUPPORTED_VERSION,
    badgeCount: items.filter((item) => item.canPropose).length,
    updatedAt: typeof summary.generatedAt === 'string' ? summary.generatedAt : null,
    status: items.length === 0 ? 'empty' : summary.truncated ? 'truncated' : 'ok',
    message,
    totals: { worktreeCount, candidateCount, reclaimableBytes },
    items,
  };
  return limitCard(card, options.maxBytes || MAX_SNAPSHOT_BYTES);
}

module.exports = {
  SUPPORTED_VERSION,
  MAX_SNAPSHOT_BYTES,
  REASON_LABELS,
  isSensitiveEnvName,
  isInsideDataDir,
  formatBytes,
  ageLabel,
  buildCard,
};
