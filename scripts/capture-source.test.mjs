import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { copyFileSync, existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, symlinkSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, relative } from 'node:path';
import test from 'node:test';

test('capture carries edits but not profile, build output or linked inputs', () => {
  const root = mkdtempSync(join(tmpdir(), 'Urd capture '));
  try {
    for (const dir of ['scripts', 'docs', 'source/new', 'source/new/data', 'source/new/bin', 'data', 'builds', 'packages', 'custom/app'])
      mkdirSync(join(root, dir), { recursive: true });
    for (const name of ['README.md', 'LICENSE', 'AGENTS.md', '.editorconfig', '.gitattributes', '.gitignore',
      'Start.sh', 'Host.sh', 'Host.ps1', 'scripts/build.sh', 'scripts/build.cmd', 'scripts/package.sh', 'scripts/package.ps1'])
      writeFileSync(join(root, name), name);
    const inputs = ['source/new/edit.txt', 'source/new/.git', 'source/new/.git-credentials', 'source/new/.netrc', 'source/new/.env.local', 'source/new/credentials.json',
      'source/new/state.sqlite-wal', 'source/new/data/canary', 'source/new/bin/app', 'data/chat', 'builds/old', 'packages/old',
      'custom/app/legacy', 'Run Staged Build.cmd'];
    for (const name of inputs) writeFileSync(join(root, name), name);
    const script = join(root, 'scripts', 'capture-source.mjs');
    copyFileSync(join(import.meta.dirname, 'capture-source.mjs'), script);
    const capture = dest => spawnSync(process.execPath, [script, join(root, dest)], { encoding: 'utf8' });
    const result = capture('out');
    assert.equal(result.status, 0, result.stderr);
    assert.equal(readFileSync(join(root, 'out', inputs[0]), 'utf8'), inputs[0]);
    for (const name of ['build.sh', 'build.cmd', 'package.sh', 'package.ps1'])
      assert.ok(existsSync(join(root, 'out', 'scripts', name)));
    for (const name of inputs.slice(1)) {
      assert.equal(existsSync(join(root, 'out', name)), false, name);
      assert.equal(existsSync(join(root, name)), true, name);
    }
    assert.notEqual(capture('out').status, 0);
    assert.match(capture('source/nested-copy').stderr, /destination must be outside/);
    if (process.platform !== 'win32') {
      symlinkSync(join(root, 'data'), join(root, 'source', 'linked'));
      assert.match(capture('linked-out').stderr, /Cannot capture link/);
    }
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
});

function fixture(root) {
  for (const dir of ['scripts', 'docs', 'source']) mkdirSync(join(root, dir), { recursive: true });
  for (const name of ['README.md', 'LICENSE', 'AGENTS.md', '.editorconfig', '.gitignore',
    'Start.sh', 'Host.sh', 'Host.ps1', 'scripts/build.sh', 'scripts/build.cmd', 'scripts/package.sh', 'scripts/package.ps1'])
    writeFileSync(join(root, name), name);
  writeFileSync(join(root, '.gitignore'), '/scripts/.urd-base\n');
  writeFileSync(join(root, '.gitattributes'), '/scripts/git-archive-revision export-subst\n');
  writeFileSync(join(root, 'scripts/git-archive-revision'), '$Format:%H$\n');
  writeFileSync(join(root, 'source/input'), 'original');
  writeFileSync(join(root, 'docs/input'), 'documentation');
  copyFileSync(join(import.meta.dirname, 'capture-source.mjs'), join(root, 'scripts/capture-source.mjs'));
}

function command(cwd, executable, args) {
  const result = spawnSync(executable, args, { cwd, encoding: 'utf8' });
  assert.equal(result.status, 0, result.stderr || result.error?.message);
  return result.stdout.trim();
}

function capture(source, destination, noGit = false) {
  const result = spawnSync(process.execPath, [join(source, 'scripts/capture-source.mjs'), destination], {
    encoding: 'utf8', env: noGit ? { ...process.env, PATH: '' } : process.env
  });
  assert.equal(result.status, 0, result.stderr);
}

function baseline(root) {
  const path = join(root, 'scripts/.urd-base');
  return existsSync(path) ? readFileSync(path, 'utf8') : null;
}

function commit(root) {
  command(root, 'git', ['init', '-q']);
  command(root, 'git', ['add', '.']);
  command(root, 'git', ['-c', 'user.name=Fixture', '-c', 'user.email=fixture@example.invalid', 'commit', '-qm', 'fixture']);
  return command(root, 'git', ['rev-parse', 'HEAD']) + '\n';
}

test('repository baseline is HEAD, not a claim that edited bytes are pristine', () => {
  const root = mkdtempSync(join(tmpdir(), 'Urd repo '));
  try {
    const source = join(root, 'source-copy');
    fixture(source);
    const revision = commit(source);
    writeFileSync(join(source, 'source/input'), 'edited');
    writeFileSync(join(source, 'scripts/.urd-base'), 'a'.repeat(40) + '\n');
    const out = join(root, 'out');
    capture(source, out);
    assert.equal(baseline(out), revision);
    assert.equal(readFileSync(join(out, 'source/input'), 'utf8'), 'edited');
    assert.equal(readFileSync(join(source, 'scripts/.urd-base'), 'utf8'), 'a'.repeat(40) + '\n');
    assert.equal(readFileSync(join(out, 'scripts/git-archive-revision'), 'utf8'), '$Format:%H$\n');
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
});

test('archive revision survives repackaging without Git or an unrelated ancestor', () => {
  const root = mkdtempSync(join(tmpdir(), 'Urd archive '));
  try {
    const source = join(root, 'repo');
    fixture(source);
    const revision = commit(source);
    const archive = join(root, 'source.tar');
    command(source, 'git', ['archive', '--format=tar', '-o', archive, 'HEAD']);
    const ancestor = join(root, 'ancestor');
    mkdirSync(ancestor);
    command(ancestor, 'git', ['init', '-q']);
    const unrelated = join(ancestor, 'unrelated');
    fixture(unrelated);
    capture(unrelated, join(root, 'unrelated-out'));
    assert.equal(baseline(join(root, 'unrelated-out')), null);
    const unpacked = join(ancestor, 'unpacked');
    mkdirSync(unpacked);
    command(unpacked, 'tar', ['-xf', relative(unpacked, archive)]);
    assert.equal(readFileSync(join(unpacked, 'scripts/git-archive-revision'), 'utf8'), revision);
    const first = join(root, 'first');
    capture(unpacked, first);
    assert.equal(baseline(first), revision);
    assert.equal(readFileSync(join(first, 'scripts/git-archive-revision'), 'utf8'), '$Format:%H$\n');
    const second = join(root, 'second');
    capture(first, second, true);
    assert.equal(baseline(second), revision);
    assert.equal(readFileSync(join(unpacked, 'scripts/git-archive-revision'), 'utf8'), revision);
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
});

test('missing, invalid and conflicting packaged provenance is omitted without Git', () => {
  const root = mkdtempSync(join(tmpdir(), 'Urd metadata '));
  try {
    const source = join(root, 'input');
    fixture(source);
    capture(source, join(root, 'missing'), true);
    assert.equal(baseline(join(root, 'missing')), null);
    writeFileSync(join(source, 'scripts/.urd-base'), 'A'.repeat(40) + '\n');
    capture(source, join(root, 'invalid'), true);
    assert.equal(baseline(join(root, 'invalid')), null);
    writeFileSync(join(source, 'scripts/.urd-base'), 'a'.repeat(64) + '\n');
    writeFileSync(join(source, 'scripts/git-archive-revision'), 'b'.repeat(40) + '\n');
    capture(source, join(root, 'conflict'), true);
    assert.equal(baseline(join(root, 'conflict')), null);
    writeFileSync(join(source, 'scripts/git-archive-revision'), '$Format:%H$\n');
    capture(source, join(root, 'valid'), true);
    assert.equal(baseline(join(root, 'valid')), 'a'.repeat(64) + '\n');
    command(source, 'git', ['init', '-q']);
    capture(source, join(root, 'unborn'));
    assert.equal(baseline(join(root, 'unborn')), null);
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
});
