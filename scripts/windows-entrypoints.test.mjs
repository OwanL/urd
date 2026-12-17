import assert from 'node:assert/strict';
import { execFile } from 'node:child_process';
import { copyFileSync, existsSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { promisify } from 'node:util';

const run = promisify(execFile);
const windowsOnly = { skip: process.platform !== 'win32' };

// Only Node runs before the deliberate capture failure.
const tools = `function Get-UrdBuildTools([string]$Source) {
  [pscustomobject]@{ Node = $env:URD_NODE; Npm = $env:URD_NPM; Dotnet = $env:URD_DOTNET }
}
`;

const captureFailure = `import { writeSync } from 'node:fs';
writeSync(1, 'capture-stdout-marker\\n');
writeSync(2, 'capture-stderr-marker\\n');
process.exit(19);
`;

const captureFixture = `import { mkdirSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
const root = process.argv[2];
const files = {
  'source/backend/harness/storage/DatabaseSchema.cs': 'public const int CurrentVersion = 36;',
  'source/editable.txt': 'editable source',
  'source/ui/package.json': '{}',
  'source/vscode/extension.js': 'fixture',
  'README.md': 'fixture readme',
  'Host.sh': 'fixture host',
  'Host.ps1': 'fixture host',
  'Start.sh': 'fixture start',
  'scripts/build.cmd': 'fixture build',
  'scripts/build.sh': 'fixture build',
};
for (const [name, content] of Object.entries(files)) {
  const path = join(root, name);
  mkdirSync(dirname(path), { recursive: true });
  writeFileSync(path, content);
}
`;

const npmFixture = `import { mkdirSync, writeFileSync } from 'node:fs';
if (process.argv[2] === 'run' && process.argv[3] === 'build') {
  mkdirSync('dist', { recursive: true });
  writeFileSync('dist/index.html', 'fixture UI');
}
`;

const dotnetFixture = `import { mkdirSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
const args = process.argv.slice(2);
function put(path) {
  mkdirSync(dirname(path), { recursive: true });
  writeFileSync(path, 'fixture');
}
if (args[0] === 'publish') {
  const output = args[args.indexOf('-o') + 1];
  if (args.some(arg => arg.toLowerCase().endsWith('urd.server.csproj'))) {
    for (const name of [
      'Urd.Server.exe', 'Urd.Server.dll', 'Urd.Server.runtimeconfig.json', 'wwwroot/index.html',
      'fd/win-x64/fd.exe', '.playwright/node/win32_x64/node.exe', '.playwright/package/cli.js',
      '.playwright/package/browsers.json', 'hostfxr.dll', 'e_sqlite3.dll', 'libSkiaSharp.dll', 'agent-bin/urd',
    ]) put(join(output, name));
  } else if (args.some(arg => arg.toLowerCase().endsWith('urd.launcher.csproj'))) {
    put(join(output, 'Start.exe'));
  }
} else if (args.includes('vsix')) {
  put(args.at(-1));
}
`;

function workspace(t) {
  const root = mkdtempSync(join(tmpdir(), 'Urd entrypoints '));
  t.after(() => rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 50 }));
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
  writeFileSync(join(root, 'scripts', 'capture-source.mjs'), captureFailure);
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

test('default Windows builds publish immutable editable copies and leave a legacy stage untouched', windowsOnly, async (t) => {
  const root = workspace(t);
  copyFileSync(join(import.meta.dirname, 'portable.ps1'), join(root, 'scripts', 'portable.ps1'));
  writeFileSync(join(root, 'scripts', 'windows-build-tools.ps1'), tools);
  writeFileSync(join(root, 'scripts', 'capture-source.mjs'), captureFixture);
  const npm = join(root, 'fake-npm.mjs');
  const dotnet = join(root, 'fake-dotnet.mjs');
  const dotnetCommand = join(root, 'fake-dotnet.cmd');
  writeFileSync(npm, npmFixture);
  writeFileSync(dotnet, dotnetFixture);
  writeFileSync(dotnetCommand, '@echo off\r\n"%URD_NODE%" "%URD_DOTNET_SCRIPT%" %*\r\nexit /b %errorlevel%\r\n');

  const oldStage = join(root, 'staged');
  mkdirSync(join(oldStage, 'snapshot'), { recursive: true });
  writeFileSync(join(oldStage, 'Start.exe'), 'old stage image');
  writeFileSync(join(oldStage, 'snapshot', 'revision'), 'old staged source');

  const outcome = await launch(join(root, 'scripts', 'build.cmd'), {
    ...process.env,
    URD_NODE: process.execPath,
    URD_NPM: npm,
    URD_DOTNET: dotnetCommand,
    URD_DOTNET_SCRIPT: dotnet,
  }, 120_000);
  assert.equal(outcome.code, 0, outcome.stdout);

  const builds = join(root, 'builds');
  const ids = readdirSync(builds).filter(name => name.startsWith('Urd-win-x64-'));
  assert.equal(ids.length, 1, readdirSync(builds).join(', '));
  const build = join(builds, ids[0]);
  assert.equal(readFileSync(join(build, 'source/editable.txt'), 'utf8'), 'editable source');
  assert.equal(existsSync(join(build, 'source/ui/dist')), false);
  assert.ok(existsSync(join(build, 'Start.exe')));
  assert.ok(existsSync(join(build, 'Host.ps1')));
  assert.equal(readFileSync(join(build, 'README.md'), 'utf8'), 'fixture readme');
  assert.equal(existsSync(join(build, 'snapshot')), false);
  assert.ok(existsSync(join(build, 'app/vscode/urd.vsix')));
  const manifest = JSON.parse(readFileSync(join(build, 'build-manifest.json'), 'utf8'));
  assert.equal(manifest.buildId, ids[0]);
  assert.equal(manifest.rid, 'win-x64');
  assert.equal(manifest.schemaVersion, 36);
  assert.equal(readFileSync(join(oldStage, 'Start.exe'), 'utf8'), 'old stage image');
  assert.equal(readFileSync(join(oldStage, 'snapshot/revision'), 'utf8'), 'old staged source');
  assert.deepEqual(readdirSync(builds).filter(name => name.startsWith('.build-')), []);
});
