'use strict';
// Pure helpers for the usage-ledger card. No I/O, no network, no credentials.
// The core writes summary.json. This module only turns that document into items.json.

const path = require('node:path');

const SUPPORTED_VERSION = 1;
const AGENTS = new Set(['claude', 'codex', 'agy', 'grok']);
const WEEKDAYS = ['일', '월', '화', '수', '목', '금', '토'];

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

function isUsageId(id) {
  return typeof id === 'string' && /^ul_[0-9a-f]{20}$/.test(id);
}

function countOrNull(value) {
  if (typeof value !== 'number' || !Number.isFinite(value) || value < 0) return null;
  return Math.round(value);
}

function formatCount(value) {
  const count = countOrNull(value);
  if (count == null) return '알 수 없음';
  return String(count).replace(/\B(?=(\d{3})+(?!\d))/g, ',');
}

function weekday(date) {
  const match = /^(\d{4})-(\d{2})-(\d{2})$/.exec(String(date || ''));
  if (!match) return '';
  const utc = Date.UTC(Number(match[1]), Number(match[2]) - 1, Number(match[3]));
  return WEEKDAYS[new Date(utc).getUTCDay()] || '';
}

function emptyCard(message, status) {
  return {
    version: SUPPORTED_VERSION,
    badgeCount: 0,
    updatedAt: null,
    status: status || 'waiting',
    message,
    costLabel: '추정 비용 없음',
    weekStart: null,
    totals: emptyTotals(),
    pace: { available: false, countsPerHour: null, label: '속도를 계산할 수 없습니다' },
    days: [],
    quotas: [],
    quotaMessage: '한도 정보를 아직 받지 못했습니다.',
    items: [],
  };
}

function emptyTotals() {
  return {
    inputCount: 0,
    outputCount: 0,
    cacheReadCount: null,
    cacheCreateCount: null,
    totalCount: 0,
    sessionCount: 0,
    untimedCount: 0,
    inputLabel: '0',
    outputLabel: '0',
    cacheLabel: '알 수 없음',
    totalLabel: '0',
  };
}

function pickTotals(raw) {
  const totals = raw && typeof raw === 'object' ? raw : {};
  const inputCount = countOrNull(totals.inputCount) ?? 0;
  const outputCount = countOrNull(totals.outputCount) ?? 0;
  const cacheReadCount = countOrNull(totals.cacheReadCount);
  const totalCount = countOrNull(totals.totalCount) ?? (inputCount + outputCount);
  const untimedCount = countOrNull(totals.untimedCount) ?? 0;
  return {
    inputCount,
    outputCount,
    cacheReadCount,
    cacheCreateCount: countOrNull(totals.cacheCreateCount),
    totalCount,
    sessionCount: Number.isInteger(totals.sessionCount) ? totals.sessionCount : 0,
    untimedCount,
    inputLabel: formatCount(inputCount),
    outputLabel: formatCount(outputCount),
    cacheLabel: cacheReadCount == null ? '알 수 없음' : formatCount(cacheReadCount),
    totalLabel: formatCount(totalCount),
  };
}

function pickPace(raw) {
  const pace = raw && typeof raw === 'object' ? raw : {};
  const countsPerHour = countOrNull(pace.countsPerHour);
  const available = pace.available === true && countsPerHour != null;
  return {
    available,
    countsPerHour: available ? countsPerHour : null,
    label: !available
      ? '속도를 계산할 수 없습니다'
      : countsPerHour === 0 ? '시간당 1 미만' : `시간당 ${formatCount(countsPerHour)}`,
  };
}

function pickDays(raw) {
  if (!Array.isArray(raw)) return [];
  const rows = raw.map((day) => {
    const totalCount = countOrNull(day && day.totalCount) ?? 0;
    const date = day && typeof day.date === 'string' ? day.date : '';
    return { date, label: weekday(date), totalCount };
  }).filter((day) => day.date);
  const max = rows.reduce((peak, day) => Math.max(peak, day.totalCount), 0);
  return rows.map((day) => ({
    ...day,
    totalLabel: formatCount(day.totalCount),
    height: max > 0 ? Math.max(4, Math.round((day.totalCount / max) * 100)) : 0,
  }));
}

/**
 * The core projects a depletion time only from a reset time that is still ahead of the summary.
 * Without one, "exhausts: false" means the pace is unknown, not that the limit is safe.
 */
function resetAhead(resetsAt, generatedAt) {
  const reset = typeof resetsAt === 'string' ? Date.parse(resetsAt) : NaN;
  const made = typeof generatedAt === 'string' ? Date.parse(generatedAt) : NaN;
  return Number.isFinite(reset) && Number.isFinite(made) && reset > made;
}

function depletionLabel(percent, exhausts, at, windowLabel, paceKnown) {
  if (percent == null) return `${windowLabel} 한도를 아직 모릅니다`;
  const shown = `${windowLabel} ${Math.round(percent)}%`;
  if (exhausts && typeof at === 'string' && at) return `${shown} · 리셋 전에 한도에 닿을 수 있음`;
  if (!exhausts && paceKnown && percent > 0 && percent < 100) return `${shown} · 리셋 전에 한도에 닿지 않을 속도로 보임`;
  if (percent >= 100) return `${shown} · 한도에 닿아 있음`;
  return `${shown} · 소진 시점을 계산할 수 없습니다`;
}

