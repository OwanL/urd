'use strict';

const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { spawnSync } = require('node:child_process');

const server = process.platform === 'win32' ? 'Urd.Server.exe' : 'Urd.Server';
const bootstrap = path.join(__dirname, 'host-bootstrap.cjs');
test('selects the current valid build, otherwise the newest valid build', t => {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'urd-bootstrap-'));
  t.after(() => fs.rmSync(root, { recursive: true, force: true }));
  const state = path.join(root, 'state.json');
  const add = (id, date) => {
    const dir = path.join(root, id);
    fs.mkdirSync(path.join(dir, 'app', 'wwwroot'), { recursive: true });
    fs.writeFileSync(path.join(dir, 'app', 'wwwroot', 'index.html'), '');
    fs.writeFileSync(path.join(dir, 'app', server), '', { mode: 0o755 });
    if (date) fs.writeFileSync(path.join(dir, 'build-manifest.json'), JSON.stringify({ version: 1, buildId: id, builtAtUtc: date }));
    return dir;
  };
  const old = add('Urd-linux-x64-20240101-120000-old');
  const recent = add('Urd-linux-x64-20250101-120000-new');
  const manifest = add('Urd-linux-x64-manifest', '2026-01-01T00:00:00Z');
  const custom = add('custom build.1');
  const run = () => spawnSync(process.execPath, [bootstrap, root, state], { encoding: 'utf8' });
  assert.equal(run().stdout, manifest);
  fs.writeFileSync(state, JSON.stringify({ currentBuildId: path.basename(old) }));
  assert.equal(run().stdout, old);
  fs.writeFileSync(state, JSON.stringify({ currentBuildId: path.basename(custom) }));
  assert.equal(run().stdout, custom);
  fs.writeFileSync(state, JSON.stringify({ currentBuildId: '../escape' }));
  fs.unlinkSync(path.join(manifest, 'app', server));
  if (process.platform === 'win32') {
    assert.equal(run().stdout, recent);
    return;
  }
  fs.symlinkSync(path.join(old, 'app', server), path.join(manifest, 'app', server));
  assert.equal(run().stdout, recent);
  fs.renameSync(recent, `${recent}-original`);
  fs.symlinkSync(`${recent}-original`, recent);
  fs.rmSync(`${recent}-original`, { recursive: true });
  assert.equal(run().stdout, old);
});

test('Windows selects an exe from an editable copy and respects a kept build on restart', t => {
  const { selectBuild } = require(bootstrap);
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'urd host '));
  t.after(() => fs.rmSync(root, { recursive: true, force: true }));
  const state = path.join(root, 'state.json');
  for (const id of ['Urd-win-x64-20240101-120000-a', 'Urd-win-x64-20250101-120000-b']) {
    const app = path.join(root, id, 'app');
    fs.mkdirSync(path.join(app, 'wwwroot'), { recursive: true });
    fs.writeFileSync(path.join(app, 'wwwroot', 'index.html'), '');
    fs.writeFileSync(path.join(app, 'Urd.Server.exe'), '');
  }
  const kept = 'Urd-win-x64-20240101-120000-a';
  assert.equal(selectBuild(root, state, 'win32'), path.join(root, 'Urd-win-x64-20250101-120000-b'));
  fs.writeFileSync(state, JSON.stringify({ currentBuildId: kept }));
  assert.equal(selectBuild(root, state, 'win32'), path.join(root, kept));
  assert.equal(selectBuild(root, state, 'darwin'), undefined);
});

