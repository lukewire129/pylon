'use strict';
// Pure helpers for the instruction-health card. No I/O, no network, no tokens.
// The core writes summary.json. This module only turns that document into items.json.

const path = require('node:path');

const SUPPORTED_VERSION = 1;
const SEVERITIES = new Set(['high', 'warning']);
const SEVERITY_ORDER = { high: 0, warning: 1 };
const NAMES = new Set(['AGENTS.md', 'CLAUDE.md']);

/**
 * UTF-8 budget for the compact items.json this module serializes.
 * Pylon will not render a file over 5 MiB (PluginItemsLimits.MaxFileBytes).
 * Four mebibytes stays under that cap.
 */
const MAX_SNAPSHOT_BYTES = 4 * 1024 * 1024;

const SEVERITY_LABELS = { high: '높음', warning: '경고' };
const RULE_LABELS = {
  'missing-path': '없는 경로',
  'outside-path': '폴더 밖 경로',
  symlink: '심볼릭 링크',
  'unknown-script': '없는 스크립트',
  'no-solution': '솔루션 없음',
  bloated: '파일이 큼',
  'heavy-line': '한 줄이 큼',
  duplicate: '중복 지시',
  stale: '오래됨',
  unreadable: '읽지 못함',
};

function isSensitiveEnvName(name) {
  return /token|secret|password|credential|authorization|api[-_]?key/i.test(String(name || ''));
}

function isInsideDataDir(dataDir, file) {
  const root = path.resolve(String(dataDir || ''));
  const full = path.resolve(String(file || ''));
  return full === root || full.startsWith(root + path.sep);
}

function formatTokens(value) {
  if (typeof value !== 'number' || !Number.isFinite(value) || value < 0) return '0';
  return Math.round(value).toString().replace(/\B(?=(\d{3})+(?!\d))/g, ',');
}

function emptyCard(message) {
  return {
    version: SUPPORTED_VERSION,
    badgeCount: 0,
    updatedAt: null,
    status: 'waiting',
    message,
    totals: { fileCount: 0, findingCount: 0, estimate: 0 },
    files: [],
    items: [],
  };
}

function isId(value, prefix) {
  return typeof value === 'string' && new RegExp('^' + prefix + '_[0-9a-f]{20}$').test(value);
}

function cleanText(value, max) {
  const text = String(value || '').replace(/[\u0000-\u001f]/g, '').trim();
  return text.length <= max ? text : text.slice(0, max);
}

function pickFile(raw) {
  if (!raw || !isId(raw.id, 'doc') || !NAMES.has(raw.name)) return null;
  const relativePath = cleanText(raw.relativePath, 180);
  if (!relativePath || relativePath.includes('..') || relativePath.includes('\\') || relativePath.startsWith('/')) return null;
  const tokens = typeof raw.estimate === 'number' && raw.estimate >= 0 ? Math.round(raw.estimate) : 0;
  const share = Number.isInteger(raw.heaviestLineShare) && raw.heaviestLineShare >= 0 && raw.heaviestLineShare <= 100
    ? raw.heaviestLineShare
    : 0;
  return {
    id: raw.id,
    projectName: cleanText(raw.projectName, 120),
    name: raw.name,
    relativePath,
    estimate: tokens,
    tokenLabel: formatTokens(tokens),
    lineCount: Number.isInteger(raw.lineCount) && raw.lineCount >= 0 ? raw.lineCount : 0,
    heaviestLineShare: share,
  };
}

function pickItem(raw) {
  if (!raw || !isId(raw.id, 'ins') || !SEVERITIES.has(raw.severity) || !Object.prototype.hasOwnProperty.call(RULE_LABELS, raw.rule)) {
    return null;
  }
  if (!NAMES.has(raw.name)) return null;
  const relativePath = cleanText(raw.relativePath, 180);
  if (!relativePath || relativePath.includes('..') || relativePath.includes('\\') || relativePath.startsWith('/')) return null;
  const line = Number.isInteger(raw.line) && raw.line > 0 ? raw.line : 0;
  if (!line) return null;
  const share = Number.isInteger(raw.sharePercent) && raw.sharePercent >= 1 && raw.sharePercent <= 100 ? raw.sharePercent : null;
  return {
    id: raw.id,
    severity: raw.severity,
    severityLabel: SEVERITY_LABELS[raw.severity],
    rule: raw.rule,
    ruleLabel: RULE_LABELS[raw.rule],
    projectName: cleanText(raw.projectName, 120),
    name: raw.name,
    relativePath,
    line,
    place: relativePath + ':' + line,
    sharePercent: share,
    evidence: cleanText(raw.evidence, 180),
    canFix: raw.canFix === true,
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
  const note = `용량 한도로 발견 ${items.length}개만 표시합니다 (${dropped}개 생략).`;
  return {
    ...card,
    items,
    badgeCount: items.length,
    status: 'truncated',
    message: card.message ? `${card.message} ${note}` : note,
  };
}

/**
 * Card payload for items.json. Unknown fields (absolute paths, file bodies, tokens) are dropped.
 * The card sends only item.id back. Starting an agent is the core's job.
 * @param {object|null} summary
 * @param {{ maxBytes?: number }} [options]
 */
function buildCard(summary, options = {}) {
  if (summary == null) return emptyCard('지침 파일 요약을 기다리는 중입니다.');
  if (summary.unreadable) return emptyCard('요약을 읽지 못했습니다.');
  if (summary.version !== SUPPORTED_VERSION || !Array.isArray(summary.findings) || !Array.isArray(summary.files)) {
    return emptyCard('이 플러그인이 읽지 못하는 요약 형식입니다.');
  }

  const files = summary.files.map(pickFile).filter(Boolean);
  const items = summary.findings.map(pickItem).filter(Boolean).sort((a, b) => {
    const bySeverity = SEVERITY_ORDER[a.severity] - SEVERITY_ORDER[b.severity];
    if (bySeverity !== 0) return bySeverity;
    if (a.relativePath !== b.relativePath) return a.relativePath < b.relativePath ? -1 : 1;
    return a.line - b.line;
  });
  const totals = summary.totals && typeof summary.totals === 'object' ? summary.totals : {};
  const fileCount = Number.isInteger(totals.fileCount) ? totals.fileCount : files.length;
  const findingCount = Number.isInteger(totals.findingCount) ? totals.findingCount : items.length;
  const estimate = typeof totals.estimate === 'number' && totals.estimate >= 0
    ? Math.round(totals.estimate)
    : files.reduce((sum, file) => sum + file.estimate, 0);
  let message = '';
  if (files.length === 0) message = 'AGENTS.md / CLAUDE.md 가 없습니다.';
  else if (items.length === 0) message = '고칠 후보가 없습니다. 아래는 파일별 추정 토큰입니다.';
  else if (summary.truncated) message = '발견이 많아 일부만 표시합니다.';

  const card = {
    version: SUPPORTED_VERSION,
    badgeCount: items.length,
    updatedAt: typeof summary.generatedAt === 'string' ? summary.generatedAt : null,
    status: files.length === 0 ? 'empty' : summary.truncated ? 'truncated' : 'ok',
    message,
    totals: { fileCount, findingCount, estimate, tokenLabel: formatTokens(estimate) },
    files,
    items,
  };
  return limitCard(card, options.maxBytes || MAX_SNAPSHOT_BYTES);
}

module.exports = {
  SUPPORTED_VERSION,
  MAX_SNAPSHOT_BYTES,
  RULE_LABELS,
  isSensitiveEnvName,
  isInsideDataDir,
  formatTokens,
  buildCard,
};
