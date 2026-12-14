'use strict';
// Pure helpers for the attention-queue card. No I/O, no network, no tokens.
// The core writes summary.json. This module only turns that document into items.json.

const path = require('node:path');

const SUPPORTED_VERSION = 1;
const KINDS = new Set(['permission', 'input', 'unseen']);
const KIND_LABELS = {
  permission: '권한 대기',
  input: '입력 대기',
  unseen: '완료·미확인',
};

/**
 * UTF-8 budget for the compact items.json this module serializes.
 * Pylon will not render a file over 5 MiB (PluginItemsLimits.MaxFileBytes).
 * Four mebibytes stays under that cap.
 */
const MAX_SNAPSHOT_BYTES = 4 * 1024 * 1024;

function isSensitiveEnvName(name) {
  return /token|secret|password|credential|authorization|api[-_]?key/i.test(String(name || ''));
}

function isInsideDataDir(dataDir, file) {
  const root = path.resolve(String(dataDir || ''));
  const full = path.resolve(String(file || ''));
  return full === root || full.startsWith(root + path.sep);
}

function isItemId(id) {
  return typeof id === 'string'
    && id.length > 0
    && id.length <= 180
    && !id.includes('/')
    && !id.includes('\\')
    && !id.includes('..');
}

function elapsedLabel(iso, nowMs) {
  const then = Date.parse(String(iso || ''));
  if (!Number.isFinite(then)) return '시각 없음';
  const minutes = Math.floor((nowMs - then) / 60000);
  if (minutes < 1) return '방금';
  if (minutes < 60) return `${minutes}분`;
  const hours = Math.floor(minutes / 60);
  const rest = minutes % 60;
  if (hours < 24) return rest === 0 ? `${hours}시간` : `${hours}시간 ${rest}분`;
  const days = Math.floor(hours / 24);
  return `${days}일`;
}

function sinceMs(iso) {
  const then = Date.parse(String(iso || ''));
  return Number.isFinite(then) ? then : Number.POSITIVE_INFINITY;
}

function emptyCard(message) {
  return {
    version: SUPPORTED_VERSION,
    badgeCount: 0,
    updatedAt: null,
    status: 'waiting',
    message,
    counts: { waiting: 0, unseen: 0 },
    longest: null,
    items: [],
  };
}

function pickItem(raw, nowMs) {
  if (!raw || !isItemId(raw.id) || !KINDS.has(raw.kind)) return null;
  const projectName = typeof raw.projectName === 'string' ? raw.projectName : '';
  const placeName = typeof raw.placeName === 'string' ? raw.placeName : '';
  const summary = typeof raw.summary === 'string' ? raw.summary : '';
  const since = typeof raw.since === 'string' ? raw.since : null;
  const title = projectName && placeName && projectName !== placeName
    ? `${projectName} / ${placeName}`
    : (placeName || projectName || '작업');
  return {
    id: raw.id,
    kind: raw.kind,
    kindLabel: KIND_LABELS[raw.kind],
    projectName,
    placeName,
    agent: typeof raw.agent === 'string' ? raw.agent : '',
    summary,
    title,
    since,
    elapsedLabel: elapsedLabel(since, nowMs),
  };
}

function limitCard(card, maxBytes) {
  const budget = maxBytes > 0 ? maxBytes : MAX_SNAPSHOT_BYTES;
  let items = card.items;
  let dropped = 0;
  let next = card;
  while (true) {
    const note = dropped > 0 ? `용량 한도로 ${items.length}개만 표시합니다 (${dropped}개 생략).` : '';
    next = recount({ ...card, items }, note);
    if (dropped > 0) next = { ...next, status: 'truncated' };
    if (items.length === 0 || Buffer.byteLength(JSON.stringify(next)) <= budget) return next;
    items = items.slice(0, -1);
    dropped += 1;
  }
}

function recount(card, extraMessage) {
  const waiting = card.items.filter((item) => item.kind === 'permission' || item.kind === 'input').length;
  const unseen = card.items.filter((item) => item.kind === 'unseen').length;
  const longestItem = card.items.find((item) => item.kind === 'permission' || item.kind === 'input') || null;
  const longest = longestItem
    ? { id: longestItem.id, title: longestItem.title, elapsedLabel: longestItem.elapsedLabel, kindLabel: longestItem.kindLabel }
    : null;
  let message = card.message || '';
  if (extraMessage) message = message ? `${message} ${extraMessage}` : extraMessage;
  return {
    ...card,
    badgeCount: waiting,
    counts: { waiting, unseen },
    longest,
    message,
  };
}

/**
 * Card payload for items.json. Unknown fields (paths, tokens, worktree ids) are dropped.
 * The card sends only item.id back. Opening the terminal is the core's job.
 * Rows are longest-waiting first. The badge counts agents that are waiting, not unseen runs.
 * @param {object|null} summary
 * @param {{ nowMs?: number, maxBytes?: number }} [options]
 */
function buildCard(summary, options = {}) {
  const nowMs = typeof options.nowMs === 'number' ? options.nowMs : Date.now();
  if (summary == null) return emptyCard('대기 요약을 기다리는 중입니다.');
  if (summary.unreadable) return emptyCard('요약을 읽지 못했습니다.');
  if (summary.version !== SUPPORTED_VERSION || !Array.isArray(summary.items)) {
    return emptyCard('이 플러그인이 읽지 못하는 요약 형식입니다.');
  }

  const items = summary.items.map((row) => pickItem(row, nowMs)).filter(Boolean).sort((a, b) => {
    const bySince = sinceMs(a.since) - sinceMs(b.since);
    if (bySince !== 0) return bySince;
    return a.id < b.id ? -1 : a.id > b.id ? 1 : 0;
  });
  let message = '';
  if (items.length === 0) message = '지금 기다리는 항목이 없습니다.';
  else if (summary.truncated) message = '항목이 많아 일부만 표시합니다.';

  const card = recount({
    version: SUPPORTED_VERSION,
    badgeCount: 0,
    updatedAt: typeof summary.generatedAt === 'string' ? summary.generatedAt : null,
    status: items.length === 0 ? 'empty' : summary.truncated ? 'truncated' : 'ok',
    message,
    counts: { waiting: 0, unseen: 0 },
    longest: null,
    items,
  });
  return limitCard(card, options.maxBytes || MAX_SNAPSHOT_BYTES);
}

module.exports = {
  SUPPORTED_VERSION,
  MAX_SNAPSHOT_BYTES,
  KIND_LABELS,
  isSensitiveEnvName,
  isInsideDataDir,
  elapsedLabel,
  buildCard,
};