for (const script of ['Start.sh', 'Host.sh']) {
  test(`${script} resolves the platform profile and accepts only absolute roots`, { skip: process.platform === 'win32' }, t => {
    const root = fs.mkdtempSync(path.join(os.tmpdir(), 'urd-shell-'));
    t.after(() => fs.rmSync(root, { recursive: true, force: true }));
    const home = path.join(root, 'test home');
    const log = path.join(root, 'server-args');
    const app = script === 'Host.sh' ? path.join(root, 'builds', 'Urd-test', 'app') : path.join(root, 'app');
    fs.mkdirSync(home);
    fs.mkdirSync(path.join(app, 'wwwroot'), { recursive: true });
    fs.writeFileSync(path.join(app, 'wwwroot', 'index.html'), '');
    fs.writeFileSync(path.join(app, 'Urd.Server'), `#!/bin/bash
printf '%s\\n' "$@" > "$STUB_LOG"
printf '%s' "$URD_PORTABLE_START" > "$STUB_LOG.intent"
`, { mode: 0o755 });
    fs.copyFileSync(path.join(__dirname, '..', script), path.join(root, script));
    if (script === 'Host.sh') {
      fs.mkdirSync(path.join(root, 'scripts'));
      fs.copyFileSync(bootstrap, path.join(root, 'scripts', 'host-bootstrap.cjs'));
    }

    function launch(dataHome, ...args) {
      fs.rmSync(log, { force: true });
      const env = { HOME: home, TMPDIR: root, PATH: process.env.PATH, STUB_LOG: log, XDG_DATA_HOME: dataHome };
      const result = spawnSync('bash', [script, ...args], { cwd: root, encoding: 'utf8', env });
      if (result.status === 2 && !fs.existsSync(log)) return null;
      assert.equal(result.status, 0, result.stderr);
      const sent = fs.readFileSync(log, 'utf8').trimEnd().split('\n');
      assert.ok(sent.includes('--data-root'));
      return sent[sent.indexOf('--data-root') + 1];
    }

    const fallback = process.platform === 'darwin' ? path.join(home, 'Library', 'Application Support', 'Urd', 'profile') :
      path.join(home, '.local', 'share', 'urd', 'profile');
    for (const dataHome of [undefined, '', 'relative-data']) assert.equal(launch(dataHome), fallback);
    const absolute = path.join(root, 'data');
    assert.equal(launch(absolute), process.platform === 'darwin' ? fallback : path.join(absolute, 'urd', 'profile'));
    assert.equal(launch('relative-data', '--data-root', absolute), absolute);
    assert.equal(launch(absolute, '--data-root', 'relative-root'), null);
    if (script === 'Host.sh') {
      const intent = () => fs.readFileSync(`${log}.intent`, 'utf8');
      launch(absolute);
      assert.equal(intent(), '');
      launch(absolute, '--standalone');
      assert.equal(intent(), 'host');
      launch(absolute, '--standalone', '--data-root', absolute);
      assert.equal(intent(), '');
    } else {
      const isolated = launch('relative-data', '--isolated-profile');
      assert.equal(path.dirname(isolated), root);
      assert.match(path.basename(isolated), /^urd-isolated-/);
    }
  });
}

test('Host.ps1 starts the selected server with exact supervisor settings', { skip: process.platform !== 'win32' }, t => {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'urd host '));
  t.after(() => fs.rmSync(root, { recursive: true, force: true }));
  const builds = path.join(root, 'builds with spaces');
  const app = path.join(builds, 'Urd-test', 'app');
  const data = path.join(root, 'test profile');
  fs.mkdirSync(path.join(app, 'wwwroot'), { recursive: true });
  fs.writeFileSync(path.join(app, 'wwwroot', 'index.html'), '');
  const runtime = path.join(app, '.playwright', 'node', 'win32_x64');
  fs.mkdirSync(runtime, { recursive: true });
  fs.copyFileSync(process.execPath, path.join(runtime, 'node.exe'));
  const powershell = (...args) => spawnSync('powershell.exe', ['-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', ...args],
    { cwd: app, encoding: 'utf8', timeout: 30000 });
  const stub = powershell('-Command', `Add-Type -OutputAssembly (Join-Path $PWD 'Urd.Server.exe') -OutputType ConsoleApplication -TypeDefinition '
    public static class Stub {
      public static void Main(string[] args) {
        System.IO.File.WriteAllLines("args.txt", args);
      }
    }'`);
  assert.equal(stub.status, 0, stub.stderr);
  const result = powershell('-File', path.join(__dirname, '..', 'Host.ps1'), '--standalone', '--builds-root', builds,
    '--source-root', root, '--port', '12345', '--data-root', data, '--no-tray');
  assert.equal(result.status, 0, result.stderr);
  assert.deepEqual(fs.readFileSync(path.join(app, 'args.txt'), 'utf8').trimEnd().split(/\r?\n/),
    ['--host', '--standalone', '--builds-root', builds, '--source-root', root, '--port', '12345', '--data-root', data, '--no-tray']);
});
