'use strict';

const { execFile } = require('node:child_process');
const { createHash } = require('node:crypto');
const { createWriteStream, promises: fs } = require('node:fs');
const path = require('node:path');
const { pipeline } = require('node:stream/promises');
const { setTimeout: delay } = require('node:timers/promises');
const { promisify } = require('node:util');
const { StartLauncher } = require('../launcher.js');
const { latestAsset, ReleaseUnavailable } = require('./release.js');

const launcher = new StartLauncher();
const releaseHosts = new Set(['github.com', 'release-assets.githubusercontent.com', 'objects.githubusercontent.com']);

async function responseBody(url, signal) {
  let target = new URL(url);
  for (let hop = 0; hop <= 5; hop++) {
    if (target.protocol !== 'https:' || target.port || target.username || target.password ||
        !releaseHosts.has(target.hostname)) throw new Error('Unsafe Urd download URL.');
    let response;
    try {
      response = await fetch(target, { redirect: 'manual', signal });
    } catch (error) {
      throw new ReleaseUnavailable('The sidebar needs to download Urd from GitHub. Check your connection. ' +
        'If Urd is already running, use it in your browser.', { cause: error });
    }
    if (response.status === 200 && response.body) return response.body;
    await response.body?.cancel();
    const location = response.headers.get('location');
    if (!location || ![301, 302, 303, 307, 308].includes(response.status))
      throw new ReleaseUnavailable(`Urd download failed (HTTP ${response.status}).`);
    target = new URL(location, target);
  }
  throw new Error('Too many Urd download redirects.');
}

async function download(file, asset, signal, report) {
  const controller = new AbortController();
  const cancel = () => controller.abort(signal.reason);
  signal?.addEventListener('abort', cancel, { once: true });
  const timer = setTimeout(() => controller.abort(new ReleaseUnavailable('Urd download timed out.')), 30000);
  const hash = createHash('sha256');
  let received = 0;
  let lastReport = 0;
  function progress() {
    const now = Date.now();
    if (received !== asset.size && now - lastReport < 100) return;
    lastReport = now;
    report({ phase: 'downloading', received, total: asset.size });
  }
  try {
    signal?.throwIfAborted();
    progress();
    const body = await responseBody(asset.url, controller.signal);
    await pipeline(body, async function* (chunks) {
      for await (const chunk of chunks) {
        timer.refresh();
        received += chunk.length;
        if (received > asset.size) throw new Error('Urd download exceeds expected size.');
        hash.update(chunk);
        progress();
        yield chunk;
      }
    }, createWriteStream(file, { flags: 'wx', mode: 0o600 }), { signal: controller.signal });
    if (received !== asset.size || hash.digest('hex') !== asset.sha256)
      throw new Error('Urd download failed size or SHA-256 verification.');
  } catch (error) {
    controller.signal.throwIfAborted();
    throw error;
  } finally {
    clearTimeout(timer);
    signal?.removeEventListener('abort', cancel);
    controller.abort();
  }
}

async function extract(file, root, signal) {
  const windows = process.platform === 'win32';
  const tar = windows ? path.join(process.env.SystemRoot, 'System32', 'tar.exe') : '/usr/bin/tar';
  if (!path.isAbsolute(tar)) throw new Error('Cannot locate the system tar executable.');
  // Only Unix archives have a wrapper directory. Don't inherit TAR_OPTIONS or a user PATH.
  const args = windows ? ['-xf', file] : ['-xzf', file, '--strip-components=1'];
  await fs.mkdir(root, { mode: 0o700 });
  await promisify(execFile)(tar, args, {
    cwd: root, windowsHide: true, signal, timeout: 300000,
    env: windows ? { SystemRoot: process.env.SystemRoot } : { PATH: '/usr/bin:/bin' },
  });
  await launcher.validateRoot(root, { managed: true });
}

async function ready(root, missing = []) {
  for (const folder of ['', 'app', 'app/agent-bin']) {
    const dir = await fs.lstat(path.join(root, folder)).catch(error => {
      if (error.code !== 'ENOENT') throw error;
    });
    if (!dir && !folder) return false;
    if (!dir?.isDirectory())
      throw new Error(`Cannot repair the cached Urd copy: missing or linked folder ${folder || 'copy'}.`);
  }
  await launcher.validateRoot(root, { managed: true, missing });
  return missing.length === 0;
}

// Another window may still be running this copy. Publish only absent files, never overwrite.
async function publish(root, copy) {
  const missing = [];
  if (await ready(root, missing)) return;
  if (!missing.length) return fs.rename(copy, root);
  for (const file of missing) {
    try {
      await fs.link(path.join(copy, file), path.join(root, file));
    } catch (error) {
      if (error.code !== 'EEXIST') throw new Error(`Could not repair ${file} in the cached Urd copy.`, { cause: error });
    }
  }
  await launcher.validateRoot(root, { managed: true });
}

const remove = directory => fs.rm(directory, { recursive: true, force: true, maxRetries: 3 });

