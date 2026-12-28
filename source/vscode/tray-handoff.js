'use strict';

const fs = require('node:fs');
const path = require('node:path');
const { normalizeCopyRoot, parseLoopbackOrigin } = require('./launcher.js');

const HANDOFF_MAX_BYTES = 4096;
const HANDOFF_MAX_AGE_MS = 5 * 60 * 1000;

function invalidHandoff() {
  return new Error('The Urd request is invalid or expired. Try again from Urd.');
}

function handoffToken(uri) {
  if (!uri || uri.scheme !== 'vscode' || uri.authority !== 'urd.urd' ||
      uri.path !== '/open' || uri.fragment || !/^[0-9a-f]{32}$/.test(uri.query))
    throw invalidHandoff();
  return uri.query;
}

function handoffPath(platform, environment) {
  if (platform === 'win32') {
    const localAppData = environment.LOCALAPPDATA;
    if (typeof localAppData !== 'string' || !/^[A-Za-z]:[\\/]/.test(localAppData))
      throw invalidHandoff();
    return path.win32.join(localAppData, 'Urd', 'vscode', 'open.json');
  }

  const dataHome = environment.XDG_DATA_HOME;
  if (typeof dataHome === 'string' && path.posix.isAbsolute(dataHome))
    return path.posix.join(dataHome, 'urd', 'vscode', 'open.json');
  const home = environment.HOME;
  if (typeof home !== 'string' || !path.posix.isAbsolute(home))
    throw invalidHandoff();
  return path.posix.join(home, '.local', 'share', 'urd', 'vscode', 'open.json');
}

function validateHandoffStat(stat, timestamp, userId) {
  if (!stat.isFile() || !Number.isFinite(stat.mtimeMs) ||
      Math.floor(stat.mtimeMs) > timestamp || timestamp - stat.mtimeMs > HANDOFF_MAX_AGE_MS ||
      !Number.isInteger(stat.size) || stat.size < 1 || stat.size > HANDOFF_MAX_BYTES ||
      (userId !== undefined && (stat.uid !== userId || !Number.isInteger(stat.mode) || (stat.mode & 0o077) !== 0)))
    throw invalidHandoff();
}

async function readHandoffFile(location, { fileSystem, now, flags, userId }) {
  let handle;
  try {
    handle = await fileSystem.open(location, flags);
  } catch {
    throw invalidHandoff();
  }
  try {
    const before = await handle.stat();
    validateHandoffStat(before, now(), userId);
    const buffer = Buffer.alloc(HANDOFF_MAX_BYTES + 1);
    const { bytesRead } = await handle.read(buffer, 0, buffer.length, 0);
    const after = await handle.stat();
    validateHandoffStat(after, now(), userId);
    if (bytesRead !== before.size || before.size !== after.size || before.mtimeMs !== after.mtimeMs)
      throw invalidHandoff();
    try {
      return JSON.parse(buffer.toString('utf8', 0, bytesRead));
    } catch {
      throw invalidHandoff();
    }
  } finally {
    await handle.close();
  }
}

function validateWindowsHandoff(handoff, token) {
  if (!handoff || typeof handoff !== 'object' || Array.isArray(handoff) ||
      Object.keys(handoff).sort().join(',') !== 'root,token' ||
      handoff.token !== token || typeof handoff.root !== 'string')
    throw invalidHandoff();
  try {
    return normalizeCopyRoot(handoff.root, 'win32');
  } catch {
    throw invalidHandoff();
  }
}

function validateLinuxHandoff(handoff, token) {
  if (!handoff || typeof handoff !== 'object' || Array.isArray(handoff) ||
      Object.keys(handoff).sort().join(',') !== 'origin,root,token' ||
      handoff.token !== token || typeof handoff.root !== 'string' || typeof handoff.origin !== 'string')
    throw invalidHandoff();
  try {
    const root = normalizeCopyRoot(handoff.root, 'linux');
    const origin = parseLoopbackOrigin(handoff.origin);
    if (origin !== handoff.origin) throw invalidHandoff();
    return { root, origin };
  } catch {
    throw invalidHandoff();
  }
}

async function readTrayHandoff(uri, {
  fileSystem = fs.promises,
  environment = process.env,
  now = Date.now,
} = {}) {
  const token = handoffToken(uri);
  const location = handoffPath('win32', environment);
  const handoff = await readHandoffFile(location, { fileSystem, now, flags: 'r' });
  return validateWindowsHandoff(handoff, token);
}

async function readLinuxHandoff(uri, {
  fileSystem = fs.promises,
  environment = process.env,
  now = Date.now,
  userId = process.getuid?.(),
} = {}) {
  const token = handoffToken(uri);
  if (!Number.isInteger(userId) || !Number.isInteger(fs.constants.O_NOFOLLOW) || !Number.isInteger(fs.constants.O_NONBLOCK))
    throw invalidHandoff();
  const location = handoffPath('linux', environment);
  const flags = fs.constants.O_RDONLY | fs.constants.O_NOFOLLOW | fs.constants.O_NONBLOCK;
  const handoff = await readHandoffFile(location, { fileSystem, now, flags, userId });
  return validateLinuxHandoff(handoff, token);
}

// VS Code can activate us while still asking the user to approve the URI.
// The file alone can delay automatic setup, never authorize opening a copy.
async function pendingHandoff(platform, environment, lastOpened) {
  if (platform !== 'linux' && platform !== 'win32') return false;
  try {
    const stat = await fs.promises.lstat(handoffPath(platform, environment));
    validateHandoffStat(stat, Date.now(), platform === 'linux' ? process.getuid?.() : undefined);
    return Math.floor(stat.mtimeMs) > lastOpened;
  } catch {
    return false;
  }
}

module.exports = { pendingHandoff, readLinuxHandoff, readTrayHandoff };
