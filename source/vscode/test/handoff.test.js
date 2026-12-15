'use strict';

const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const test = require('node:test');
const { readTrayHandoff } = require('../tray-handoff.js');

const windowsFileSystem = { skip: process.platform !== 'win32' };
const token = 'ab'.repeat(16);
const uri = (query = token) => ({
  scheme: 'vscode',
  authority: 'urd.urd',
  path: '/open',
  query,
  fragment: '',
});

async function fixture(t) {
  const root = await fs.promises.mkdtemp(path.join(os.tmpdir(), 'urd-vscode-handoff-'));
  t.after(() => fs.promises.rm(root, { recursive: true, force: true }));
  const handoff = path.join(root, 'Urd', 'vscode', 'open.json');
  await fs.promises.mkdir(path.dirname(handoff), { recursive: true });
  return { root, handoff, environment: { LOCALAPPDATA: root } };
}

test('accepts only a fresh matching handoff and leaves the file in place', windowsFileSystem, async t => {
  const { root, handoff, environment } = await fixture(t);
  await fs.promises.writeFile(handoff, JSON.stringify({ token, root }));
  assert.equal(await readTrayHandoff(uri(), { environment }), path.win32.normalize(root));
  assert.equal(JSON.parse(await fs.promises.readFile(handoff, 'utf8')).token, token);
});

test('rejects malformed Code URIs before touching the file system', async () => {
  const invalid = [
    { ...uri(), scheme: 'https' },
    { ...uri(), authority: 'urd.other' },
    { ...uri(), path: '/other' },
    { ...uri(), query: token.toUpperCase() },
    { ...uri(), query: `${token}=extra` },
    { ...uri(), query: token.slice(1) },
    { ...uri(), fragment: 'other' },
  ];
  let reads = 0;
  const fileSystem = { open: () => { reads += 1; } };
  for (const candidate of invalid)
    await assert.rejects(readTrayHandoff(candidate, { fileSystem }), /invalid or expired/);
  assert.equal(reads, 0);
});

test('rejects mismatched, ambiguous and non-local handoff data', windowsFileSystem, async t => {
  const { root, handoff, environment } = await fixture(t);
  const invalid = [
    'not json',
    'null',
    '[]',
    JSON.stringify({ token, root, origin: 'https://example.com' }),
    JSON.stringify({ token: 'f'.repeat(32), root }),
    JSON.stringify({ token, root: 'relative/path' }),
    JSON.stringify({ token, root: '\\\\server\\share\\Urd' }),
  ];
  for (const content of invalid) {
    await fs.promises.writeFile(handoff, content);
    await assert.rejects(readTrayHandoff(uri(), { environment }), /invalid or expired/);
  }
  assert.equal(await fs.promises.stat(handoff).then(stat => stat.isFile()), true);
});

test('rejects stale, future and oversized handoffs', windowsFileSystem, async t => {
  const { root, handoff, environment } = await fixture(t);
  const content = JSON.stringify({ token, root });
  await fs.promises.writeFile(handoff, content);
  const now = Date.now();
  const stale = new Date(now - 5 * 60_000 - 1000);
  await fs.promises.utimes(handoff, stale, stale);
  await assert.rejects(readTrayHandoff(uri(), { environment, now: () => now }), /invalid or expired/);

  const future = new Date(now + 1000);
  await fs.promises.utimes(handoff, future, future);
  await assert.rejects(readTrayHandoff(uri(), { environment, now: () => now }), /invalid or expired/);

  const current = new Date(now);
  await fs.promises.writeFile(handoff, ' '.repeat(4096 + 1));
  await fs.promises.utimes(handoff, current, current);
  await assert.rejects(readTrayHandoff(uri(), { environment, now: () => now }), /invalid or expired/);
});

function readWithTimestamps(before, after = before) {
  const content = Buffer.from(JSON.stringify({ token, root: 'C:\\Urd' }));
  const timestamps = [before, after];
  const handle = {
    stat: async () => ({ isFile: () => true, size: content.length, mtimeMs: timestamps.shift() }),
    read: async buffer => ({ bytesRead: content.copy(buffer) }),
    close: async () => {},
  };
  return readTrayHandoff(uri(), {
    environment: { LOCALAPPDATA: 'C:\\Local' },
    fileSystem: { open: async () => handle },
    now: () => 1000,
  });
}

test('accepts a handoff written within the current clock millisecond but not the next', async () => {
  assert.equal(await readWithTimestamps(1000.9), 'C:\\Urd');
  await assert.rejects(readWithTimestamps(1001), /invalid or expired/);
});

test('rejects an overwrite within the same millisecond during the read', async () => {
  await assert.rejects(readWithTimestamps(999.1, 999.2), /invalid or expired/);
});
