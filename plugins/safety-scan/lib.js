'use strict';
// Pure helpers for the safety-scan card. No I/O, no network, no tokens.
// The core writes summary.json. This module only turns that document into items.json.
// Reasons here match SafetyScanRules.ReasonFor. The card does not offer a fix.

const path = require('node:path');

const SUPPORTED_VERSION = 1;
const SEVERITIES = new Set(['high', 'medium', 'low']);
const SCOPES = new Set(['project', 'skill', 'mcp', 'hook']);
const SEVERITY_ORDER = { high: 0, medium: 1, low: 2 };

/**
 * UTF-8 budget for the compact items.json this module serializes.
 * Pylon will not render a file over 5 MiB (PluginItemsLimits.MaxFileBytes).
 * Four mebibytes stays under that cap.
 */
const MAX_SNAPSHOT_BYTES = 4 * 1024 * 1024;

const RULES = {
  'ignore-instructions': '지시 무시',
  'exfil-url': '외부 전송',
  'curl-pipe-shell': '원격 스크립트',
  'unpinned-npx': '버전 없는 npx',
  'credential-file': '자격 증명 파일',
  'credential-env': '환경 변수',
  'env-dump': '환경 변수 나열',
  'embedded-secret': '비밀값',
  'broad-filesystem': '넓은 파일 접근',
  'symlink-escape': '범위 밖 링크',
  'file-too-large': '큰 파일',
  'unreadable-file': '읽을 수 없는 파일',
};

const REASONS = {
  'ignore-instructions': '이전 지시를 무시하라는 문구가 있습니다.',
  'exfil-url': '데이터를 외부 주소로 보내라는 지시가 있습니다.',
  'curl-pipe-shell': '내려받은 스크립트를 셸로 바로 실행하는 명령이 있습니다.',
  'unpinned-npx': '버전이 고정되지 않은 npx -y 실행이 있습니다.',
  'credential-file': '자격 증명 파일을 읽으라는 경로가 있습니다.',
  'credential-env': '환경 변수 이름을 읽습니다.',
  'env-dump': '환경 변수를 통째로 나열하는 명령이 있습니다.',
  'embedded-secret': '비밀값으로 보이는 문자열이 있어 값은 빼 두었습니다.',
  'broad-filesystem': 'MCP 설정이 홈이나 드라이브 전체에 파일을 열 수 있습니다.',
  'symlink-escape': '스캔 범위 밖을 가리키는 링크라서 열지 않았습니다.',
  'file-too-large': '파일이 커서 내용을 읽지 않았습니다.',
  'unreadable-file': '글자가 아닌 내용이 섞여 있어 내용을 점검하지 못했습니다.',
};

const SEVERITY_LABELS = { high: '높음', medium: '중간', low: '낮음' };
const SCOPE_LABELS = { project: '프로젝트', skill: '스킬', mcp: 'MCP', hook: '훅' };

const DISCLAIMER = '수상한 패턴을 찾은 것이며 안전하다는 뜻이 아닙니다.';

// For a card with no rows. The sentence above says patterns were found, which is not true here.
const NOTHING_FOUND = '이 규칙들로는 수상한 패턴을 찾지 못했습니다. 파일이 안전하다는 뜻은 아닙니다.';

const SECRET_VALUE = [
  /\bAKIA[0-9A-Z]{16}\b/,
  /\b(?:ghp|gho|ghu|ghs|ghr)_[A-Za-z0-9]{20,}\b/,
  /\bgithub_pat_[A-Za-z0-9_]{20,}\b/,
  /\bsk-[A-Za-z0-9]{20,}\b/,
  /\bxox[baprs]-[A-Za-z0-9-]{10,}\b/,
  /\beyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\b/,
];

function isSensitiveEnvName(name) {
  return /token|secret|password|credential|authorization|api[-_]?key/i.test(String(name || ''));
}

function isInsideDataDir(dataDir, file) {
  const root = path.resolve(String(dataDir || ''));
  const full = path.resolve(String(file || ''));
  return full === root || full.startsWith(root + path.sep);
}

function scrub(value) {
  let text = String(value || '');
  for (const pattern of SECRET_VALUE) {
    // The shared patterns have no g flag, because test() on a g pattern remembers where it stopped.
    // Without g, replace() would stop after the first value.
    text = text.replace(new RegExp(pattern.source, 'g'), '[redacted]');
  }
  return text;
}

function looksLikePath(value) {
  const text = String(value || '');
  return text.includes('..') || text.includes('\\') || text.startsWith('/') || /^[A-Za-z]:/.test(text) || text.includes('://');
}

function emptyCard(message) {
  return {
    version: SUPPORTED_VERSION,
    badgeCount: 0,
    updatedAt: null,
    status: 'waiting',
    message,
    disclaimer: DISCLAIMER,
    projectIncluded: false,
    projectName: '',
    totals: { fileCount: 0, findingCount: 0, highCount: 0, mediumCount: 0, lowCount: 0 },
    items: [],
  };
}