function pickQuotas(raw, generatedAt) {
  if (!Array.isArray(raw)) return [];
  const rows = [];
  for (const quota of raw) {
    if (!quota || !AGENTS.has(quota.agent)) continue;
    const five = countOrNull(quota.fiveHourPercent);
    const seven = countOrNull(quota.sevenDayPercent);
    rows.push({
      agent: quota.agent,
      fiveHourLabel: depletionLabel(five, quota.fiveHourExhausts === true, quota.fiveHourDepletesAt, '5시간',
        resetAhead(quota.fiveHourResetsAt, generatedAt)),
      sevenDayLabel: depletionLabel(seven, quota.sevenDayExhausts === true, quota.sevenDayDepletesAt, '7일',
        resetAhead(quota.sevenDayResetsAt, generatedAt)),
    });
  }
  return rows;
}

function pickItem(raw) {
  if (!raw || !isUsageId(raw.id) || !AGENTS.has(raw.agent)) return null;
  const inputCount = countOrNull(raw.inputCount);
  const outputCount = countOrNull(raw.outputCount);
  const totalCount = countOrNull(raw.totalCount);
  if (inputCount == null || outputCount == null || totalCount == null) return null;
  const cacheReadCount = countOrNull(raw.cacheReadCount);
  const place = typeof raw.place === 'string' && raw.place && !raw.place.includes('/') && !raw.place.includes('\\')
    ? raw.place
    : '알 수 없는 작업';
  return {
    id: raw.id,
    agent: raw.agent,
    place,
    totalCount,
    totalLabel: formatCount(totalCount),
    detail: `입력 ${formatCount(inputCount)} · 출력 ${formatCount(outputCount)}`,
    cacheLabel: cacheReadCount == null ? '캐시 알 수 없음' : `캐시 읽기 ${formatCount(cacheReadCount)}`,
    spike: raw.spike === true,
    cacheHeavy: raw.cacheHeavy === true,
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
  return {
    ...card,
    items,
    badgeCount: items.filter((item) => item.spike || item.cacheHeavy).length,
    status: 'truncated',
    message: card.message ? `${card.message} ${note}` : note,
  };
}

/**
 * Card payload for items.json. Unknown fields (paths, credentials, prices) are dropped.
 * The card sends only item.id back.
 * @param {object|null} summary
 * @param {{ maxBytes?: number }} [options]
 */
function buildCard(summary, options = {}) {
  if (summary == null) return emptyCard('사용량 요약을 기다리는 중입니다.');
  if (summary.unreadable) return emptyCard('요약을 읽지 못했습니다.');
  if (summary.version !== SUPPORTED_VERSION || !Array.isArray(summary.sessions) || !Array.isArray(summary.days)) {
    return emptyCard('이 플러그인이 읽지 못하는 요약 형식입니다.');
  }

  const totals = pickTotals(summary.totals);
  const items = summary.sessions.map(pickItem).filter(Boolean).sort((a, b) => b.totalCount - a.totalCount);
  const quotas = pickQuotas(summary.quotas, summary.generatedAt);
  let message = '';
  let status = 'ok';
  if (summary.usageAvailable === false) {
    status = 'unavailable';
    message = '로컬 세션 기록에서 이번 주 사용량을 읽지 못했습니다.';
  } else if (items.length === 0 && totals.totalCount === 0) {
    status = 'empty';
    message = '이번 주 집계된 사용량이 없습니다.';
  } else if (summary.truncated) {
    status = 'truncated';
    message = '세션이 많아 일부만 표시합니다.';
  }
  if (totals.untimedCount > 0) {
    const note = `날짜를 나누지 못한 사용량 ${formatCount(totals.untimedCount)}이 합계에만 포함됩니다.`;
    message = message ? `${message} ${note}` : note;
  }
  const alerts = items.filter((item) => item.spike || item.cacheHeavy).length;
  if (summary.spike && summary.spike.available === false && totals.sessionCount > 0 && totals.sessionCount < 4) {
    const note = '비교할 세션이 부족해 급증은 표시하지 않습니다.';
    message = message ? `${message} ${note}` : note;
  }

  const card = {
    version: SUPPORTED_VERSION,
    badgeCount: alerts,
    updatedAt: typeof summary.generatedAt === 'string' ? summary.generatedAt : null,
    status,
    message,
    costLabel: '추정 비용 없음',
    weekStart: typeof summary.weekStart === 'string' ? summary.weekStart : null,
    totals,
    pace: pickPace(summary.pace),
    days: pickDays(summary.days),
    quotas,
    quotaMessage: quotas.length === 0 ? '한도 정보를 아직 받지 못했습니다.' : '',
    items,
  };
  return limitCard(card, options.maxBytes || MAX_SNAPSHOT_BYTES);
}

module.exports = {
  SUPPORTED_VERSION,
  MAX_SNAPSHOT_BYTES,
  isSensitiveEnvName,
  isInsideDataDir,
  isUsageId,
  formatCount,
  buildCard,
};
