'use strict';
// repo-watch discover: lists the repos the signed-in gh / glab account can reach on ONE server, for the
// "목록에서 고르기" of a source in the settings popup. Pylon runs this once per click (node discover.js) with that
// source's unsaved form values in PYLON_PLUGIN_CONFIG ({ kind, host, repos }) and reads one JSON object from stdout:
//   { "options": [{ "value", "label", "group" }], "warnings": [string], "error": string|null }
// It only reads from the remote; nothing is changed.

const { spawn } = require('node:child_process');
const lib = require('./lib');

const TIMEOUT_MS = 45_000;
const MAX_REPOS = 400;

function run(command, args, env) {
  return new Promise((resolve, reject) => {
    const child = spawn(command, args, {
      stdio: ['ignore', 'pipe', 'pipe'],
      env: { ...process.env, ...env, NO_COLOR: '1', GH_PROMPT_DISABLED: '1' },
      windowsHide: true,
    });
    let stdout = '';
    let stderr = '';
    const timer = setTimeout(() => { child.kill(); reject(new Error(`${command} 응답이 ${TIMEOUT_MS / 1000}초 안에 오지 않았습니다.`)); }, TIMEOUT_MS);
    child.stdout.on('data', (d) => { stdout += d; });
    child.stderr.on('data', (d) => { stderr += d; });
    child.on('error', (e) => { clearTimeout(timer); reject(new Error(`${command} 실행 실패: ${e.message}`)); });
    child.on('close', (code) => {
      clearTimeout(timer);
      if (code === 0) resolve(stdout);
      else reject(new Error((stderr.trim().split(/\r?\n/).filter(Boolean).pop() || `${command} 종료 코드 ${code}`).slice(0, 300)));
    });
  });
}

async function listGitHub(hostName) {
  const env = hostName !== 'github.com' ? { GH_HOST: hostName } : {};
  const out = await run('gh', ['api', '--paginate', 'user/repos?per_page=100&sort=pushed&affiliation=owner,collaborator,organization_member',
    '--jq', '.[] | select(.archived|not) | .full_name'], env);
  return lib.cleanPaths(out.split(/\r?\n/)).slice(0, MAX_REPOS);
}

async function listGitLab(hostName) {
  const env = hostName !== 'gitlab.com' ? { GITLAB_HOST: hostName } : {};
  const paths = [];
  for (let page = 1; page <= 4; page += 1) {
    const out = await run('glab', ['api', `projects?membership=true&simple=true&archived=false&order_by=last_activity_at&per_page=100&page=${page}`], env);
    const rows = out.trim() ? JSON.parse(out) : [];
    for (const row of Array.isArray(rows) ? rows : []) paths.push(row && row.path_with_namespace);
    if (!Array.isArray(rows) || rows.length < 100) break;
  }
  return lib.cleanPaths(paths).slice(0, MAX_REPOS);
}

async function main() {
  let config = {};
  try { config = JSON.parse(process.env.PYLON_PLUGIN_CONFIG || '{}'); } catch { /* use defaults */ }
  const kind = config.kind === 'gitlab' ? 'gitlab' : 'github';
  const typed = String(config.host || '').trim().toLowerCase();
  if (typed && !/^[A-Za-z0-9][A-Za-z0-9.-]*$/.test(typed)) {
    process.stdout.write(JSON.stringify({ options: [], warnings: [], error: `서버 주소가 올바르지 않습니다: ${typed}` }));
    return;
  }
  const hostName = typed || (kind === 'gitlab' ? 'gitlab.com' : 'github.com');
  const group = kind === 'gitlab' ? `GitLab (${hostName})` : `GitHub (${hostName})`;
  const paths = kind === 'gitlab' ? await listGitLab(hostName) : await listGitHub(hostName);
  process.stdout.write(JSON.stringify({ options: paths.map((path) => ({ value: path, label: path, group })), warnings: [], error: null }));
}

main().catch((e) => {
  process.stdout.write(JSON.stringify({ options: [], warnings: [], error: String(e && e.message || e) }));
});