// Claim by renaming a non-empty directory. A waiter may only unlink the specific
// owner's token it observed, never a successor's lock (even after suspension).
async function release(lock, owner) {
  if (owner) await fs.rm(path.join(lock, owner), { force: true });
  await fs.rmdir(lock).catch(error => {
    if (!['ENOENT', 'ENOTEMPTY', 'EEXIST'].includes(error.code)) throw error;
  });
}

async function recover(lock, conflict) {
  const entries = await fs.readdir(lock).catch(error => {
    if (error.code !== 'ENOENT') throw error;
  });
  if (!entries) {
    if (['EPERM', 'EACCES'].includes(conflict.code)) throw conflict;
    return;
  }
  if (!entries.length) return release(lock);
  const [owner] = entries;
  if (entries.length !== 1 || !/^stage-[a-zA-Z0-9]{6}$/.test(owner)) throw conflict;
  const stat = await fs.stat(path.join(lock, owner)).catch(error => {
    if (error.code !== 'ENOENT') throw error;
  });
  if (!stat || Date.now() - stat.mtimeMs <= 90000) return;
  await release(lock, owner);
  await remove(path.join(path.dirname(lock), owner));
}

async function claim(lock, stage, root, signal, report) {
  const candidate = path.join(stage, 'claim');
  await fs.mkdir(candidate);
  while (true) {
    signal?.throwIfAborted();
    await fs.writeFile(path.join(candidate, path.basename(stage)), '');
    try {
      await fs.rename(candidate, lock);
      return true;
    } catch (error) {
      if (!['ENOTEMPTY', 'EEXIST', 'EPERM', 'EACCES'].includes(error.code)) throw error;
      await recover(lock, error);
    }
    report({ phase: 'waiting' });
    await delay(500, undefined, { signal });
    if (await ready(root)) return false;
  }
}

async function ensureInstalled(storagePath, asset, { signal, report = () => {} } = {}) {
  if (!/^[a-f0-9]{64}$/.test(asset.sha256) || !Number.isSafeInteger(asset.size) || asset.size <= 0)
    throw new Error('Invalid Urd release metadata.');
  signal?.throwIfAborted();
  const cache = path.resolve(storagePath, 'runtime', asset.sha256);
  const root = path.join(cache, 'copy');
  if (await ready(root)) return root;
  await fs.mkdir(cache, { recursive: true, mode: 0o700 });
  const stage = await fs.mkdtemp(path.join(cache, 'stage-'));
  const owner = path.basename(stage);
  const lock = path.join(cache, 'lock');
  try {
    if (!await claim(lock, stage, root, signal, report)) return root;
    const heartbeat = setInterval(() => {
      const now = new Date();
      fs.utimes(path.join(lock, owner), now, now).catch(() => {});
    }, 10000);
    try {
      if (await ready(root)) return root;
      const file = path.join(stage, 'archive');
      const copy = path.join(stage, 'copy');
      await download(file, asset, signal, report);
      signal?.throwIfAborted();
      report({ phase: 'extracting' });
      await extract(file, copy, signal);
      signal?.throwIfAborted();
      await publish(root, copy);
      return root;
    } finally {
      clearInterval(heartbeat);
      await release(lock, owner);
    }
  } finally {
    await remove(stage);
  }
}

// Each verified install gets an immutable receipt. An older window completing
// its download late cannot overwrite another window's choice for offline use.
async function lastInstalled(directory) {
  const entries = await fs.readdir(directory).catch(error => {
    if (error.code !== 'ENOENT') throw error;
    return [];
  });
  let last;
  for (const entry of entries) {
    const match = /^(\d+)-([a-f0-9]{64})$/.exec(entry);
    if (!match) continue;
    const publishedAt = Number(match[1]);
    if (Number.isSafeInteger(publishedAt) && (!last || publishedAt > last.publishedAt))
      last = { publishedAt, sha256: match[2] };
  }
  return last;
}

async function installLatest(storagePath, target, options = {}) {
  const { signal } = options;
  signal?.throwIfAborted();
  const runtime = path.resolve(storagePath, 'runtime');
  const receipts = path.join(runtime, target);
  try {
    const asset = await latestAsset(target, signal);
    const last = await lastInstalled(receipts);
    if (last && last.publishedAt > asset.publishedAt)
      throw new ReleaseUnavailable('GitHub returned an older Urd release. Try again later.');
    if (last?.publishedAt === asset.publishedAt && last.sha256 !== asset.sha256)
      throw new Error('The Urd release checksum has changed.');
    const root = await ensureInstalled(storagePath, asset, options);
    signal?.throwIfAborted();
    if (last?.publishedAt === asset.publishedAt) return root;

    await fs.mkdir(receipts, { recursive: true, mode: 0o700 });
    const receipt = path.join(receipts, `${asset.publishedAt}-${asset.sha256}`);
    await fs.writeFile(receipt, '', { flag: 'wx' }).catch(error => {
      if (error.code !== 'EEXIST') throw error;
    });
    return root;
  } catch (error) {
    signal?.throwIfAborted();
    if (!(error instanceof ReleaseUnavailable)) throw error;
    const last = await lastInstalled(receipts);
    const root = last && path.join(runtime, last.sha256, 'copy');
    if (!root || !await ready(root)) throw error;
    return root;
  }
}

module.exports = { ensureInstalled, installLatest };
