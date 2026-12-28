import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtempSync, mkdirSync, writeFileSync, readFileSync, rmSync, symlinkSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';
import { spawnSync } from 'node:child_process';
import { gunzipSync, inflateRawSync } from 'node:zlib';

const dir = dirname(fileURLToPath(import.meta.url));
const dll = join(dir, 'bin/Release/net10.0/PortableArchive.dll');
const runtime = ['extension.js', 'local-copy.js', 'sidebar.js', 'launcher.js', 'sidebar-html.js', 'tray-handoff.js', 'icon.png', 'icon.svg'];
function run(...args) { return spawnSync('dotnet', [dll, ...args], { encoding: 'utf8' }); }
function git(cwd, ...args) {
  const result = spawnSync('git', args, { cwd, encoding: 'utf8' });
  assert.equal(result.status, 0, result.stderr);
}
function file(path, contents = 'data') { mkdirSync(dirname(path), { recursive: true }); writeFileSync(path, contents); }
function fixture(t) {
  const root = mkdtempSync(join(tmpdir(), 'urd-archive-test-'));
  t.after(() => rmSync(root, { recursive: true, force: true }));
  return root;
}
function zipEntries(buffer) {
  const entries = new Map();
  // Read central directory, which records compressed lengths even for streaming ZIPs.
  let end = buffer.length - 22;
  while (end >= 0 && buffer.readUInt32LE(end) !== 0x06054b50) end--;
  assert.ok(end >= 0);
  let offset = buffer.readUInt32LE(end + 16);
  const count = buffer.readUInt16LE(end + 10);
  for (let i = 0; i < count; i++) {
    assert.equal(buffer.readUInt32LE(offset), 0x02014b50);
    const method = buffer.readUInt16LE(offset + 10), length = buffer.readUInt32LE(offset + 20);
    const nameLength = buffer.readUInt16LE(offset + 28), extraLength = buffer.readUInt16LE(offset + 30), commentLength = buffer.readUInt16LE(offset + 32);
    const name = buffer.toString('utf8', offset + 46, offset + 46 + nameLength);
    const local = buffer.readUInt32LE(offset + 42);
    const start = local + 30 + buffer.readUInt16LE(local + 26) + buffer.readUInt16LE(local + 28);
    const data = buffer.subarray(start, start + length);
    entries.set(name, method === 8 ? inflateRawSync(data) : data);
    offset += 46 + nameLength + extraLength + commentLength;
  }
  return entries;
}
function tarEntries(buffer) {
  const data = gunzipSync(buffer), entries = new Map();
  let offset = 0, paxPath;
  while (offset + 512 <= data.length && data[offset] !== 0) {
    const header = data.subarray(offset, offset + 512);
    const str = (a, n) => header.subarray(a, a + n).toString('utf8').replace(/\0.*$/, '');
    const name = str(0, 100), size = parseInt(str(124, 12).trim() || '0', 8), mode = parseInt(str(100, 8).trim(), 8);
    const type = str(156, 1), content = data.subarray(offset + 512, offset + 512 + size);
    if (type === 'x') {
      const match = content.toString().match(/(?:^|\n)\d+ path=([^\n]*)/);
      paxPath = match?.[1];
    } else if (type !== 'g') {
      entries.set(paxPath ?? name, { mode, content, type });
      paxPath = undefined;
    }
    offset += 512 + Math.ceil(size / 512) * 512;
  }
  return entries;
}

