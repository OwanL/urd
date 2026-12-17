'use strict';

const fs = require('node:fs');
const path = require('node:path');

function plain(pathname, directory) {
  try {
    const stat = fs.lstatSync(pathname);
    return !stat.isSymbolicLink() && (directory ? stat.isDirectory() : stat.isFile());
  } catch {
    return false;
  }
}

function validId(id) {
  return typeof id === 'string' && id.length > 0 && id === id.trim() && !id.startsWith('.') && !id.endsWith('.') &&
    !id.includes('..') && !/[\\/:\x00-\x1f\x7f-\x9f]/.test(id);
}

function build(buildsRoot, id, platform) {
  if (!validId(id)) return null;
  const dir = path.join(buildsRoot, id);
  const app = path.join(dir, 'app');
  const server = path.join(app, platform === 'win32' ? 'Urd.Server.exe' : 'Urd.Server');
  const wwwroot = path.join(app, 'wwwroot');
  if (!plain(dir, true) || !plain(app, true) || !plain(server, false) ||
      !plain(wwwroot, true) || !plain(path.join(wwwroot, 'index.html'), false)) return null;
  if (platform !== 'win32') {
    try { fs.accessSync(server, fs.constants.X_OK); } catch { return null; }
  }
  let time;
  try {
    const manifestPath = path.join(dir, 'build-manifest.json');
    if (!plain(manifestPath, false) || fs.statSync(manifestPath).size > 64 * 1024) throw new Error('Invalid manifest');
    const manifest = JSON.parse(fs.readFileSync(manifestPath, 'utf8'));
    if (manifest.version === 1 && manifest.buildId === id && typeof manifest.builtAtUtc === 'string') {
      const parsed = Date.parse(manifest.builtAtUtc);
      if (Number.isFinite(parsed)) time = parsed;
    }
  } catch { /* Older builds may not have a manifest. */ }
  if (time === undefined) {
    const stamp = id.match(/^Urd-.+?-(\d{4})(\d{2})(\d{2})-(\d{2})(\d{2})(\d{2})-.+$/);
    if (stamp) {
      const iso = `${stamp[1]}-${stamp[2]}-${stamp[3]}T${stamp[4]}:${stamp[5]}:${stamp[6]}Z`;
      const parsed = Date.parse(iso);
      if (Number.isFinite(parsed) && new Date(parsed).toISOString().slice(0, 19) === iso.slice(0, 19)) time = parsed;
    }
  }
  if (time === undefined) time = fs.statSync(dir).mtimeMs;
  return { id, dir, time };
}

function selectBuild(buildsRoot, stateFile, platform) {
  try {
    const state = JSON.parse(fs.readFileSync(stateFile, 'utf8'));
    const current = build(buildsRoot, state.currentBuildId, platform);
    if (current) return current.dir;
  } catch { /* Missing or invalid state falls back to the catalog. */ }
  let entries = [];
  try { entries = fs.readdirSync(buildsRoot); } catch { /* Report a single actionable error below. */ }
  const builds = entries.filter(id => id.startsWith('Urd-')).map(id => build(buildsRoot, id, platform)).filter(Boolean);
  builds.sort((a, b) => b.time - a.time || (a.id < b.id ? 1 : a.id > b.id ? -1 : 0));
  return builds[0]?.dir;
}

module.exports = { selectBuild };
if (require.main === module) {
  const [buildsRoot, stateFile] = process.argv.slice(2);
  const selected = selectBuild(buildsRoot, stateFile, process.platform);
  if (!selected) {
    console.error(`No valid Urd host build found in ${buildsRoot}. Build a portable copy first.`);
    process.exit(1);
  }
  process.stdout.write(selected);
}
