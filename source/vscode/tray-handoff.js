'use strict';

const fs = require('node:fs');
const path = require('node:path');
const { normalizeCopyRoot } = require('./launcher.js');

const HANDOFF_MAX_BYTES = 4096;
const HANDOFF_MAX_AGE_MS = 5 * 60 * 1000;

function invalidHandoff() {
  return new Error('The Urd tray handoff is invalid or expired.');
}

function handoffToken(uri) {
  if (!uri || uri.scheme !== 'vscode' || uri.authority !== 'urd.urd' ||
      uri.path !== '/open' || uri.fragment || !/^[0-9a-f]{32}$/.test(uri.query))
    throw invalidHandoff();
  return uri.query;
}

function validateHandoffStat(stat, timestamp) {
  // Date.now() reports whole milliseconds; file timestamps can include fractions.
  if (!stat.isFile() || !Number.isFinite(stat.mtimeMs) ||
      Math.floor(stat.mtimeMs) > timestamp || timestamp - stat.mtimeMs > HANDOFF_MAX_AGE_MS ||
      !Number.isInteger(stat.size) || stat.size < 1 || stat.size > HANDOFF_MAX_BYTES)
    throw invalidHandoff();
}

async function readTrayHandoff(uri, {
  fileSystem = fs.promises,
  environment = process.env,
  now = Date.now,
} = {}) {
  const token = handoffToken(uri);
  const localAppData = environment.LOCALAPPDATA;
  if (typeof localAppData !== 'string' || !/^[A-Za-z]:[\\/]/.test(localAppData))
    throw invalidHandoff();
  const handoffPath = path.win32.join(localAppData, 'Urd', 'vscode', 'open.json');

  let handle;
  try {
    handle = await fileSystem.open(handoffPath, 'r');
  } catch {
    throw invalidHandoff();
  }
  try {
    const before = await handle.stat();
    validateHandoffStat(before, now());
    const buffer = Buffer.alloc(HANDOFF_MAX_BYTES + 1);
    const { bytesRead } = await handle.read(buffer, 0, buffer.length, 0);
    const after = await handle.stat();
    validateHandoffStat(after, now());
    if (bytesRead !== before.size || before.size !== after.size || before.mtimeMs !== after.mtimeMs)
      throw invalidHandoff();

    let handoff;
    try {
      handoff = JSON.parse(buffer.toString('utf8', 0, bytesRead));
    } catch {
      throw invalidHandoff();
    }
    if (!handoff || typeof handoff !== 'object' || Array.isArray(handoff) ||
        Object.keys(handoff).sort().join(',') !== 'root,token' ||
        handoff.token !== token || typeof handoff.root !== 'string')
      throw invalidHandoff();
    try {
      return normalizeCopyRoot(handoff.root, 'win32');
    } catch {
      throw invalidHandoff();
    }
  } finally {
    await handle.close();
  }
}

module.exports = { readTrayHandoff };
