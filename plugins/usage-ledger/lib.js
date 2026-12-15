'use strict';
// Pure helpers for the usage-ledger card. No I/O, no network, no credentials.
// The core writes summary.json. This module only turns that document into items.json.

const path = require('node:path');

// The summary format this plugin reads. The app and the plugin are updated separately, so an
// older or a newer summary can be in the folder for a while. Neither is drawn: it gets a message.
const SUPPORTED_VERSION = 2;
const AGENTS = new Set(['claude', 'codex', 'agy', 'grok']);
const UNKNOWN_PLACE = '알 수 없는 작업';
// The core lists at most this many places, and this many sessions inside one. Held again here
// so a summary that ignores the caps still cannot grow the card.
const MAX_PLACES = 20;
const MAX_SESSIONS_PER_PLACE = 10;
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

/** Whole percent, rounded down: a share just under a mark's bar must not read as having reached it. */
function percent(part, whole) {
  if (typeof part !== 'number' || typeof whole !== 'number' || !(whole > 0) || !(part >= 0)) return null;
  return Math.floor((part / whole) * 100);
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
    placeCount: 0,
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
    placeCount: Number.isInteger(totals.placeCount) ? totals.placeCount : 0,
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

function cacheLabel(cacheReadCount) {
  return cacheReadCount == null ? '캐시 알 수 없음' : `캐시 읽기 ${formatCount(cacheReadCount)}`;
}

/** A session inside a place. It has no id and no name: only its agent, its counts and when it last ran. */
function pickSession(raw) {
  if (!raw || !AGENTS.has(raw.agent)) return null;
  const inputCount = countOrNull(raw.inputCount);
  const outputCount = countOrNull(raw.outputCount);
  const totalCount = countOrNull(raw.totalCount);
  if (inputCount == null || outputCount == null || totalCount == null) return null;
  const subagentCount = countOrNull(raw.subagentCount) ?? 0;
  const lastAt = typeof raw.lastAt === 'string' && Number.isFinite(Date.parse(raw.lastAt)) ? raw.lastAt : null;
  return {
    agent: raw.agent,
    totalCount,
    totalLabel: formatCount(totalCount),
    detail: `입력 ${formatCount(inputCount)} · 출력 ${formatCount(outputCount)}`,
    cacheLabel: cacheLabel(countOrNull(raw.cacheReadCount)),
    subagentLabel: subagentCount > 0 ? `하위 에이전트 ${formatCount(subagentCount)}개 포함` : '',
    lastAt,
  };
}

/** The seven day bars of one place, scaled to that place's own busiest day. */
function pickPlaceDays(dayCounts, weekDays) {
  if (!Array.isArray(dayCounts) || dayCounts.length !== weekDays.length) return [];
  const counts = dayCounts.map((value) => countOrNull(value) ?? 0);
  const max = counts.reduce((peak, value) => Math.max(peak, value), 0);
  return counts.map((totalCount, index) => ({
    label: weekDays[index].label,
    totalCount,
    totalLabel: formatCount(totalCount),
    height: max > 0 && totalCount > 0 ? Math.max(4, Math.round((totalCount / max) * 100)) : 0,
  }));
}

/**
 * One row of the card: a work place. The core decides the two marks and validates them before it
 * writes the summary. This only says in words what each mark was measured against.
 */
function pickItem(raw, basis) {
  if (!raw || (raw.id !== null && !isUsageId(raw.id))) return null;
  const inputCount = countOrNull(raw.inputCount);
  const outputCount = countOrNull(raw.outputCount);
  const totalCount = countOrNull(raw.totalCount);
  if (inputCount == null || outputCount == null || totalCount == null) return null;
  // No id means the row for usage that matched no registered place. It has nothing to open.
  const registered = raw.id !== null;
  const place = registered && typeof raw.place === 'string' && raw.place && !raw.place.includes('/') && !raw.place.includes('\\')
    ? raw.place
    : UNKNOWN_PLACE;
  const cacheReadCount = countOrNull(raw.cacheReadCount);
  const cacheCreateCount = countOrNull(raw.cacheCreateCount);
  const sessions = (Array.isArray(raw.sessions) ? raw.sessions : [])
    .map(pickSession)
    .filter(Boolean)
    .sort((a, b) => b.totalCount - a.totalCount)
    .slice(0, MAX_SESSIONS_PER_PLACE);
  const sessionCount = Math.max(Number.isInteger(raw.sessionCount) ? raw.sessionCount : 0, sessions.length);
  const agents = Array.isArray(raw.agents) ? raw.agents.filter((agent) => AGENTS.has(agent)) : [];
  const spike = registered && raw.spike === true;
  const cacheHeavy = registered && raw.cacheHeavy === true;
  const notes = [];
  if (spike) {
    const share = percent(totalCount, basis.weekTotal);
    const multiple = basis.median > 0 ? Math.floor(totalCount / basis.median) : null;
    notes.push([
      share == null ? '이번 주 사용량의 큰 몫을 썼습니다' : `이번 주 사용량의 ${share}%를 썼습니다`,
      multiple == null ? '' : `등록된 작업 중앙값의 ${formatCount(multiple)}배`,
    ].filter(Boolean).join(' · '));
  }
  if (cacheHeavy) {
    const sent = inputCount + (cacheCreateCount ?? 0) + (cacheReadCount ?? 0);
    const reread = percent(cacheReadCount, sent);
    const share = percent(cacheReadCount, basis.weekCacheRead);
    notes.push([
      reread == null ? '보낸 입력의 대부분이 캐시 다시 읽기입니다' : `보낸 입력의 ${reread}%가 캐시 다시 읽기입니다`,
      share == null ? '' : `이번 주 캐시 읽기의 ${share}%`,
    ].filter(Boolean).join(' · '));
  }
  return {
    id: raw.id,
    place,
    agentLabel: agents.join(' · '),
    totalCount,
    totalLabel: formatCount(totalCount),
    detail: `입력 ${formatCount(inputCount)} · 출력 ${formatCount(outputCount)}`,
    cacheLabel: cacheLabel(cacheReadCount),
    sessionCount,
    sessionLabel: `세션 ${formatCount(sessionCount)}개`,
    spike,
    cacheHeavy,
    notes,
    days: pickPlaceDays(raw.dayCounts, basis.days),
    sessions,
    moreSessions: sessionCount - sessions.length,
  };
}

function isMarked(item) {
  return item.spike || item.cacheHeavy;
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
    badgeCount: items.filter(isMarked).length,
    status: 'truncated',
    message: card.message ? `${card.message} ${note}` : note,
  };
}

