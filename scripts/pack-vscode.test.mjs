import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';

const windowsOnly = { skip: process.platform !== 'win32' };
const script = join(import.meta.dirname, 'pack-vscode.ps1');

test('VSIX includes only reviewed files and rejects unreviewed inputs', windowsOnly, (t) => {
  const root = mkdtempSync(join(tmpdir(), 'urd-vsix-test-'));
  t.after(() => rmSync(root, { recursive: true, force: true }));
  const source = join(root, 'source');
  const output = join(root, 'output', 'urd.vsix');
  mkdirSync(source);
  const manifest = { publisher: 'urd', name: 'urd', version: '0.1.0', files: JSON.parse(readFileSync(join(import.meta.dirname, '../source/vscode/package.json'), 'utf8')).files };
  const writeManifest = () => writeFileSync(join(source, 'package.json'), JSON.stringify(manifest));
  writeManifest();
  for (const file of manifest.files) writeFileSync(join(source, file), 'fixture');
  writeFileSync(join(source, 'personal.txt'), 'private');
  const pack = () => execFileSync('powershell.exe', ['-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', script, '-Source', source, '-Output', output], { stdio: 'pipe' });
  pack();
  const listing = execFileSync('powershell.exe', ['-NoProfile', '-NonInteractive', '-Command', 'Add-Type -AssemblyName System.IO.Compression.FileSystem; $z = [IO.Compression.ZipFile]::OpenRead($env:URD_TEST_VSIX); try { $z.Entries.FullName } finally { $z.Dispose() }'], { encoding: 'utf8', env: { ...process.env, URD_TEST_VSIX: output } });
  assert.deepEqual(listing.trim().split(/\r?\n/).sort(), ['[Content_Types].xml', 'extension.vsixmanifest', ...manifest.files.map(file => `extension/${file}`), 'extension/package.json'].sort());
  const original = readFileSync(output);
  manifest.files.push('personal.txt');
  writeManifest();
  assert.throws(pack);
  assert.deepEqual(readFileSync(output), original);
  manifest.files.pop();
  manifest.publisher = 'other';
  writeManifest();
  assert.throws(pack);
  assert.deepEqual(readFileSync(output), original);
  assert.ok(existsSync(output));
});
