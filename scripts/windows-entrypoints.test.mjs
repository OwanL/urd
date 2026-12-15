import assert from 'node:assert/strict';
import { execFile } from 'node:child_process';
import { copyFileSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { promisify } from 'node:util';

const run = promisify(execFile);
const windowsOnly = { skip: process.platform !== 'win32' };

// Only Node runs before the deliberate capture failure.
const tools = `function Get-UrdBuildTools([string]$Source) {
  [pscustomobject]@{ Node = $env:URD_NODE }
}
`;

const capture = `import { writeSync } from 'node:fs';
writeSync(1, 'capture-stdout-marker\\n');
writeSync(2, 'capture-stderr-marker\\n');
process.exit(19);
`;

function workspace(t) {
  const root = mkdtempSync(join(tmpdir(), 'Urd entrypoints '));
  t.after(() => rmSync(root, { recursive: true, force: true }));
  mkdirSync(join(root, 'scripts'));
  copyFileSync(join(import.meta.dirname, 'build.cmd'), join(root, 'scripts', 'build.cmd'));
  return root;
}

// Stdin stays open and unwritten: the wrapper must not wait for a keypress.
function launch(entrypoint, env, timeout) {
  return run('cmd.exe', ['/d', '/c', entrypoint], { timeout, env })
    .then(({ stdout }) => ({ code: 0, stdout }), (error) => error);
}

test('build.cmd reports its exit code without waiting for input', windowsOnly, async (t) => {
  const root = workspace(t);
  writeFileSync(join(root, 'scripts', 'portable.ps1'), 'exit [int]$env:URD_EXIT');
  for (const exit of [0, 23]) {
    const outcome = await launch(join(root, 'scripts', 'build.cmd'), { ...process.env, URD_EXIT: String(exit) }, 20_000);
    assert.equal(outcome.code, exit, outcome.killed ? `waited for input: ${outcome.stdout}` : outcome.stdout);
  }
});

test('build.cmd keeps one transcript of captured output and the child exit code', windowsOnly, async (t) => {
  const root = workspace(t);
  copyFileSync(join(import.meta.dirname, 'portable.ps1'), join(root, 'scripts', 'portable.ps1'));
  writeFileSync(join(root, 'scripts', 'windows-build-tools.ps1'), tools);
  writeFileSync(join(root, 'scripts', 'capture-source.mjs'), capture);
  const outcome = await launch(join(root, 'scripts', 'build.cmd'), { ...process.env, URD_NODE: process.execPath }, 60_000);
  assert.equal(outcome.code, 1, outcome.stdout);
  const logs = join(root, 'builds', 'logs');
  const files = readdirSync(logs);
  assert.equal(files.length, 1, files.join(', '));
  assert.match(files[0], /^Build-.*\.log$/);
  const log = readFileSync(join(logs, files[0]), 'utf8');
  assert.match(log, /capture-stdout-marker/);
  assert.match(log, /capture-stderr-marker/);
  assert.match(log, /exit code 19/i);
});
