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

function exists(file) {
  try {
    fs.lstatSync(file);
    return true;
  } catch (error) {
    if (error.code === 'ENOENT') return false;
    throw error;
  }
}

function owned(file, directory = false) {
  const stat = fs.lstatSync(file);
  if (directory ? !stat.isDirectory() : !stat.isFile() || stat.nlink !== 1) return false;
  return process.platform === 'win32' || (stat.uid === process.geteuid() && !(stat.mode & 0o022));
}

function read(file) {
  if (!owned(file)) throw Error('Expected an owned, regular file');
  return JSON.parse(fs.readFileSync(file, 'utf8'));
}

// Check the user's binding before selecting even an older supervisor. Never use a path
// supplied by the profile to read a state file or choose a build.
function boundState(root, stateFile, home) {
  const windows = process.platform === 'win32';
  const key = file => windows ? path.resolve(file).toUpperCase() : path.resolve(file);
  const hash = require('node:crypto').createHash('sha256').update(key(root)).digest('hex').toUpperCase();
  const directory = path.join(home, windows ? 'Urd' : '.local/share/urd');
  const standard = path.join(root, 'host-state.json');
  let required = false;
  for (const [folder, marker] of [['hosts', '.urd-host-id'], ['launches', '.urd-launch-id']]) {
    const file = path.join(directory, folder, hash + '.json');
    if (!exists(file)) {
      if (exists(path.join(root, marker))) throw Error(`Restore the missing user binding (${file}) and original host state`);
      continue;
    }
    const saved = read(file);
    const markerFile = path.join(root, marker);
    if (!/^[0-9a-f]{32}$/i.test(saved.Id)) throw Error('Invalid user binding');
    if (exists(markerFile)) {
      if (!owned(markerFile) || fs.statSync(markerFile).size > 65) throw Error('Invalid profile marker');
      const value = fs.readFileSync(markerFile, 'utf8');
      const drained = folder === 'launches' && value.startsWith(saved.Id + ':') && /^[0-9a-f]{32}$/i.test(value.slice(33));
      if (value !== saved.Id && !drained) throw Error('Profile marker does not match user binding');
    }
    let state = saved.StatePath;
    if (folder === 'launches') {
      const args = saved.Arguments;
      if (!Array.isArray(args) || !args.length) throw Error('Invalid launch binding');
      if (saved.Launcher != null) {
        if (!path.isAbsolute(saved.Launcher) || args[0] === '--host') throw Error('Invalid launcher');
        continue;
      }
      const index = args.indexOf('--state-file');
      const profile = args.indexOf('--data-root');
      if (args[0] !== '--host' || profile < 0 || profile !== args.lastIndexOf('--data-root') ||
          index !== args.lastIndexOf('--state-file') || !path.isAbsolute(args[profile + 1]) || key(args[profile + 1]) !== key(root))
        throw Error('Invalid host binding');
      state = index === -1 ? standard : args[index + 1];
    }
    if (!path.isAbsolute(state) || key(state) !== key(stateFile)) throw Error(`Expected --state-file ${state}`);
    required = true;
  }
  if (key(stateFile) !== key(standard)) {
    if (exists(standard)) {
      const state = read(standard);
      if (!validId(state.currentBuildId) || state.activeTrial) throw Error(`Check ${standard}`);
    } else if (exists(standard + '.host.lock') || exists(standard + '.lock')) {
      throw Error(`Missing ${standard}`);
    }
  }
  const backups = path.join(root, 'host-backups');
  if (!exists(backups)) return required;
  if (!owned(backups, true)) throw Error('Invalid backup directory');
  return required || fs.readdirSync(backups).some(file => file.endsWith('.sqlite'));
}

// Match BuildHostRestore: a truncated SQLite snapshot can still have a valid first page.
function completeSnapshot(file) {
  const fd = fs.openSync(file, 'r');
  try {
    const header = Buffer.alloc(32);
    if (fs.readSync(fd, header) !== header.length || !header.subarray(0, 16).equals(Buffer.from('SQLite format 3\0')))
      return false;
    const size = header.readUInt16BE(16);
    const pageSize = size === 1 ? 65536 : size;
    const pages = header.readUInt32BE(28);
    return pageSize >= 512 && (pageSize & (pageSize - 1)) === 0 && pages > 0 && fs.fstatSync(fd).size === pageSize * pages;
  } finally {
    fs.closeSync(fd);
  }
}

// The selected supervisor might predate backup path checks. Verify before handing it state.
function checkBackups(root, trial) {
  if (!/^[0-9a-f]{32}$/.test(trial.attemptId)) throw Error('Invalid trial ID');
  const base = path.resolve(root, 'host-backups', trial.attemptId);
  const valid = (file, extension) => file === base + extension && owned(file);
  if (!valid(trial.dbBackupPath, '.sqlite') || !completeSnapshot(trial.dbBackupPath)) throw Error('Invalid database backup');
  const cookies = trial.cookieBackup;
  if (cookies == null) return; // Older trials did not capture cookies.
  if (cookies.existed === false && cookies.backupPath == null) return;
  if (cookies.existed !== true || !valid(cookies.backupPath, '.cookies.json')) throw Error('Invalid cookie backup');
}

function selectBuild(buildsRoot, stateFile, root, home, platform = process.platform) {
  if (![buildsRoot, stateFile, root, home].every(value => value && path.isAbsolute(value)))
    throw Error('Expected absolute builds, state, profile and user paths');
  const required = boundState(root, stateFile, home);
  if (exists(stateFile)) {
    const state = read(stateFile);
    const trial = state.activeTrial;
    if (trial != null) {
      if (trial.previousBuildId !== state.currentBuildId || !validId(trial.candidateBuildId) ||
          trial.candidateBuildId === state.currentBuildId ||
          !['pending', 'starting', 'awaiting-confirmation', 'confirmed', 'rolling-back'].includes(trial.phase))
        throw Error('Invalid trial state');
      checkBackups(root, trial);
    }
    return build(buildsRoot, state.currentBuildId, platform)?.dir;
  }
  if (required || exists(stateFile + '.host.lock') || exists(stateFile + '.lock')) throw Error('Missing host state');
  let entries = [];
  try { entries = fs.readdirSync(buildsRoot); } catch { /* Report a single actionable error below. */ }
  const builds = entries.filter(id => id.startsWith('Urd-')).map(id => build(buildsRoot, id, platform)).filter(Boolean);
  builds.sort((a, b) => b.time - a.time || (a.id < b.id ? 1 : a.id > b.id ? -1 : 0));
  return builds[0]?.dir;
}

module.exports = { selectBuild };
if (require.main === module) {
  const [buildsRoot, stateFile, root, home] = process.argv.slice(2);
  try {
    if (process.env.URD_EXPECTED_LAUNCH !== undefined || process.env.URD_LAUNCH_ID !== undefined)
      throw Error('Saved launches are no longer supported');
    const selected = selectBuild(buildsRoot, stateFile, root, home);
    if (!selected) throw Error(`No valid selected Urd host build in ${buildsRoot}`);
    process.stdout.write(selected);
  } catch (error) {
    console.error(`${error.message}. Check the original Host and --state-file (${stateFile}).`);
    process.exitCode = 1;
  }
}
