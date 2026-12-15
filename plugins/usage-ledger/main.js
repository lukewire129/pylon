'use strict';
// Usage ledger plugin. Reads summary.json from its own data directory (written by Pylon)
// and writes items.json for the card. It does not call the network, spawn processes, or read
// Pylon state, credentials, or transcript files.

const fs = require('node:fs');
const path = require('node:path');
const lib = require('./lib');

for (const key of Object.keys(process.env)) {
  if (lib.isSensitiveEnvName(key)) delete process.env[key];
}

const dataDir = process.env.PYLON_PLUGIN_DATA_DIR || path.join(__dirname, '.data');
const SUMMARY_FILE = path.join(dataDir, 'summary.json');
const ITEMS_FILE = path.join(dataDir, 'items.json');
const POLL_MS = 3000;

const log = (msg) => console.log(`[${new Date().toISOString()}] ${msg}`);

if (!lib.isInsideDataDir(dataDir, SUMMARY_FILE) || !lib.isInsideDataDir(dataDir, ITEMS_FILE)) {
  log('refusing to use a data path outside the plugin data directory');
  process.exit(1);
}

function loadSummary() {
  let text;
  try {
    text = fs.readFileSync(SUMMARY_FILE, 'utf8');
  } catch (e) {
    return e && e.code === 'ENOENT' ? null : { unreadable: true };
  }
  try {
    return JSON.parse(text);
  } catch {
    return { unreadable: true };
  }
}

function writeJsonAtomic(file, value) {
  fs.mkdirSync(path.dirname(file), { recursive: true });
  const tmp = `${file}.${process.pid}.tmp`;
  fs.writeFileSync(tmp, JSON.stringify(value));
  fs.renameSync(tmp, file);
}

let lastStamp = '';

function publish() {
  let stamp = 'missing';
  try {
    const info = fs.statSync(SUMMARY_FILE);
    stamp = `${info.mtimeMs}:${info.size}`;
  } catch {
    stamp = 'missing';
  }
  if (stamp === lastStamp) return;
  const card = lib.buildCard(loadSummary());
  writeJsonAtomic(ITEMS_FILE, card);
  lastStamp = stamp;
  log(`card ${card.status} sessions=${card.items.length} badge=${card.badgeCount}`);
}

let stopping = false;
publish();
const timer = setInterval(() => {
  if (!stopping) publish();
}, POLL_MS);
timer.unref?.();

process.stdin.resume();
process.stdin.on('end', () => { stopping = true; clearInterval(timer); process.exit(0); });
process.on('SIGTERM', () => { stopping = true; clearInterval(timer); process.exit(0); });
process.on('SIGINT', () => { stopping = true; clearInterval(timer); process.exit(0); });
