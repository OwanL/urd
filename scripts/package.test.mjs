import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { cp, mkdir, mkdtemp, readFile, readdir, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import test from 'node:test';
import { captureCommit, cleanRevision, releaseLabel, releaseOptions, validateVersion, writeRelease } from './package.mjs';

test('package all targets by default or exactly one supported RID', () => {
  assert.deepEqual(releaseOptions([]).targets, ['win-x64', 'linux-x64', 'osx-arm64']);
  assert.deepEqual(releaseOptions(['--target', 'osx-arm64']).targets, ['osx-arm64']);
  for (const args of [['--target', 'native'], ['--target', ''], ['--target', 'win-x64', '--target', 'linux-x64'],
    ['--all'], ['--version', '1.0.0'], ['--publish']]) assert.throws(() => releaseOptions(args));
});

test('release versions are safe path components without a tag prefix', () => {
  for (const version of ['0.1.0', '0.1.0-preview.5', '1.0.0-trial.1']) assert.equal(validateVersion(version), version);
  for (const version of ['', 'v0.1.0', '01.1.0', '1.0.0-preview.01', '../1.0.0', '1.0.0/a', '1.0.0-'])
    assert.throws(() => validateVersion(version), /version/);
});

test('publish only complete release sets; never overwrite an existing or concurrent set', async t => {
  const dir = await mkdtemp(join(tmpdir(), 'urd-release-output-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  await assert.rejects(writeRelease(dir, 'test', async pending => {
    await writeFile(join(pending, 'one.zip'), 'partial');
    await assert.rejects(writeRelease(dir, 'test', () => assert.fail()), /Another build owns/);
    throw Error('second target failed');
  }), /second target failed/);
  assert.deepEqual(await readdir(dir), []);
  const output = await writeRelease(dir, 'test', async pending => {
    await writeFile(join(pending, 'one.zip'), 'abc');
    return ['one.zip'];
  });
  assert.equal(await readFile(join(output, 'SHA256SUMS'), 'utf8'),
    'ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad  one.zip\n');
  await assert.rejects(writeRelease(dir, 'test', () => assert.fail()), /already exists/);
  assert.equal(await readFile(join(output, 'one.zip'), 'utf8'), 'abc');
});

test('capture only the selected commit, even when the checkout changes after preflight', async t => {
  const dir = await mkdtemp(join(tmpdir(), 'urd-release-source-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const repo = join(dir, 'fixture');
  for (const name of ['source', 'scripts', 'docs']) await mkdir(join(repo, name), { recursive: true });
  for (const name of ['scripts/build.cmd', 'scripts/build.sh', 'Start.sh', 'Host.sh', 'Host.ps1',
    '.gitignore', '.gitattributes', '.editorconfig', 'README.md', 'LICENSE', 'AGENTS.md',
    'scripts/git-archive-revision', 'scripts/capture-source.mjs'])
    await cp(join(dirname(import.meta.dirname), name), join(repo, name));
  await writeFile(join(repo, 'docs/fixture'), 'committed');
  await writeFile(join(repo, 'source/.keep'), '');
  const git = (...args) => {
    const result = spawnSync('git', ['-c', 'core.hooksPath=', '-c', 'commit.gpgSign=false', ...args], { cwd: repo, encoding: 'utf8' });
    assert.equal(result.status, 0, result.stderr);
  };
  git('init', '-q');
  git('add', '.');
  git('-c', 'user.name=Fixture', '-c', 'user.email=fixture@example.invalid', 'commit', '-qm', 'fixture');
  await mkdir(join(repo, 'packages'));
  await writeFile(join(repo, 'packages/previous'), 'ignored');
  const revision = cleanRevision(repo);
  git('tag', 'v-unrelated');
  assert.equal(releaseLabel(repo, revision), `dev-${revision.slice(0, 12)}`);
  git('tag', 'v0.1.0-preview.5');
  assert.equal(releaseLabel(repo, revision), '0.1.0-preview.5');
  git('tag', 'v0.1.0');
  assert.throws(() => releaseLabel(repo, revision), /Multiple release tags/);
  assert.equal(releaseLabel(repo, revision, '0.1.0'), '0.1.0');
  assert.throws(() => releaseLabel(repo, revision, '../0.1.0'), /version/);
  await writeFile(join(repo, 'docs/fixture'), 'uncommitted');
  await writeFile(join(repo, 'source/.env'), 'must not enter capture');
  assert.throws(() => cleanRevision(repo), /clean checkout/);
  const captured = await captureCommit(repo, revision, dir);
  assert.equal(await readFile(join(captured, 'docs/fixture'), 'utf8'), 'committed');
  assert.equal(await readFile(join(captured, 'scripts/.urd-base'), 'utf8'), revision + '\n');
  assert.deepEqual(await readdir(join(captured, 'source')), ['.keep']);
});
