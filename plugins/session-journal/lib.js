'use strict';
// Pure helpers for the morning-briefing card. No I/O, no network, no tokens.
// The core writes summary.json; this module only turns that document into the card's items.json shape.

const path = require('node:path');

const SUPPORTED_VERSION = 1;
const STATE_ORDER = { waiting: 0, unfinished: 1, done: 2 };
const STATUSES = new Set(['completed', 'failed', 'running', 'waiting', 'idle']);

function isSensitiveEnvName(name) {
  return /token|secret|password|credential|authorization|api[-_]?key/i.test(String(name || ''));
}

function isInsideDataDir(dataDir, file) {
  const root = path.resolve(String(dataDir || ''));
  const full = path.resolve(String(file || ''));
  return full === root || full.startsWith(root + path.sep);
}

function formatDay(day) {
  const match = /^(\d{4})-(\d{2})-(\d{2})$/.exec(String(day || ''));
  if (!match) return '';
  return `${match[1]}년 ${Number(match[2])}월 ${Number(match[3])}일`;
}

function firstLine(text) {
  const line = String(text || '').split(/\r?\n/).map((s) => s.trim()).find(Boolean);
  return line || '';
}

function quotaLabel(quota) {
  const hour = quota.fiveHourPercent == null ? '--' : `${quota.fiveHourPercent}%`;
  const week = quota.sevenDayPercent == null ? '--' : `${quota.sevenDayPercent}%`;
  const plan = quota.planName ? ` (${quota.planName})` : '';
  return `${quota.agent}${plan} · 5시간 ${hour} · 7일 ${week}`;
}

function emptyCard(message) {
  return {
    version: SUPPORTED_VERSION,
    badgeCount: 0,
    updatedAt: null,
    day: '',
    dayLabel: '',
    status: 'waiting',
    message,
    counts: { done: 0, unfinished: 0, waiting: 0 },
    quotas: [],
    items: [],
  };
}

function pickQuota(raw) {
  if (!raw || typeof raw.agent !== 'string' || !raw.agent.trim()) return null;
  const percent = (value) => (typeof value === 'number' && Number.isFinite(value) && value >= 0 && value <= 100
    ? Math.round(value)
    : null);
  return {
    agent: raw.agent.trim(),
    fiveHourPercent: percent(raw.fiveHourPercent),
    sevenDayPercent: percent(raw.sevenDayPercent),
    fiveHourResetsAt: typeof raw.fiveHourResetsAt === 'string' ? raw.fiveHourResetsAt : null,
    sevenDayResetsAt: typeof raw.sevenDayResetsAt === 'string' ? raw.sevenDayResetsAt : null,
    planName: typeof raw.planName === 'string' ? raw.planName : '',
  };
}

function pickItem(raw) {
  if (!raw || typeof raw.id !== 'string' || !raw.id || STATE_ORDER[raw.state] === undefined) return null;
  const summary = typeof raw.summary === 'string' ? raw.summary : '';
  const placeName = typeof raw.placeName === 'string' ? raw.placeName : '';
  return {
    id: raw.id,
    state: raw.state,
    status: STATUSES.has(raw.status) ? raw.status : 'idle',
    title: firstLine(summary) || placeName || '세션',
    summary,
    placeName,
    projectName: typeof raw.projectName === 'string' ? raw.projectName : '',
    agent: typeof raw.agent === 'string' ? raw.agent : '',
    sessionId: typeof raw.sessionId === 'string' ? raw.sessionId : '',
    startedAt: typeof raw.startedAt === 'string' ? raw.startedAt : null,
    lastActivityAt: typeof raw.lastActivityAt === 'string' ? raw.lastActivityAt : null,
  };
}

/**
 * Card payload for items.json. Unknown fields on the summary (including anything
 * that looks like a credential) are dropped. The card sends only item.id back;
 * opening the worktree is the core's job.
 */
function buildCard(summary) {
  if (summary == null) return emptyCard('브리핑 요약을 기다리는 중입니다.');
  if (summary.unreadable) return emptyCard('요약을 읽지 못했습니다.');
  if (summary.version !== SUPPORTED_VERSION || !Array.isArray(summary.sessions)) {
    return emptyCard('이 플러그인이 읽지 못하는 요약 형식입니다.');
  }

  const items = summary.sessions.map(pickItem).filter(Boolean).sort((a, b) => {
    const byState = STATE_ORDER[a.state] - STATE_ORDER[b.state];
    if (byState !== 0) return byState;
    return String(b.lastActivityAt || '').localeCompare(String(a.lastActivityAt || ''));
  });
  const counts = {
    done: items.filter((item) => item.state === 'done').length,
    unfinished: items.filter((item) => item.state === 'unfinished').length,
    waiting: items.filter((item) => item.state === 'waiting').length,
  };
  const quotas = (Array.isArray(summary.quotas) ? summary.quotas : []).map(pickQuota).filter(Boolean);
  const day = typeof summary.day === 'string' ? summary.day : '';
  const empty = items.length === 0;
  let message = '';
  if (empty) message = '어제 기록된 세션이 없습니다.';
  else if (summary.truncated) message = '세션이 많아 일부만 표시합니다.';

  return {
    version: SUPPORTED_VERSION,
    badgeCount: counts.waiting + counts.unfinished,
    updatedAt: typeof summary.generatedAt === 'string' ? summary.generatedAt : null,
    day,
    dayLabel: formatDay(day),
    status: empty ? 'empty' : 'ok',
    message,
    counts,
    quotas,
    items,
  };
}

module.exports = {
  SUPPORTED_VERSION,
  isSensitiveEnvName,
  isInsideDataDir,
  formatDay,
  quotaLabel,
  buildCard,
};