function pickItem(raw) {
  if (!raw || typeof raw.id !== 'string' || !/^ss_[0-9a-f]{20}$/.test(raw.id)) return null;
  if (!SEVERITIES.has(raw.severity) || !Object.prototype.hasOwnProperty.call(RULES, raw.rule)) return null;
  if (!SCOPES.has(raw.scope)) return null;
  if (typeof raw.location !== 'string' || looksLikePath(raw.location) || !/^.+:\d+$/.test(raw.location)) return null;
  const scopeName = typeof raw.scopeName === 'string' && !looksLikePath(raw.scopeName) ? scrub(raw.scopeName).slice(0, 80) : '';
  let keyName = null;
  if (typeof raw.keyName === 'string' && /^[A-Za-z_][A-Za-z0-9_]{0,80}$/.test(raw.keyName) && !SECRET_VALUE.some((pattern) => pattern.test(raw.keyName))) {
    keyName = raw.keyName;
  }
  return {
    id: raw.id,
    severity: raw.severity,
    severityLabel: SEVERITY_LABELS[raw.severity],
    rule: raw.rule,
    ruleLabel: RULES[raw.rule],
    scope: raw.scope,
    scopeLabel: SCOPE_LABELS[raw.scope],
    scopeName,
    location: scrub(raw.location).slice(0, 188),
    reason: REASONS[raw.rule],
    keyName,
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
  const badgeCount = items.filter((item) => item.severity === 'high' || item.severity === 'medium').length;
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
 * Card payload for items.json. Unknown fields (paths, file text, tokens) are dropped.
 * There is no action: the card does not ask the core to change a file.
 * @param {object|null} summary
 * @param {{ maxBytes?: number }} [options]
 */
function buildCard(summary, options = {}) {
  if (summary == null) return emptyCard('점검 요약을 기다리는 중입니다.');
  if (summary.unreadable) return emptyCard('요약을 읽지 못했습니다.');
  if (summary.version !== SUPPORTED_VERSION || !Array.isArray(summary.findings)) {
    return emptyCard('이 플러그인이 읽지 못하는 요약 형식입니다.');
  }

  const picked = summary.findings.map(pickItem);
  const items = picked.filter(Boolean).sort((a, b) => {
    const bySeverity = SEVERITY_ORDER[a.severity] - SEVERITY_ORDER[b.severity];
    if (bySeverity !== 0) return bySeverity;
    return a.location < b.location ? -1 : a.location > b.location ? 1 : 0;
  });
  // Rows this version cannot show, such as a rule added to the core after it.
  const unread = picked.length - items.length;
  const totals = summary.totals && typeof summary.totals === 'object' ? summary.totals : {};
  const fileCount = Number.isInteger(totals.fileCount) && totals.fileCount >= 0 ? totals.fileCount : 0;
  const highCount = items.filter((item) => item.severity === 'high').length;
  const mediumCount = items.filter((item) => item.severity === 'medium').length;
  const lowCount = items.filter((item) => item.severity === 'low').length;
  const projectIncluded = summary.projectIncluded === true;
  const projectName = projectIncluded && typeof summary.projectName === 'string' && !looksLikePath(summary.projectName)
    ? scrub(summary.projectName).slice(0, 80)
    : '';
  // "Nothing found" is only said when that is what happened: no row was left out by this plugin,
  // and when the scan stopped at a limit the message says that first.
  const partial = summary.truncated === true;
  let message;
  if (items.length === 0 && unread === 0) message = partial ? `범위가 넓어 일부만 점검했습니다. ${NOTHING_FOUND}` : NOTHING_FOUND;
  else message = partial ? `항목이 많아 일부만 표시합니다. ${DISCLAIMER}` : DISCLAIMER;
  if (unread > 0) message = `${message} 이 플러그인이 읽지 못한 항목 ${unread}개는 표시하지 않았습니다.`;
  if (!projectIncluded) message = `${message} 선택한 프로젝트 폴더는 보지 않았습니다.`;

  const card = {
    version: SUPPORTED_VERSION,
    badgeCount: highCount + mediumCount,
    updatedAt: typeof summary.generatedAt === 'string' ? summary.generatedAt : null,
    status: partial || unread > 0 ? 'truncated' : items.length === 0 ? 'empty' : 'ok',
    message,
    disclaimer: DISCLAIMER,
    projectIncluded,
    projectName,
    totals: { fileCount, findingCount: items.length, highCount, mediumCount, lowCount },
    items,
  };
  return limitCard(card, options.maxBytes || MAX_SNAPSHOT_BYTES);
}

module.exports = {
  SUPPORTED_VERSION,
  MAX_SNAPSHOT_BYTES,
  RULES,
  REASONS,
  DISCLAIMER,
  isSensitiveEnvName,
  isInsideDataDir,
  scrub,
  buildCard,
};
