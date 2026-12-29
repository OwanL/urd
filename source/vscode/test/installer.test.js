'use strict';

const assert = require('node:assert/strict');
const { execFileSync } = require('node:child_process');
const { createHash } = require('node:crypto');
const fs = require('node:fs/promises');
const os = require('node:os');
const path = require('node:path');
const test = require('node:test');
const { ensureInstalled } = require('../runtime/installer.js');

const windows = process.platform === 'win32';
const url = 'https://github.com/OwanL/urd/releases/download/test/urd' + (windows ? '.zip' : '.tar.gz');

function pin(bytes) {
  return { url, size: bytes.length, sha256: createHash('sha256').update(bytes).digest('hex') };
}

async function fixture(t, valid = true) {
  const storage = await fs.mkdtemp(path.join(os.tmpdir(), 'urd installer-'));
  t.after(() => fs.rm(storage, { recursive: true, force: true }));
  const source = path.join(storage, 'release');
  await fs.mkdir(path.join(source, 'app', 'agent-bin'), { recursive: true });
  await fs.writeFile(path.join(source, 'app', 'agent-bin', 'urd'), 'cli', { mode: 0o755 });
  const start = windows ? 'Start.exe' : 'Start.sh';
  if (valid) await fs.writeFile(path.join(source, start), 'launcher', { mode: 0o755 });
  await fs.writeFile(path.join(source, 'app', windows ? 'Urd.Server.exe' : 'Urd.Server'), 'server', { mode: 0o755 });
  const archive = path.join(storage, 'fixture.zip');
  if (windows) {
    execFileSync(path.join(process.env.SystemRoot, 'System32', 'tar.exe'), ['-acf', archive, '.'], { cwd: source });
  } else {
    execFileSync('/usr/bin/tar', ['-czf', archive, 'release'], { cwd: storage });
  }
  const bytes = await fs.readFile(archive);
  const asset = pin(bytes);
  const cache = path.join(storage, 'runtime', asset.sha256);
  const request = t.mock.method(globalThis, 'fetch', async () => new Response(bytes));
  return { storage, bytes, asset, cache, request, start };
}

test('concurrent installs publish once and reuse the validated copy offline', async t => {
  const { storage, asset, request, start, cache } = await fixture(t);
  const events = [];
  const install = () => ensureInstalled(storage, asset, { report: event => events.push(event) });
  const [root, other] = await Promise.all([install(), install()]);
  assert.equal(root, other);
  assert.equal(await fs.readFile(path.join(root, start), 'utf8'), 'launcher');
  assert.deepEqual(await fs.readdir(cache), ['copy']);
  assert.equal(request.mock.callCount(), 1);
  const progress = events.filter(event => event.phase !== 'waiting');
  assert.deepEqual(progress.at(-2), { phase: 'downloading', received: asset.size, total: asset.size });
  assert.equal(progress.at(-1).phase, 'extracting');
  request.mock.mockImplementation(() => { throw new Error('offline'); });
  assert.equal(await install(), root);
});

test('a missing managed CLI can be repaired after a failed download without replacing other files', async t => {
  const { storage, asset, request, start } = await fixture(t);
  const install = () => ensureInstalled(storage, asset);
  const root = await install();
  const cli = path.join(root, 'app', 'agent-bin', 'urd');
  const launcher = path.join(root, start);
  await fs.writeFile(launcher, 'existing');
  await fs.unlink(cli);
  request.mock.mockImplementationOnce(async () => { throw new TypeError('fetch failed'); });
  await assert.rejects(install(), /download.*GitHub/i);
  assert.equal(await fs.readFile(launcher, 'utf8'), 'existing');
  assert.deepEqual(await Promise.all([install(), install()]), [root, root]);
  assert.equal(await fs.readFile(cli, 'utf8'), 'cli');
  assert.equal(await fs.readFile(launcher, 'utf8'), 'existing');
  assert.equal(request.mock.callCount(), 3);
});

