'use strict';

const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { spawnSync } = require('node:child_process');

const bootstrap = path.join(__dirname, 'host-bootstrap.cjs');
test('selects the current valid build, otherwise the newest valid build', t => {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'urd-bootstrap-'));
  t.after(() => fs.rmSync(root, { recursive: true, force: true }));
  const state = path.join(root, 'state.json');
  const add = (id, date) => {
    const dir = path.join(root, id);
    fs.mkdirSync(path.join(dir, 'app', 'wwwroot'), { recursive: true });
    fs.writeFileSync(path.join(dir, 'app', 'wwwroot', 'index.html'), '');
    fs.writeFileSync(path.join(dir, 'app', 'Urd.Server'), '', { mode: 0o755 });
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
  fs.unlinkSync(path.join(manifest, 'app', 'Urd.Server'));
  fs.symlinkSync(path.join(old, 'app', 'Urd.Server'), path.join(manifest, 'app', 'Urd.Server'));
  assert.equal(run().stdout, recent);
  fs.renameSync(recent, `${recent}-original`);
  fs.symlinkSync(`${recent}-original`, recent);
  fs.rmSync(`${recent}-original`, { recursive: true });
  assert.equal(run().stdout, old);
});

for (const script of ['Start.sh', 'Host.sh']) {
  test(`${script} uses only absolute Linux data homes and explicit roots`, { skip: process.platform !== 'linux' }, t => {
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

    const fallback = path.join(home, '.local', 'share', 'urd', 'profile');
    for (const dataHome of [undefined, '', 'relative-data']) assert.equal(launch(dataHome), fallback);
    const absolute = path.join(root, 'data');
    assert.equal(launch(absolute), path.join(absolute, 'urd', 'profile'));
    assert.equal(launch('relative-data', '--data-root', absolute), absolute);
    assert.equal(launch(absolute, '--data-root', 'relative-root'), null);
    if (script === 'Start.sh') {
      const isolated = launch('relative-data', '--isolated-profile');
      assert.equal(path.dirname(isolated), root);
      assert.match(path.basename(isolated), /^urd-isolated-/);
    }
  });
}