test('VSIX uses exact allowlist and keeps existing output on validation failures', t => {
  const root = fixture(t), source = join(root, 'extension'), output = join(root, 'out.vsix');
  const manifest = { name: 'urd', publisher: 'urd', version: '0.1.1', files: runtime };
  file(join(source, 'package.json'), JSON.stringify(manifest));
  for (const name of runtime) file(join(source, name), name);
  file(join(source, 'personal.txt'), 'private');
  assert.equal(run('vsix', source, output).status, 0);
  const entries = zipEntries(readFileSync(output));
  assert.deepEqual([...entries.keys()].sort(), ['extension.vsixmanifest', '[Content_Types].xml', ...['package.json', ...runtime].map(n => `extension/${n}`)].sort());
  const vsix = entries.get('extension.vsixmanifest').toString();
  assert.match(vsix, /Id="urd" Version="0.1.1" Publisher="urd"/);
  assert.ok(vsix.includes('<Icon>extension/icon.png</Icon>'));
  assert.ok(vsix.includes('Type="Microsoft.VisualStudio.Services.Icons.Default" Path="extension/icon.png"'));
  assert.match(entries.get('[Content_Types].xml').toString(), /application\/javascript/);
  const valid = readFileSync(output);
  for (const invalid of [{ ...manifest, publisher: 'other' }, { ...manifest, files: [...runtime, 'personal.txt'] }]) {
    file(join(source, 'package.json'), JSON.stringify(invalid));
    assert.notEqual(run('vsix', source, output).status, 0);
    assert.deepEqual(readFileSync(output), valid);
  }
});

test('archives stream complete layout, preserve hidden baseline and control Unix modes', t => {
  const root = fixture(t), layout = join(root, 'layout');
  file(join(layout, 'scripts/build.sh'), '#!/bin/sh');
  file(join(layout, 'scripts/helper.sh'), '#!/bin/sh');
  file(join(layout, 'source/custom'), 'custom executable');
  file(join(layout, 'app/Urd.Server'));
  file(join(layout, 'app/Urd.ShellSupervisor'));
  file(join(layout, 'app/agent-bin/urd'));
  file(join(layout, 'app/createdump'));
  file(join(layout, 'app/fd/linux-x64/fd'));
  file(join(layout, 'app/.playwright/node/linux-x64/node'));
  git(layout, 'init', '-q');
  git(layout, 'add', 'scripts/build.sh', 'scripts/helper.sh', 'source/custom');
  git(layout, 'update-index', '--chmod=+x', 'scripts/build.sh', 'source/custom');
  const zip = join(root, 'windows.zip');
  assert.equal(run('archive', 'win-x64', layout, zip).status, 0);
  const zipped = zipEntries(readFileSync(zip));
  assert.ok(zipped.has('.git/index'));
  assert.ok(zipped.has('app/.playwright/node/linux-x64/node'));
  assert.ok(!zipped.has('windows/scripts/build.sh'));
  const tgz = join(root, 'Urd-linux-x64.tar.gz');
  const result = run('archive', 'linux-x64', layout, tgz);
  assert.equal(result.status, 0, result.stderr);
  const entries = tarEntries(readFileSync(tgz)), prefix = 'Urd-linux-x64/';
  assert.ok(entries.has(prefix + '.git/index'));
  for (const name of ['scripts/build.sh', 'source/custom', 'app/Urd.Server', 'app/Urd.ShellSupervisor', 'app/agent-bin/urd', 'app/createdump', 'app/fd/linux-x64/fd', 'app/.playwright/node/linux-x64/node'])
    assert.equal(entries.get(prefix + name).mode & 0o777, 0o755, name);
  assert.equal(entries.get(prefix + 'scripts/helper.sh').mode & 0o777, 0o644);
  assert.equal(entries.get(prefix + 'source/custom').content.toString(), 'custom executable');
  assert.notEqual(run('archive', 'unknown', layout, tgz).status, 0);
  const previous = readFileSync(tgz);
  try { symlinkSync(join(layout, 'scripts'), join(layout, 'bad-link'), 'junction'); } catch (error) {
    if (error.code === 'EPERM' || error.code === 'EACCES') return t.diagnostic('Link creation unavailable');
    throw error;
  }
  assert.notEqual(run('archive', 'linux-x64', layout, tgz).status, 0);
  assert.deepEqual(readFileSync(tgz), previous);
  assert.notEqual(run('archive', 'win-x64', layout, join(root, 'bad.zip')).status, 0);
});