test('missing or linked folders and invalid executables are not repair candidates', async t => {
  const { storage, asset, request } = await fixture(t);
  const install = () => ensureInstalled(storage, asset);
  const bin = path.join(await install(), 'app', 'agent-bin');
  const cli = path.join(bin, 'urd');
  await fs.unlink(cli);
  await fs.mkdir(cli);
  await assert.rejects(install(), /does not contain/);
  await fs.rmdir(cli);
  if (!windows) {
    await fs.symlink(process.execPath, cli);
    await assert.rejects(install(), /does not contain/);
    await fs.unlink(cli);
  }
  const outside = path.join(storage, 'outside');
  await fs.rename(bin, outside);
  await assert.rejects(install(), /missing or linked folder/);
  await fs.symlink(outside, bin, windows ? 'junction' : 'dir');
  await assert.rejects(install(), /missing or linked folder/);
  assert.deepEqual(await fs.readdir(outside), []);
  assert.equal(request.mock.callCount(), 1);
});

test('abort during streaming cleans up and permits retry', async t => {
  const { storage, asset, cache } = await fixture(t);
  const controller = new AbortController();
  await assert.rejects(ensureInstalled(storage, asset, {
    signal: controller.signal,
    report: event => { if (event.received) controller.abort(); },
  }), { name: 'AbortError' });
  assert.deepEqual(await fs.readdir(cache), []);
  await ensureInstalled(storage, asset);
});

test('wrong digest, truncated or oversized responses never reach extraction', async t => {
  const { storage, asset, cache, request, bytes } = await fixture(t);
  for (const data of [Buffer.alloc(bytes.length), bytes.subarray(1), Buffer.concat([bytes, bytes])]) {
    request.mock.mockImplementation(() => new Response(data));
    const phases = [];
    await assert.rejects(ensureInstalled(storage, asset, { report: e => phases.push(e.phase) }), /size/);
    assert.ok(!phases.includes('extracting'));
    assert.deepEqual(await fs.readdir(cache), []);
  }
});

test('rejects untrusted redirects and follows GitHub asset redirects manually', async t => {
  const { storage, asset, request, bytes } = await fixture(t);
  for (const location of ['http://github.com/file', 'https://github.com.example.org/file']) {
    request.mock.mockImplementation(() => Response.redirect(location));
    await assert.rejects(ensureInstalled(storage, asset), /Unsafe/);
  }
  request.mock.mockImplementation((target, options) => {
    assert.equal(options.redirect, 'manual');
    return target.hostname === 'github.com'
      ? Response.redirect('https://release-assets.githubusercontent.com/archive') : new Response(bytes);
  });
  await ensureInstalled(storage, asset);
});

test('a pinned archive missing the launcher is never published', async t => {
  const { storage, asset, cache } = await fixture(t, false);
  await assert.rejects(ensureInstalled(storage, asset), /does not contain/);
  assert.deepEqual(await fs.readdir(cache), []);
});

test('recovers a stale owner and removes its partial archive', async t => {
  const { storage, asset, cache } = await fixture(t);
  await fs.mkdir(path.join(cache, 'lock'), { recursive: true });
  const staleStage = await fs.mkdtemp(path.join(cache, 'stage-'));
  await fs.writeFile(path.join(staleStage, 'archive'), 'partial');
  const owner = path.join(cache, 'lock', path.basename(staleStage));
  await fs.writeFile(owner, '');
  await fs.utimes(owner, 1, 1);
  await ensureInstalled(storage, asset);
  assert.deepEqual(await fs.readdir(cache), ['copy']);
});

test('a cancelled waiter leaves the active installer alone', async t => {
  const { storage, asset, request, bytes, cache } = await fixture(t);
  let complete;
  const response = new Promise(resolve => { complete = resolve; });
  let started;
  const downloading = new Promise(resolve => { started = resolve; });
  request.mock.mockImplementation(() => { started(); return response; });
  const active = ensureInstalled(storage, asset);
  await downloading;
  try {
    const controller = new AbortController();
    await assert.rejects(ensureInstalled(storage, asset, {
      signal: AbortSignal.any([controller.signal, AbortSignal.timeout(3000)]),
      report: event => { assert.equal(event.phase, 'waiting'); controller.abort(); },
    }), { name: 'AbortError' });
  } finally {
    complete(new Response(bytes));
    await active;
  }
  assert.equal(request.mock.callCount(), 1);
  assert.deepEqual(await fs.readdir(cache), ['copy']);
});

test('tar failure after verification leaves no published or staged copy', async t => {
  const { storage, request } = await fixture(t);
  const bytes = Buffer.from('not an archive');
  const asset = pin(bytes);
  request.mock.mockImplementation(() => new Response(bytes));
  await assert.rejects(ensureInstalled(storage, asset), /tar/);
  assert.deepEqual(await fs.readdir(path.join(storage, 'runtime', asset.sha256)), []);
});
