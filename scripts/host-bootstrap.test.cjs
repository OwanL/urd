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
