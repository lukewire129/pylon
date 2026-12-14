'use strict';
// repo-watch: polls open issues / PRs (MRs) of the configured repos through the gh / glab CLI and
// writes the result to <data dir>/items.json for the card window. It only reads; it never changes
// anything on the remote or on this machine (apart from its own files in the data dir).

const fs = require('node:fs');
const path = require('node:path');
const { spawn } = require('node:child_process');
const lib = require('./lib');

const dataDir = process.env.PYLON_PLUGIN_DATA_DIR || path.join(__dirname, '.data');
const CONFIG_FILE = path.join(dataDir, 'config.json');
const ITEMS_FILE = path.join(dataDir, 'items.json');
const SEEN_FILE = path.join(dataDir, 'seen.json');
const COMMAND_TIMEOUT_MS = 60_000;
const MAX_OUTPUT_BYTES = 20 * 1024 * 1024;

const log = (msg) => console.log(`[${new Date().toISOString()}] ${msg}`);

function readJson(file, fallback) {
  try {
    return JSON.parse(fs.readFileSync(file, 'utf8'));
  } catch {
    return fallback;
  }
}

function writeTextAtomic(file, text) {
  fs.mkdirSync(path.dirname(file), { recursive: true });
  const tmp = `${file}.${process.pid}.tmp`;
  fs.writeFileSync(tmp, text);
  fs.renameSync(tmp, file);
}

// seen.json is small and stays indented so a person can read it. items.json must not:
// pretty-printed Korean bodies were about 3.53MB per repo and about 10.59MB for three.
function writeJsonAtomic(file, value) {
  writeTextAtomic(file, JSON.stringify(value, null, 2));
}

/** Runs gh/glab without a shell and without stdin. Resolves with stdout; rejects with a short, readable message. */
function run(command, args, env) {
  return new Promise((resolve, reject) => {
    const child = spawn(command, args, {
      stdio: ['ignore', 'pipe', 'pipe'],
      env: { ...process.env, ...env, NO_COLOR: '1', GH_PROMPT_DISABLED: '1' },
      windowsHide: true,
    });
    let stdout = '';
    let stderr = '';
    let size = 0;
    const timer = setTimeout(() => {
      child.kill();
      reject(new Error(`${command} 응답이 ${COMMAND_TIMEOUT_MS / 1000}초 안에 오지 않았습니다.`));
    }, COMMAND_TIMEOUT_MS);

    child.stdout.on('data', (d) => {
      size += d.length;
      if (size > MAX_OUTPUT_BYTES) {
        child.kill();
        return;
      }
      stdout += d;
    });
    child.stderr.on('data', (d) => { stderr += d; });
    child.on('error', (e) => { clearTimeout(timer); reject(new Error(`${command} 실행 실패: ${e.message}`)); });
    child.on('close', (code) => {
      clearTimeout(timer);
      if (code === 0) resolve(stdout);
      else reject(new Error((stderr.trim().split(/\r?\n/).filter(Boolean).pop() || `${command} 종료 코드 ${code}`).slice(0, 300)));
    });
  });
}

async function fetchRepo(config, source, lastGood) {
  const { host, repo, key } = source;
  const command = host === 'gitlab' ? 'glab' : 'gh';
  const argsFor = host === 'gitlab' ? lib.glabArgs : lib.ghArgs;
  // The default servers (github.com, gitlab.com) need no override; anything else is addressed through the CLI's host variable.
  const env = host === 'gitlab'
    ? (source.hostName !== 'gitlab.com' ? { GITLAB_HOST: source.hostName } : {})
    : (source.hostName !== 'github.com' ? { GH_HOST: source.hostName } : {});
  const wanted = lib.kindsToFetch(config.kinds);

  const items = [];
  try {
    for (const kind of ['pr', 'issue']) {
      if (!wanted[kind]) continue;
      const out = await run(command, argsFor(kind, repo), env);
      const parsed = out.trim() ? JSON.parse(out) : [];
      for (const raw of Array.isArray(parsed) ? parsed : []) items.push(lib.normalize(host, kind, repo, raw, key, source.hostName));
    }
    return { repo: key, ok: true, items };
  } catch (e) {
    // Keep what we showed last time so a flaky network does not empty the card.
    const previous = lastGood.get(key);
    return { repo: key, ok: false, error: e.message, stale: Boolean(previous), items: previous || [] };
  }
}

let stopping = false;
let wake = null;
const sleep = (ms) => new Promise((resolve) => { wake = resolve; setTimeout(resolve, ms).unref?.(); });

async function main() {
  log(`repo-watch started (node ${process.version})`);
  const lastGood = new Map();

  while (!stopping) {
    const config = readJson(CONFIG_FILE, null);
    const intervalSec = Math.max(60, Number(config && config.interval) || 240);
    const { repos, invalid } = lib.sourcesFromConfig(config);

    if (!config || repos.length === 0) {
      writeTextAtomic(ITEMS_FILE, lib.serializeSnapshot(lib.buildSnapshot({
        host: 'github', hostName: 'github.com', intervalSec, repoResults: [], nowIso: new Date().toISOString(),
        message: '감시할 레포가 설정되지 않았습니다. 카드 왼쪽 '서버 추가'에서 서버와 레포를 등록해 주세요.',
      })));
      log('no repos configured; waiting');
    } else {
      const results = [];
      for (const source of repos) {
        if (stopping) return;
        const r = await fetchRepo(config, source, lastGood);
        if (r.ok) lastGood.set(source.key, r.items);
        results.push(r);
        log(`${source.key}: ${r.ok ? `${r.items.length} item(s)` : `error: ${r.error}`}`);
      }

      const nowIso = new Date().toISOString();
      const seen = lib.applySeen(results.flatMap((r) => r.items), readJson(SEEN_FILE, null), nowIso);
      writeJsonAtomic(SEEN_FILE, seen);
      writeTextAtomic(ITEMS_FILE, lib.serializeSnapshot(lib.buildSnapshot({
        host: repos[0].host, hostName: repos[0].hostName, intervalSec, repoResults: results, nowIso,
        message: invalid.length ? `형식이 올바르지 않아 건너뛴 항목: ${invalid.join(', ')}` : '',
      })));
    }

    log(`next check in ${intervalSec}s`);
    await sleep(intervalSec * 1000);
  }
}

// Pylon keeps our stdin open; when it closes, Pylon is gone and so should we.
process.stdin.resume();
process.stdin.on('end', () => { stopping = true; process.exit(0); });
process.on('SIGTERM', () => { stopping = true; if (wake) wake(); process.exit(0); });

main().catch((e) => {
  log(`fatal: ${e && e.stack ? e.stack : e}`);
  process.exit(1);
});
