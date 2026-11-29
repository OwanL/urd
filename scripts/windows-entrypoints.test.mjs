import assert from 'node:assert/strict';
import { execFile } from 'node:child_process';
import { copyFileSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { promisify } from 'node:util';

const run = promisify(execFile);
const entrypoints = [['Build.cmd', 'Build'], ['Package.cmd', 'Package']];
const windowsOnly = { skip: process.platform !== 'win32' };

// Stand-in for scripts/portable.ps1: records the requested action, then exits as the test dictates.
const portable = `param([Parameter(Mandatory = $true)][ValidateSet('Build', 'Package', 'Help')][string]$Action)
Set-Content -LiteralPath $env:URD_RECORD -Value $Action
exit [int]$env:URD_EXIT
`;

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
  for (const [script] of entrypoints) copyFileSync(join(import.meta.dirname, '..', script), join(root, script));
  return root;
}

// Stdin stays open and unwritten: the wrapper must not wait for a keypress.
function launch(entrypoint, env, timeout) {
  return run('cmd.exe', ['/d', '/c', entrypoint], { timeout, env })
    .then(({ stdout }) => ({ code: 0, stdout }), (error) => error);
}

test('Windows entrypoints report their exit code without waiting for input', windowsOnly, async (t) => {
  const root = workspace(t);
  writeFileSync(join(root, 'scripts', 'portable.ps1'), portable);
  for (const [script, action] of entrypoints)
    for (const exit of [0, 23])
      await t.test(`${script} exits ${exit}`, async () => {
        const record = join(root, `${action}-${exit}.txt`);
        const outcome = await launch(join(root, script), { ...process.env, URD_RECORD: record, URD_EXIT: String(exit) }, 20_000);
        assert.equal(outcome.code, exit, outcome.killed ? `waited for input: ${outcome.stdout}` : outcome.stdout);
        assert.equal(readFileSync(record, 'utf8').trim(), action);
      });
});

test('Build.cmd keeps one transcript of captured output and the child exit code', windowsOnly, async (t) => {
  const root = workspace(t);
  copyFileSync(join(import.meta.dirname, 'portable.ps1'), join(root, 'scripts', 'portable.ps1'));
  writeFileSync(join(root, 'scripts', 'windows-build-tools.ps1'), tools);
  writeFileSync(join(root, 'scripts', 'capture-source.mjs'), capture);
  const outcome = await launch(join(root, 'Build.cmd'), { ...process.env, URD_NODE: process.execPath }, 60_000);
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