/**
 * The app wrote a format this plugin does not draw. Which side is behind decides what to tell the user.
 */
function versionMessage(version) {
  if (!Number.isInteger(version)) return '이 플러그인이 읽지 못하는 요약 형식입니다.';
  return version < SUPPORTED_VERSION
    ? '요약이 이전 형식입니다. Pylon이 새 요약을 만들면 표시됩니다. 이 문구가 계속 보이면 Pylon을 업데이트해 주세요.'
    : '요약이 이 플러그인보다 새 형식입니다. 플러그인을 업데이트하면 표시됩니다.';
}

/**
 * Card payload for items.json. Unknown fields (paths, credentials, prices) are dropped.
 * A row is a place, and the card sends only item.id back. Sessions inside a row have no id.
 * @param {object|null} summary
 * @param {{ maxBytes?: number }} [options]
 */
function buildCard(summary, options = {}) {
  if (summary == null) return emptyCard('사용량 요약을 기다리는 중입니다.');
  if (summary.unreadable) return emptyCard('요약을 읽지 못했습니다.');
  if (summary.version !== SUPPORTED_VERSION) return emptyCard(versionMessage(summary.version), 'unsupported');
  if (!Array.isArray(summary.places) || !Array.isArray(summary.days)) {
    return emptyCard('이 플러그인이 읽지 못하는 요약 형식입니다.', 'unsupported');
  }

  const totals = pickTotals(summary.totals);
  const days = pickDays(summary.days);
  const spikeBasis = summary.spike && typeof summary.spike === 'object' ? summary.spike : {};
  const basis = {
    days,
    weekTotal: totals.totalCount,
    median: countOrNull(spikeBasis.medianCount),
    weekCacheRead: countOrNull(summary.cache && summary.cache.readCount),
  };
  const items = summary.places
    .map((place) => pickItem(place, basis))
    .filter(Boolean)
    .sort((a, b) => b.totalCount - a.totalCount)
    .slice(0, MAX_PLACES);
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
    message = totals.placeCount > items.length
      ? `작업이 많아 사용량이 큰 ${items.length}곳만 표시합니다. 합계는 전체입니다.`
      : '세션 기록이 많거나 커서 일부만 읽었습니다. 합계가 실제보다 적을 수 있습니다.';
  }
  if (totals.untimedCount > 0) {
    const note = `날짜를 나누지 못한 사용량 ${formatCount(totals.untimedCount)}이 합계에만 포함됩니다.`;
    message = message ? `${message} ${note}` : note;
  }
  const compared = countOrNull(spikeBasis.comparedCount) ?? 0;
  if (spikeBasis.available === false && compared > 0) {
    const note = `등록된 작업이 ${compared}곳뿐이라 급증은 비교하지 않습니다.`;
    message = message ? `${message} ${note}` : note;
  }

  const card = {
    version: SUPPORTED_VERSION,
    badgeCount: items.filter(isMarked).length,
    updatedAt: typeof summary.generatedAt === 'string' ? summary.generatedAt : null,
    status,
    message,
    costLabel: '추정 비용 없음',
    weekStart: typeof summary.weekStart === 'string' ? summary.weekStart : null,
    totals,
    pace: pickPace(summary.pace),
    days,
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
