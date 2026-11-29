import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { copyFileSync, existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, symlinkSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';

test('capture carries edits but not profile, build output or linked inputs', () => {
  const root = mkdtempSync(join(tmpdir(), 'Urd capture '));
  try {
    for (const dir of ['scripts', 'docs', 'source/new', 'source/new/data', 'source/new/bin', 'data', 'builds'])
      mkdirSync(join(root, dir), { recursive: true });
    for (const name of ['README.md', 'LICENSE', 'AGENTS.md', '.editorconfig', '.gitattributes', '.gitignore',
      'Start.sh', 'Build.sh', 'Package.sh', 'Build.cmd', 'Run Staged Build.cmd', 'Package.cmd'])
      writeFileSync(join(root, name), name);
    const inputs = ['source/new/edit.txt', 'source/new/.env.local', 'source/new/credentials.json',
      'source/new/state.sqlite-wal', 'source/new/data/canary', 'source/new/bin/app', 'data/chat', 'builds/old'];
    for (const name of inputs) writeFileSync(join(root, name), name);
    const script = join(root, 'scripts', 'capture-source.mjs');
    copyFileSync(join(import.meta.dirname, 'capture-source.mjs'), script);
    const capture = dest => spawnSync(process.execPath, [script, join(root, dest)], { encoding: 'utf8' });
    const result = capture('out');
    assert.equal(result.status, 0, result.stderr);
    assert.equal(readFileSync(join(root, 'out', inputs[0]), 'utf8'), inputs[0]);
    for (const name of inputs.slice(1)) assert.equal(existsSync(join(root, 'out', name)), false, name);
    assert.notEqual(capture('out').status, 0);
    if (process.platform !== 'win32') {
      symlinkSync(join(root, 'data'), join(root, 'source', 'linked'));
      assert.match(capture('linked-out').stderr, /Cannot capture link/);
    }
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
});
